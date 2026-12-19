using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.AspNetCore.WebUtilities;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed partial class RemoteSupportV3Runtime(IRemoteSupportV3Authority authority, IRemoteSupportV3LifecycleStore store,
    RemoteSupportV3Admission admission, TimeProvider clock, ILogger<RemoteSupportV3Runtime> logger,
    RemoteSupportV3ReplicaPeers? peers = null)
{
    // Viewer, helper and connection limits apply to the single-replica relay.
    private const int MaximumAgentEdges = 4096;

    private readonly ConcurrentDictionary<ClientKey, RemoteSupportV3ControlEdge> _agents = new();
    private readonly ConcurrentDictionary<RemoteSupportSessionKey, RemoteSupportV3LocalView> _views = new();
    private readonly object _registry = new();
    private readonly Guid _ownerId = peers?.Instance ?? Guid.NewGuid();

    public RemoteSupportV3ControlEdge? RegisterAgent(ClientKey client, RemoteSupportV3Agent agent, CancellationToken ct,
        bool attendedInput = false, bool adaptiveCapture = false, bool managedDesktop = false, bool browserRdp = false, string? listenerPin = null, bool paste = false,
        bool voice = false, bool microphone = false)
    {
        RemoteSupportV3ControlEdge? previous;
        RemoteSupportV3ControlEdge edge;
        lock (_registry)
        {
            if (_agents.TryGetValue(client, out previous))
            {
                if (!previous.Token.IsCancellationRequested && previous.Agent.ConnectionEpoch >= agent.ConnectionEpoch)
                    return null;
            }
            else if (_agents.Count >= MaximumAgentEdges) return null;

            edge = new RemoteSupportV3ControlEdge(client, agent, ct, attendedInput, adaptiveCapture, managedDesktop, browserRdp, listenerPin, paste, voice, microphone);
            _agents[client] = edge;
        }
        previous?.Cancel();
        return edge;
    }

    public void UnregisterAgent(RemoteSupportV3ControlEdge edge)
    {
        _agents.TryRemove(new KeyValuePair<ClientKey, RemoteSupportV3ControlEdge>(edge.Client, edge));
        edge.Cancel();
    }

    public RemoteSupportV3ControlEdge? FindAgent(ClientKey client) =>
        _agents.TryGetValue(client, out var edge) && !edge.Token.IsCancellationRequested ? edge : null;

    public RemoteSupportV3LocalView? FindView(RemoteSupportSessionKey key) =>
        _views.TryGetValue(key, out var view) && !view.Token.IsCancellationRequested ? view : null;

    public void CancelManagedDesktop(ClientKey client, Guid enrollment)
    {
        foreach (var view in _views.Values)
            if (view.Edge.Client == client && view.Session.ManagedDesktopEnrollmentId == enrollment)
                view.Cancel();
    }

    public async Task<RemoteSupportV3Result> OpenAsync(RemoteSupportV3ControlEdge edge,
        RemoteSupportV3Login login, RemoteSupportV3OpenRequest request, string organization, CancellationToken ct)
    {
        await edge.OpenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var inventory = edge.Inventory;
            var target = inventory?.Targets.SingleOrDefault(item => item.SessionId == request.WindowsSessionId);
            if (edge.Token.IsCancellationRequested ||
                inventory is null || !inventory.IsFresh(clock.GetTimestamp(), clock) ||
                request.InventoryGeneration != inventory.Generation || target is null)
                return new(RemoteSupportV3Disposition.Rejected);
            var selected = new RemoteSupportV3Target(target.SessionId, target.LogonFingerprint, inventory.Generation);
            RemoteSupportV3ManagedDesktopEnrollment? enrolled = null;
            if (request.AccessMode == RemoteSupportV3AccessMode.ManagedDesktop)
            {
                if (!edge.ManagedDesktop || !target.ManagedDesktopEligible) return new(RemoteSupportV3Disposition.Rejected);
                enrolled = await admission.GetManagedDesktopEnrollmentAsync(login, edge.Client, control: false, ct).ConfigureAwait(false);
                if (enrolled is null || inventory.FindManagedTarget(enrolled) != target ||
                    (enrolled.AccountFingerprint is not null && request.ExpectedLogonFingerprint != target.LogonFingerprint))
                    return new(RemoteSupportV3Disposition.Rejected);
            }
            else if (request.AccessMode != RemoteSupportV3AccessMode.Attended ||
                !await admission.AllowsViewAsync(edge.Client, ct).ConfigureAwait(false))
                return new(RemoteSupportV3Disposition.Rejected);

            if (_views.Values.FirstOrDefault(view => view.Edge.Client == edge.Client) is { } current)
            {
                if (current.Token.IsCancellationRequested)
                    await current.Cleanup.Task.WaitAsync(ct).ConfigureAwait(false);
                else
                {
                    var session = current.Session;
                    return current.Edge == edge && current.ViewerInstance == request.ViewerInstance &&
                        session.OpenRequestId == request.RequestId && session.Operator == login.Operator &&
                        session.Target == selected && session.Reason == request.Reason &&
                        session.ManagedDesktopEnrollmentId == enrolled?.Id
                        ? new(RemoteSupportV3Disposition.Duplicate, await authority.GetAsync(session.Key, login.Operator, ct).ConfigureAwait(false))
                        : new(RemoteSupportV3Disposition.TargetBusy);
                }
            }

            if (!CanAdmit(edge.Client.TenantId))
            {
                RecordViewCapacity();
                return new(RemoteSupportV3Disposition.CapacityReached);
            }
            var result = await authority.OpenAsync(new(edge.Client.TenantId, edge.Client.AgentId, request.RequestId, login.Operator,
                edge.Agent, selected, request.Reason)
            {
                ManagedDesktopEnrollmentId = enrolled?.Id,
                ManagedDesktopAccountFingerprint = enrolled is null ? null : target.ManagedDesktopAccountFingerprint
            }, ct).ConfigureAwait(false);
            if (result.Disposition == RemoteSupportV3Disposition.CapacityReached) RecordViewCapacity();
            if (result is not { Disposition: RemoteSupportV3Disposition.Applied, Session: { } opened })
                return result;

            var consent = new RemoteSupportV3ConsentRequest
            {
                SessionId = opened.Key.RemoteSupportSessionId.ToString("D"),
                Target = target,
                InventoryGeneration = inventory.Generation,
                OperatorName = RemoteSupportV3Admission.Label(login.Principal.Identity?.Name, "NetRatel operator"),
                Organization = organization,
                Reason = request.Reason,
                InputAvailable = edge.AttendedInput && (enrolled is null || enrolled.AllowControl),
                ManagedDesktopEnrollmentId = enrolled?.Id.ToString("D") ?? string.Empty,
                ManagedDesktopAllDisplays = enrolled?.AllowAllDisplays == true
            };
            var view = new RemoteSupportV3LocalView(opened, edge, consent, request.ViewerInstance, clock);
            bool added;
            lock (_registry)
            {
                added = !edge.Token.IsCancellationRequested && CanAdmit(edge.Client.TenantId) && _views.TryAdd(opened.Key, view);
            }
            if (added)
            {
                RemoteSupportV3Diagnostics.ActiveViews.Add(1);
                RemoteSupportV3Diagnostics.Lifecycle.Add(1, new KeyValuePair<string, object?>("stage", "requested"));
                logger.LogInformation("Remote Support V3 session {SupportSessionId} requested.", opened.Key.RemoteSupportSessionId);
                _ = OwnViewAsync(view);
                return result;
            }

            view.Dispose();
            await authority.ChangeAsync(new StopRemoteSupportV3(opened.Key, Guid.NewGuid(), opened.Operator), ct).ConfigureAwait(false);
            return new(RemoteSupportV3Disposition.TargetBusy);
        }
        finally { edge.OpenLock.Release(); }
    }

    public async Task ApplyAgentStatusAsync(RemoteSupportV3ControlEdge edge, RemoteSupportV3AgentStatus update, CancellationToken ct)
    {
        if (!Guid.TryParseExact(update.SessionId, "D", out var id) || id == Guid.Empty) return;

        var key = new RemoteSupportSessionKey(edge.Client.TenantId, edge.Client.AgentId, id);
        var view = FindView(key);
        // A terminal report can arrive just after the media call closes.
        // Preserve the disposition for the exact authenticated agent fence.
        var session = view?.Session;
        if (session is null && update.Stage is RemoteSupportV3AgentStage.Stop or
            RemoteSupportV3AgentStage.TargetUnavailable or RemoteSupportV3AgentStage.CaptureFailed)
            session = await store.GetAsync(key, ct).ConfigureAwait(false);
        if (session?.Agent != edge.Agent)
        {
            if (update.Stage == RemoteSupportV3AgentStage.Stop)
                logger.LogDebug("Remote Support V3 local Stop ignored for session {SessionId}, connection {ConnectionId}, epoch {ConnectionEpoch}: session or fence changed.",
                    id, edge.Agent.ConnectionId, edge.Agent.ConnectionEpoch);
            return;
        }

        var action = update.Stage switch
        {
            RemoteSupportV3AgentStage.AllowView => RemoteSupportV3AgentAction.AllowView,
            RemoteSupportV3AgentStage.DenyView => RemoteSupportV3AgentAction.DenyView,
            RemoteSupportV3AgentStage.Ready => RemoteSupportV3AgentAction.Ready,
            RemoteSupportV3AgentStage.ManagedReady => RemoteSupportV3AgentAction.ManagedReady,
            RemoteSupportV3AgentStage.Stop => RemoteSupportV3AgentAction.Stop,
            RemoteSupportV3AgentStage.TargetUnavailable or RemoteSupportV3AgentStage.CaptureFailed => RemoteSupportV3AgentAction.Fail,
            _ => (RemoteSupportV3AgentAction?)null
        };
        if (action is null) return;
        var failure = (update.Stage, update.EndReason) switch
        {
            (RemoteSupportV3AgentStage.TargetUnavailable or RemoteSupportV3AgentStage.CaptureFailed,
                RemoteSupportV3ViewEndReason.DesktopUnavailable) => "windows_desktop_unavailable",
            (RemoteSupportV3AgentStage.TargetUnavailable or RemoteSupportV3AgentStage.CaptureFailed,
                RemoteSupportV3ViewEndReason.LogonChanged) => "windows_logon_changed",
            (RemoteSupportV3AgentStage.TargetUnavailable, _) => "target_unavailable",
            (RemoteSupportV3AgentStage.CaptureFailed, _) => "capture_failed",
            _ => null
        };
        var result = await authority.ChangeAsync(new RemoteSupportV3AgentChange(key, Guid.NewGuid(),
            edge.Agent, session.Target, action.Value, failure), ct).ConfigureAwait(false);
        if (view is not null && result.Session is { } snapshot)
        {
            view.UpdateDeadline(snapshot);
            RemoteSupportV3Diagnostics.Lifecycle.Add(1, new KeyValuePair<string, object?>("stage", update.Stage.ToString()));
        }
        logger.LogDebug("Remote Support V3 session {SessionId} reported {Stage}, end reason {EndReason}, on connection {ConnectionId}, epoch {ConnectionEpoch}: {Disposition}.",
            id, update.Stage, update.EndReason, edge.Agent.ConnectionId, edge.Agent.ConnectionEpoch, result.Disposition);
        if (action is RemoteSupportV3AgentAction.Ready or RemoteSupportV3AgentAction.ManagedReady &&
            result.Session is { State: RemoteSupportV3State.AwaitingFirstFrame } ready)
            view?.MarkReady(ready);
    }

    public async Task<bool> BeginViewerAsync(RemoteSupportV3LocalView view, CancellationToken ct)
    {
        var snapshot = await authority.GetAsync(view.Session.Key, view.Session.Operator, ct).ConfigureAwait(false);
        if (snapshot is null || snapshot.Agent != view.Edge.Agent || snapshot.Target != view.Session.Target)
            return false;
        if (!snapshot.IsTerminal && snapshot is { RouteEpoch: 0, ReconnectDeadlineUtc: not null })
        {
            var resumed = await RouteAsync(view, 0, RemoteSupportV3RelayAction.ResumeBeforeRoute, ct).ConfigureAwait(false);
            if (resumed is not { Disposition: RemoteSupportV3Disposition.Applied, Session: { } current })
                return false;
            snapshot = current;
        }
        view.UpdateDeadline(snapshot);
        return !snapshot.IsTerminal && view.RequestConsent();
    }

    public async Task<RemoteSupportV3Session?> AcquireAsync(RemoteSupportV3LocalView view,
        RemoteSupportV3ViewerAttachment attachment)
    {
        // Observe the result even if the socket closes during the commit so that
        // its finally block can detach the exact route that was allocated.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(view.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var result = await RouteAsync(view, view.RouteEpoch, RemoteSupportV3RelayAction.Acquire, budget.Token).ConfigureAwait(false);
        if (result is not { Disposition: RemoteSupportV3Disposition.Applied, Session.Route: { } route })
            return null;

        attachment.RouteEpoch = route.Epoch;
        view.UpdateDeadline(result.Session!);
        var grant = view.IssueAgentGrant(attachment, route.Epoch);
        if (grant is null || !view.Edge.TrySend(new() { Media = grant })) return null;

        return result.Session;
    }

    public async Task<RemoteSupportV3Result> RouteAsync(RemoteSupportV3LocalView view, long epoch, RemoteSupportV3RelayAction action, CancellationToken ct)
    {
        var result = await authority.ChangeAsync(new RemoteSupportV3RelayChange(view.Session.Key, Guid.NewGuid(), _ownerId, epoch, action), ct)
            .ConfigureAwait(false);
        RemoteSupportV3Diagnostics.RouteChanges.Add(1, new KeyValuePair<string, object?>("action", action.ToString()),
            new KeyValuePair<string, object?>("outcome", result.Disposition.ToString()));
        return result;
    }

    public async Task DisconnectAsync(RemoteSupportV3LocalView view, RemoteSupportV3ViewerAttachment attachment)
    {
        await attachment.StopMediaAsync().ConfigureAwait(false);
        try
        {
            if (view.Token.IsCancellationRequested) return;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var epoch = attachment.RouteEpoch;
            if (epoch == 0 && view.RouteEpoch != 0) return; // Recovery did not acquire a replacement route.
            var action = epoch == 0 ? RemoteSupportV3RelayAction.DetachBeforeRoute : RemoteSupportV3RelayAction.Disconnect;
            var disconnected = await RouteAsync(view, epoch, action, budget.Token).ConfigureAwait(false);
            var snapshot = disconnected.Session ?? await authority.GetAsync(view.Session.Key, view.Session.Operator, budget.Token)
                .ConfigureAwait(false);
            if (snapshot is not null) view.UpdateDeadline(snapshot);
        }
        catch (Exception exception)
        {
            logger.LogWarning("Remote Support V3 could not record route disconnect ({FailureType}). The owner lease will expire.",
                exception.GetType().Name);
        }
        finally
        {
            view.ReleaseViewer(attachment);
            attachment.Dispose();
        }
    }

    public async Task RevokeViewerAsync(RemoteSupportV3LocalView view)
    {
        view.Cancel();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await authority.ChangeAsync(new StopRemoteSupportV3(view.Session.Key, Guid.NewGuid(), view.Session.Operator,
            "operator_unauthorized"), budget.Token).ConfigureAwait(false);
    }

    private bool CanAdmit(int tenantId) =>
        _views.Count < RemoteSupportV3Session.MaximumActiveSessions &&
        _views.Keys.Count(key => key.TenantId == tenantId) < RemoteSupportV3Session.MaximumActiveSessionsPerTenant;

    private static void RecordViewCapacity() => RemoteSupportV3Diagnostics.Admission.Add(1,
        new KeyValuePair<string, object?>("plane", "view"), new KeyValuePair<string, object?>("outcome", "capacity"));

    private async Task OwnViewAsync(RemoteSupportV3LocalView view)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, view.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (view.Token.IsCancellationRequested)
        {
            if (view.Edge.Token.IsCancellationRequested)
            {
                try
                {
                    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var session = view.Session;
                    logger.LogWarning("Remote Support control lost session={SessionId} owner={OwnerId} connectionEpoch={ConnectionEpoch} routeEpoch={RouteEpoch} state={State} revision={Revision}",
                        session.Key.RemoteSupportSessionId, _ownerId, session.Agent.ConnectionEpoch, session.RouteEpoch, session.State, session.Revision);
                    await authority.ChangeAsync(new RemoteSupportV3AgentChange(session.Key, Guid.NewGuid(), session.Agent,
                        session.Target, RemoteSupportV3AgentAction.Fail, "control_gateway_disconnected"), budget.Token).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    logger.LogWarning("Remote Support V3 could not record control loss ({FailureType}).", exception.GetType().Name);
                }
            }
        }
        finally
        {
            // Enqueue Stop before releasing the local reservation. A subsequent
            // Request on this edge must follow cleanup of the previous helper.
            var key = view.Session.Key;
            var stopQueued = view.Edge.TrySend(new() { StopSessionId = key.RemoteSupportSessionId.ToString("D") });
            var removed = _views.TryRemove(new KeyValuePair<RemoteSupportSessionKey, RemoteSupportV3LocalView>(key, view));
            if (removed)
                RemoteSupportV3Diagnostics.ActiveViews.Add(-1);
            view.Dispose();
            view.Cleanup.TrySetResult();
            logger.LogDebug("Remote Support V3 released view {SessionId}, connection {ConnectionId}, epoch {ConnectionEpoch}: stopQueued={StopQueued}, removed={Removed}.",
                key.RemoteSupportSessionId, view.Edge.Agent.ConnectionId, view.Edge.Agent.ConnectionEpoch, stopQueued, removed);
        }
    }

}

internal sealed class RemoteSupportV3ControlEdge : IDisposable
{
    private readonly object _lifetimeGate = new();
    private readonly CancellationTokenSource _stopping;
    private readonly Channel<RemoteSupportV3GatewayControl> _messages = Channel.CreateBounded<RemoteSupportV3GatewayControl>(4);
    private RemoteSupportV3Inventory? _inventory;

    public RemoteSupportV3ControlEdge(ClientKey client, RemoteSupportV3Agent agent, CancellationToken ct,
        bool attendedInput = false, bool adaptiveCapture = false, bool managedDesktop = false, bool browserRdp = false, string? listenerPin = null, bool paste = false,
        bool voice = false, bool microphone = false)
    {
        Client = client;
        Agent = agent;
        AttendedInput = attendedInput;
        AdaptiveCapture = adaptiveCapture;
        ManagedDesktop = managedDesktop;
        BrowserRdp = browserRdp;
        Paste = paste;
        Voice = voice;
        Microphone = microphone;
        ListenerPin = listenerPin is { Length: 64 } && listenerPin.All(char.IsAsciiHexDigit) ? listenerPin : null;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Token = _stopping.Token;
    }

    public ClientKey Client { get; }
    public bool AttendedInput { get; }
    public bool AdaptiveCapture { get; }
    public bool ManagedDesktop { get; }
    public bool BrowserRdp { get; }
    public bool Paste { get; }
    public bool Voice { get; }
    public bool Microphone { get; }
    public string? ListenerPin { get; }
    public RemoteSupportV3Agent Agent { get; }
    public CancellationToken Token { get; }
    public SemaphoreSlim OpenLock { get; } = new(1);
    public RemoteSupportV3Inventory? Inventory => Volatile.Read(ref _inventory);
    public ChannelReader<RemoteSupportV3GatewayControl> Commands => _messages.Reader;

    public void Cancel()
    {
        lock (_lifetimeGate)
        {
            if (!Token.IsCancellationRequested) _stopping.Cancel();
            _messages.Writer.TryComplete();
        }
    }

    public void Dispose()
    {
        lock (_lifetimeGate) _stopping.Dispose();
    }

    public bool TrySend(RemoteSupportV3GatewayControl command)
    {
        if (Token.IsCancellationRequested) return false;
        if (_messages.Writer.TryWrite(command)) return true;
        // A dead control edge cannot carry Stop. End the stream, which cancels
        // its local helper and all of the media connections it owns.
        Cancel();
        return false;
    }

    public bool TrySendInputSignal(RemoteSupportV3GatewayControl command) =>
        !Token.IsCancellationRequested && _messages.Writer.TryWrite(command);

    public bool SetInventory(RemoteSupportV3WindowsInventory received, long now)
    {
        if (received.Generation <= 0 || received.Targets.Count > RemoteSupportV3Protocol.MaximumTargets ||
            received.Targets.Any(target => target.SessionId <= 0 ||
                !RemoteSupportV3Protocol.ValidFingerprint(target.LogonFingerprint) ||
                (target.ManagedDesktopAccountFingerprint.Length != 0 && (!ManagedDesktop || !target.ManagedDesktopEligible ||
                    !RemoteSupportV3Protocol.ValidFingerprint(target.ManagedDesktopAccountFingerprint))) ||
                !RemoteSupportV3Protocol.ValidText(target.Label, RemoteSupportV3Protocol.MaximumLabelLength)) ||
            received.Targets.Select(target => target.SessionId).Distinct().Count() != received.Targets.Count)
            return false;

        var current = Inventory;
        if (current is not null && (received.Generation < current.Generation ||
            received.Generation == current.Generation && !received.Targets.SequenceEqual(current.Targets)))
            return false;

        Volatile.Write(ref _inventory, new(received.Generation, received.Targets.ToArray(), now));
        return true;
    }
}

internal sealed record RemoteSupportV3Inventory(long Generation, RemoteSupportV3WindowsTarget[] Targets, long Updated)
{
    public bool IsFresh(long now, TimeProvider clock) => clock.GetElapsedTime(Updated, now) <= TimeSpan.FromSeconds(15);

    public RemoteSupportV3WindowsTarget? FindEnrollmentTarget() =>
        FindUniqueManagedTarget(target => RemoteSupportV3Protocol.ValidFingerprint(target.ManagedDesktopAccountFingerprint));

    public RemoteSupportV3WindowsTarget? FindManagedTarget(RemoteSupportV3ManagedDesktopEnrollment enrollment) =>
        FindUniqueManagedTarget(target => enrollment.MatchesLogon(target.SessionId, target.LogonFingerprint) &&
            enrollment.MatchesAccount(target.ManagedDesktopAccountFingerprint));

    private RemoteSupportV3WindowsTarget? FindUniqueManagedTarget(Func<RemoteSupportV3WindowsTarget, bool> matches)
    {
        var targets = Targets.Where(target => target.ManagedDesktopEligible && matches(target)).Take(2).ToArray();
        return targets.Length == 1 ? targets[0] : null;
    }
}

internal sealed partial class RemoteSupportV3LocalView : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime;
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly TaskCompletionSource<RemoteSupportV3Session> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AttachGrant? _viewerGrant;
    private AttachGrant? _agentGrant;
    private RemoteSupportV3ViewerAttachment? _attachment;
    private bool _consentSent;
    private long _routeEpoch;
    private long _revision;

    public RemoteSupportV3LocalView(RemoteSupportV3Session session, RemoteSupportV3ControlEdge edge,
        RemoteSupportV3ConsentRequest consent, Guid? viewerInstance, TimeProvider clock)
    {
        Session = session;
        Edge = edge;
        Consent = consent;
        ViewerInstance = viewerInstance;
        _clock = clock;
        _started = clock.GetTimestamp();
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(edge.Token);
        Token = _lifetime.Token;
        UpdateDeadline(session);
    }

    public RemoteSupportV3Session Session { get; }
    public RemoteSupportV3ControlEdge Edge { get; }
    public Guid? ViewerInstance { get; }
    private RemoteSupportV3ConsentRequest Consent { get; }
    public long RouteEpoch => Interlocked.Read(ref _routeEpoch);
    public CancellationToken Token { get; }
    public Task<RemoteSupportV3Session> Ready => _ready.Task;
    public TaskCompletionSource Cleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool HasCurrentManagedTarget() => !Session.ManagedDesktopEnrollmentId.HasValue ||
        (Edge.Inventory is { } inventory && inventory.IsFresh(_clock.GetTimestamp(), _clock) &&
         inventory.Targets.Any(target => target.ManagedDesktopEligible && target.SessionId == Session.Target.WindowsSessionId &&
             target.LogonFingerprint == Session.Target.LogonFingerprint &&
             target.ManagedDesktopAccountFingerprint == Consent.Target.ManagedDesktopAccountFingerprint));

    public void Cancel()
    {
        lock (_gate)
        {
            if (!Token.IsCancellationRequested) _lifetime.Cancel();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            ClearGrant(ref _viewerGrant);
            ClearGrant(ref _agentGrant);
            ClearGrant(ref _controlGrant);
            ClearGrant(ref _voiceGrant);
            _lifetime.Dispose();
        }
    }

    public void MarkReady(RemoteSupportV3Session session) => _ready.TrySetResult(session);

    public void UpdateDeadline(RemoteSupportV3Session snapshot)
    {
        lock (_gate)
        {
            if (Token.IsCancellationRequested || snapshot.Revision < _revision) return;
            _revision = snapshot.Revision;
            Interlocked.Exchange(ref _routeEpoch, snapshot.RouteEpoch);
            if (snapshot.IsTerminal)
            {
                _lifetime.Cancel();
                return;
            }

            var deadline = snapshot.State switch
            {
                RemoteSupportV3State.AwaitingConsent => snapshot.ConsentDeadlineUtc,
                RemoteSupportV3State.Preparing => snapshot.ConsentDeadlineUtc + RemoteSupportV3Session.PreparationAllowance,
                _ => snapshot.ExpiresAtUtc
            };
            if (deadline > snapshot.ExpiresAtUtc) deadline = snapshot.ExpiresAtUtc;
            if (snapshot.ReconnectDeadlineUtc is { } reconnect && reconnect < deadline) deadline = reconnect;
            var remaining = deadline - Session.CreatedAtUtc - _clock.GetElapsedTime(_started);
            _lifetime.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }
    }

    public bool RequestConsent()
    {
        lock (_gate)
        {
            if (Token.IsCancellationRequested || !HasCurrentManagedTarget()) return false;
            if (_consentSent) return true;
            var elapsed = _clock.GetElapsedTime(_started);
            var consent = Session.ConsentDeadlineUtc - Session.CreatedAtUtc - elapsed;
            var lifetime = Session.ExpiresAtUtc - Session.CreatedAtUtc - elapsed;
            if (consent.TotalSeconds < 1 || lifetime.TotalSeconds < 1) return false;
            var request = Consent.Clone();
            request.ConsentTimeoutSeconds = (uint)consent.TotalSeconds;
            request.LifetimeSeconds = (uint)lifetime.TotalSeconds;
            _consentSent = Edge.TrySend(new() { Request = request });
            return _consentSent;
        }
    }

    public RemoteSupportV3ViewerTicket? IssueViewerTicket(RemoteSupportV3Operator login, Guid? instance)
    {
        lock (_gate)
        {
            if (Token.IsCancellationRequested || login != Session.Operator || instance != ViewerInstance || _attachment is not null ||
                !HasCurrentManagedTarget())
                return null;
            ClearGrant(ref _viewerGrant);
            _viewerGrant = AttachGrant.Create(_clock, RouteEpoch + 1);
            return new(WebEncoders.Base64UrlEncode(_viewerGrant.Bytes));
        }
    }

    public RemoteSupportV3ViewerAttachment? AttachViewer(RemoteSupportV3Operator login, byte[] grant)
    {
        lock (_gate)
        {
            if (Token.IsCancellationRequested || login != Session.Operator || _attachment is not null || !HasCurrentManagedTarget() ||
                _viewerGrant?.Matches(grant, _clock, RouteEpoch + 1) != true)
                return null;

            ClearGrant(ref _viewerGrant);
            _attachment = new(Token, _clock);
            return _attachment;
        }
    }

    public void ReleaseViewer(RemoteSupportV3ViewerAttachment attachment)
    {
        lock (_gate)
        {
            if (_attachment != attachment) return;
            ClearGrant(ref _agentGrant);
            ClearGrant(ref _controlGrant);
            ClearGrant(ref _voiceGrant);
            _attachment = null;
        }
    }

    public RemoteSupportV3MediaGrant? IssueAgentGrant(RemoteSupportV3ViewerAttachment attachment, long epoch)
    {
        lock (_gate)
        {
            if (Token.IsCancellationRequested || _attachment != attachment || epoch != RouteEpoch) return null;
            ClearGrant(ref _agentGrant);
            _agentGrant = AttachGrant.Create(_clock, epoch);
            return new()
            {
                SessionId = Session.Key.RemoteSupportSessionId.ToString("D"),
                RouteEpoch = epoch,
                Grant = Google.Protobuf.ByteString.CopyFrom(_agentGrant.Bytes)
            };
        }
    }

    public RemoteSupportV3ViewerAttachment? AttachMedia(RemoteSupportV3Agent agent, RemoteSupportV3MediaGrant routing)
    {
        lock (_gate)
        {
            if (Token.IsCancellationRequested || _attachment is not { } attachment || attachment.MediaToken.IsCancellationRequested ||
                agent != Session.Agent || routing.RouteEpoch != RouteEpoch ||
                _agentGrant?.Matches(routing.Grant.Span, _clock, routing.RouteEpoch) != true)
                return null;

            ClearGrant(ref _agentGrant);
            return attachment;
        }
    }

    public bool IsRetiredMediaRoute(long epoch)
    {
        lock (_gate)
        {
            return epoch > 0 && epoch <= RouteEpoch &&
                (_attachment is not { } attachment || attachment.RouteEpoch != epoch || attachment.MediaToken.IsCancellationRequested);
        }
    }

    private static void ClearGrant(ref AttachGrant? grant)
    {
        if (grant is null) return;
        CryptographicOperations.ZeroMemory(grant.Bytes);
        grant = null;
    }

    private sealed record AttachGrant(byte[] Bytes, long IssuedAt, long Epoch)
    {
        public static AttachGrant Create(TimeProvider clock, long epoch) =>
            new(RandomNumberGenerator.GetBytes(RemoteSupportV3Protocol.GrantBytes), clock.GetTimestamp(), epoch);

        public bool Matches(ReadOnlySpan<byte> supplied, TimeProvider clock, long epoch) => Epoch == epoch &&
            clock.GetElapsedTime(IssuedAt) < TimeSpan.FromSeconds(15) &&
            CryptographicOperations.FixedTimeEquals(Bytes, supplied);
    }
}

internal sealed class RemoteSupportV3ViewerAttachment : IDisposable
{
    private readonly CancellationTokenSource _mediaStopping;

    public RemoteSupportV3ViewerAttachment(CancellationToken lifetime, TimeProvider clock)
    {
        _mediaStopping = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        MediaToken = _mediaStopping.Token;
        Flow = new(clock);
    }

    public RemoteSupportV3ViewerFlow Flow { get; }
    public long RouteEpoch { get; set; }
    public CancellationToken MediaToken { get; }
    public TaskCompletionSource<RemoteSupportV3AgentMediaConnection> Media { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task StopMediaAsync() => _mediaStopping.CancelAsync();
    public void Dispose() => _mediaStopping.Dispose();
}
