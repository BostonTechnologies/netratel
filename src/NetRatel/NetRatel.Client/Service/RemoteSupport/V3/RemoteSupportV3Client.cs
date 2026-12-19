using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal sealed partial class RemoteSupportV3Client(Uri endpoint, string executable, Action<string> log,
    Func<SecurityIdentifier?> readManagedDesktopAccount)
{
    private readonly WindowsSupportTarget _targets = new();
    private bool ManagedDesktopEnabled => readManagedDesktopAccount() is not null;
    private RemoteSupportV3WindowsInventory _inventory = new();
    private int _helperInUse;
    private readonly WindowsListenerCertificateProbe _certificate = new(WindowsSupportRdpHost.ListenerPin, log);

    public async Task RunForPresenceSessionAsync(GatewayPresenceSession presence, string accessToken, CancellationToken ct)
    {
        var retry = new GatewayReconnectPolicy(TimeProvider.System, Random.Shared.NextDouble, TimeSpan.FromSeconds(120));
        while (!ct.IsCancellationRequested)
        {
            retry.BeginAttempt();
            try
            {
                await RunControlAsync(presence, accessToken, retry, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (GatewayFailure.IsOwnerCancellation(exception, ct)) { return; }
            catch (Exception exception) when (RemoteSupportV3ControlWriter.CanReconnect(exception))
            {
                var delay = retry.FailureDelay();
                presence.Diagnostics.Failed(presence, RemoteSupportV3Protocol.ViewCapability, exception, ct.IsCancellationRequested ? null : delay, log);
                if (ct.IsCancellationRequested) return;
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RunControlAsync(GatewayPresenceSession presence, string accessToken, GatewayReconnectPolicy retry,
        CancellationToken ct)
    {
        using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            MaxReceiveMessageSize = RemoteSupportV3Protocol.MaximumControlBytes,
            MaxSendMessageSize = RemoteSupportV3Protocol.MaximumControlBytes
        });
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var control = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(channel);
        var managedDesktopAccount = readManagedDesktopAccount();
        var hello = ToHello(presence, managedDesktopAccount is not null);
        // Keep certificate store access outside the gateway's initial frame deadline.
        hello.RdpCertificateSha256 = await _certificate.ReadAsync(ct).ConfigureAwait(false);
        using var call = control.Connect(RpcHeaders(presence, accessToken), cancellationToken: stopped.Token);
        using var writer = new RemoteSupportV3ControlWriter(call.RequestStream, stopped.Token);
        await writer.SendAsync(new() { Hello = hello }, stopped.Token).ConfigureAwait(false);
        var publisher = PublishInventoryAsync(writer.SendAsync, presence, managedDesktopAccount, stopped.Token);
        ActiveView? view = null;
        Task? rdp = null;
        Task<bool>? pendingRead = null;
        var admitted = false;
        Exception? controlFailure = null;
        try
        {
            while (!stopped.IsCancellationRequested)
            {
                pendingRead = call.ResponseStream.MoveNext(stopped.Token);
                Task completed;
                try
                {
                    // Inventory is sent every five seconds and acknowledged by the gateway.
                    completed = await Task.WhenAny(pendingRead, publisher)
                        .WaitAsync(TimeSpan.FromSeconds(20), stopped.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    throw new RpcException(new(StatusCode.DeadlineExceeded, "Remote Support V3 control acknowledgement timed out."));
                }
                if (completed == publisher)
                {
                    var ended = publisher;
                    publisher = Task.CompletedTask;
                    await ended.ConfigureAwait(false);
                    throw new RpcException(new(StatusCode.Unavailable, "Remote Support V3 inventory publisher ended."));
                }
                var response = pendingRead;
                pendingRead = null;
                if (!await response.ConfigureAwait(false))
                    throw new RpcException(new(StatusCode.Unavailable, "Remote Support V3 control disconnected."));

                if (view is not null && view.Completion.IsCompleted)
                {
                    var finished = view;
                    view = null;
                    await FinishViewAsync(finished, presence).ConfigureAwait(false);
                }

                var command = call.ResponseStream.Current;
                switch (command.PayloadCase)
                {
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Accepted when command.Accepted:
                        retry.Acknowledged();
                        presence.Diagnostics.Recovered(presence, RemoteSupportV3Protocol.ViewCapability, log);
                        if (!admitted) log($"Remote Support V3 control gateway admitted. connection={presence.ConnectionId:D} epoch={presence.ConnectionEpoch}.");
                        admitted = true;
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Request when view is null:
                        var request = command.Request;
                        view = new(request.SessionId, request.ManagedDesktopEnrollmentId, stopped.Token);
                        view.Completion = RunViewAsync(view, request, presence, accessToken, writer.SendAsync, stopped.Token);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Media when view?.Id == command.Media.SessionId:
                        if (!view.Grants.Writer.TryWrite(command.Media))
                            await CancelViewAsync(view, RemoteSupportV3ViewEndReason.MediaTransport).ConfigureAwait(false);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.VoiceOffer when view?.Id == command.VoiceOffer.SessionId:
                        view.QueueVoice(command.VoiceOffer);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.StopVoice:
                        view?.StopVoice(command.StopVoice);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.InputOffer when view?.Id == command.InputOffer.SessionId:
                        view.QueueInput(command.InputOffer);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.RdpOffer when admitted:
                        // A fresh lease can be issued while the previous gRPC call unwinds.
                        // Wait within the attach budget without running two tunnels.
                        if (rdp is { IsCompleted: false } &&
                            !await RemoteSupportV3ControlWriter.WaitForRdpSlotAsync(rdp, stopped.Token).ConfigureAwait(false))
                        {
                            log($"Remote Support Windows tunnel cleanup still pending. epoch={presence.ConnectionEpoch}.");
                            break;
                        }
                        rdp = RunRdpTunnelAsync(command.RdpOffer, presence, accessToken, stopped.Token);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.StopControllerId:
                        if (view is not null)
                            await ObserveInputCancellationAsync(view.StopInputAsync(command.StopControllerId), view.Id).ConfigureAwait(false);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.StopSessionId when view?.Id == command.StopSessionId:
                        log($"Remote Support V3 stop requested by gateway. session={view.Id} epoch={presence.ConnectionEpoch}.");
                        await CancelViewAsync(view, RemoteSupportV3ViewEndReason.OperatorStop).ConfigureAwait(false);
                        // Give an immediately queued request a chance to reuse the helper slot,
                        // while leaving control messages free to progress if cleanup stalls.
                        await Task.WhenAny(view.Completion, Task.Delay(TimeSpan.FromSeconds(2), stopped.Token)).ConfigureAwait(false);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Request:
                        log($"Remote Support V3 previous view is still active or cleaning up. session={view?.Id} epoch={presence.ConnectionEpoch}.");
                        await ReportAsync(command.Request.SessionId, RemoteSupportV3AgentStage.TargetUnavailable,
                            writer.SendAsync, stopped.Token).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested && GatewayFailure.IsOwnerCancellation(error, stopped.Token))
                throw new OperationCanceledException(ct);
            controlFailure = error;
            throw;
        }
        finally
        {
            var shutdown = Task.WhenAll(stopped.CancelAsync(),
                ObserveStoppedAsync(publisher, stopped.Token),
                ObserveStoppedAsync(pendingRead ?? Task.CompletedTask, stopped.Token),
                rdp ?? Task.CompletedTask,
                view is null ? Task.CompletedTask : FinishViewAsync(view, presence));
            try
            {
                await shutdown.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!shutdown.IsCompleted)
            {
                log($"Warning: Remote Support V3 control cleanup exceeded its deadline. epoch={presence.ConnectionEpoch}.");
                _ = ObserveLateControlShutdownAsync(shutdown, presence.ConnectionEpoch);
            }
            catch (Exception error)
            {
                var cleanupFailure = shutdown.Exception ?? error;
                log($"Remote Support V3 control cleanup failed. epoch={presence.ConnectionEpoch} failure={GatewayFailure.Describe(cleanupFailure)}.");
                if (controlFailure is not null)
                    throw new AggregateException(controlFailure, cleanupFailure);
                throw;
            }
        }
    }

    private async Task FinishViewAsync(ActiveView view, GatewayPresenceSession presence)
    {
        var token = view.Token;
        try
        {
            try { await view.Completion.ConfigureAwait(false); }
            finally { view.Dispose(); }
        }
        catch (Exception error)
        {
            if (!GatewayFailure.IsOwnerCancellation(error, token))
                log($"Remote Support V3 view task failed. session={view.Id} connection={presence.ConnectionId:D} epoch={presence.ConnectionEpoch} failure={GatewayFailure.Describe(error)}.");
        }
    }

    private async Task ObserveLateControlShutdownAsync(Task shutdown, ulong epoch)
    {
        try { await shutdown.ConfigureAwait(false); }
        catch (Exception error)
        {
            log($"Remote Support V3 late control cleanup failed. epoch={epoch} failure={GatewayFailure.Describe(shutdown.Exception ?? error)}.");
        }
    }

    private async Task ObserveStoppedAsync(Task task, CancellationToken ct)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception exception) when (ct.IsCancellationRequested &&
            (GatewayFailure.IsOwnerCancellation(exception, ct) || RemoteSupportV3ControlWriter.CanReconnect(exception)))
        {
            log($"Remote Support V3 connection task ended ({exception.GetType().Name}).");
        }
    }

    private async Task PublishInventoryAsync(Func<RemoteSupportV3AgentControl, CancellationToken, Task> send,
        GatewayPresenceSession presence, SecurityIdentifier? managedDesktopAccount, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var firstPublication = true;
        do
        {
            if (!Equals(managedDesktopAccount, readManagedDesktopAccount()))
                throw new RpcException(new(StatusCode.Aborted, "The dedicated Windows account designation changed."));
            var targets = _targets.Enumerate(managedDesktopAccount);
            ct.ThrowIfCancellationRequested();
            var before = Volatile.Read(ref _inventory);
            var generation = targets.SequenceEqual(before.Targets) && before.Generation > 0
                ? before.Generation : checked(before.Generation + 1);
            var current = new RemoteSupportV3WindowsInventory { Generation = generation, Targets = { targets } };
            Volatile.Write(ref _inventory, current);
            await send(new() { Inventory = current }, ct).ConfigureAwait(false);
            if (firstPublication || generation != before.Generation)
                log($"Remote Support V3 inventory sent. connection={presence.ConnectionId:D} epoch={presence.ConnectionEpoch} generation={generation} eligibleSessions={targets.Count}.");
            firstPublication = false;
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private async Task RunViewAsync(ActiveView view, RemoteSupportV3ConsentRequest request,
        GatewayPresenceSession presence, string accessToken, Func<RemoteSupportV3AgentControl, CancellationToken, Task> send,
        CancellationToken controlToken)
    {
        var ownsHelper = Interlocked.CompareExchange(ref _helperInUse, 1, 0) == 0;
        var stage = RemoteSupportV3AgentStage.TargetUnavailable;
        var outcome = new RemoteSupportV3ViewOutcome(RemoteSupportV3ViewEndReason.HelperUnavailable);
        try
        {
            if (ownsHelper)
                (stage, outcome) = await OpenViewAsync(view, request, presence, accessToken, send).ConfigureAwait(false);
        }
        catch (Exception error) when (GatewayFailure.IsOwnerCancellation(error, view.Token))
        {
            outcome = new(view.StopReason);
        }
        catch (Exception error)
        {
            outcome = new(RemoteSupportV3ViewEndReason.CaptureFailure, FirstFailure: error);
        }
        finally
        {
            if (ownsHelper) Volatile.Write(ref _helperInUse, 0);
        }

        var details = outcome.FirstFailure is { } failure ? GatewayFailure.Describe(failure) : "none";
        var level = stage is RemoteSupportV3AgentStage.CaptureFailed or RemoteSupportV3AgentStage.TargetUnavailable &&
            outcome.Reason is not (RemoteSupportV3ViewEndReason.Cancelled or RemoteSupportV3ViewEndReason.OperatorStop)
            ? "Warning: " : string.Empty;
        log($"{level}Remote Support V3 view ended. session={view.Id} connection={presence.ConnectionId:D} epoch={presence.ConnectionEpoch} stage={stage} reason={outcome.Reason} exitCode={outcome.HelperExitCode?.ToString() ?? "unknown"} firstFailure={details}.");
        if (controlToken.IsCancellationRequested || stage == RemoteSupportV3AgentStage.Unspecified ||
            (view.Token.IsCancellationRequested && stage != RemoteSupportV3AgentStage.Stop))
            return;

        try { await ReportAsync(view.Id, stage, send, controlToken, outcome.Reason).ConfigureAwait(false); }
        catch (Exception error)
        {
            if (!GatewayFailure.IsOwnerCancellation(error, controlToken))
                log($"Remote Support V3 terminal view report failed. session={view.Id} epoch={presence.ConnectionEpoch} reason={outcome.Reason} failure={GatewayFailure.Describe(error)}.");
        }
    }

    private async Task<(RemoteSupportV3AgentStage Stage, RemoteSupportV3ViewOutcome Outcome)> OpenViewAsync(
        ActiveView view, RemoteSupportV3ConsentRequest request, GatewayPresenceSession presence, string accessToken,
        Func<RemoteSupportV3AgentControl, CancellationToken, Task> send)
    {
        var ct = view.Token;
        var inventory = Volatile.Read(ref _inventory);
        var managed = view.ManagedDesktopEnrollmentId.Length > 0;
        var managedAccount = managed ? readManagedDesktopAccount() : null;
        if (managed && (managedAccount is null || request.Target?.ManagedDesktopEligible != true ||
            !Guid.TryParseExact(view.ManagedDesktopEnrollmentId, "D", out var enrollment) || enrollment == Guid.Empty))
            return (RemoteSupportV3AgentStage.TargetUnavailable, new(RemoteSupportV3ViewEndReason.AccessRefused));
        if (request.Target is not { } target || request.InventoryGeneration != inventory.Generation ||
            !inventory.Targets.Contains(target) || !Guid.TryParseExact(view.Id, "D", out var id) || id == Guid.Empty ||
            request.LifetimeSeconds is 0 or > 1800 || request.ConsentTimeoutSeconds is 0 or > 1800 ||
            request.ConsentTimeoutSeconds > request.LifetimeSeconds)
            return (RemoteSupportV3AgentStage.TargetUnavailable, new(RemoteSupportV3ViewEndReason.HelperUnavailable));

        using var desktop = ComputerUse.DesktopPriority.Installed.BeginManual();
        var requestStarted = Stopwatch.GetTimestamp();
        view.SetDeadline(TimeSpan.FromSeconds(request.LifetimeSeconds));
        using var consent = CancellationTokenSource.CreateLinkedTokenSource(ct);
        consent.CancelAfter(TimeSpan.FromSeconds(request.ConsentTimeoutSeconds));

        var pipeName = WindowsSupportViewPipe.NamePrefix + Guid.NewGuid().ToString("N");
        using var image = WindowsSupportPackage.OpenVerified(executable, out var readiness);
        if (image is null)
        {
            log($"Warning: Remote Support V3 helper launch rejected. readiness={readiness}.");
            return (RemoteSupportV3AgentStage.TargetUnavailable, new(RemoteSupportV3ViewEndReason.IntegrityFailure));
        }
        consent.Token.ThrowIfCancellationRequested();

        using var targetToken = _targets.OpenMatchingToken(target, out var logonSid, out var logonChanged, managedAccount);
        if (targetToken is null || logonSid is null)
            return (RemoteSupportV3AgentStage.TargetUnavailable, new(logonChanged
                ? RemoteSupportV3ViewEndReason.LogonChanged : RemoteSupportV3ViewEndReason.HelperUnavailable));

        using var pipe = WindowsSupportProcess.CreatePipe(pipeName, logonSid);
        using var helper = WindowsSupportProcess.Launch(executable, targetToken, pipeName);
        image.Dispose();
        await pipe.WaitForConnectionAsync(consent.Token).ConfigureAwait(false);
        using (var current = _targets.OpenMatchingToken(target, out _, out logonChanged, managedAccount))
        {
            if (current is null || !helper.IsExpectedPeer(pipe, target.SessionId))
                return (RemoteSupportV3AgentStage.TargetUnavailable, new(logonChanged
                    ? RemoteSupportV3ViewEndReason.LogonChanged : RemoteSupportV3ViewEndReason.AccessRefused));
        }

        var spentSeconds = (int)Math.Ceiling(Stopwatch.GetElapsedTime(requestStarted).TotalSeconds);
        var consentSeconds = (int)request.ConsentTimeoutSeconds - spentSeconds;
        var lifetimeSeconds = (int)request.LifetimeSeconds - spentSeconds;
        if (consentSeconds <= 0)
            return (RemoteSupportV3AgentStage.TargetUnavailable, new(RemoteSupportV3ViewEndReason.Cancelled));

        await WindowsSupportViewPipe.WriteRequestAsync(pipe, new(target.SessionId, target.Label, request.OperatorName,
            request.Organization, request.Reason, consentSeconds, lifetimeSeconds, request.InputAvailable,
            view.ManagedDesktopEnrollmentId, request.ManagedDesktopAllDisplays), consent.Token).ConfigureAwait(false);
        var reply = new byte[1];
        await pipe.ReadExactlyAsync(reply, consent.Token).ConfigureAwait(false);
        switch ((LocalViewReply)reply[0])
        {
            case LocalViewReply.Denied:
                return (RemoteSupportV3AgentStage.DenyView, new(RemoteSupportV3ViewEndReason.Unspecified));
            case LocalViewReply.DesktopUnavailable:
                return (RemoteSupportV3AgentStage.TargetUnavailable, new(RemoteSupportV3ViewEndReason.DesktopUnavailable));
            case LocalViewReply.Allowed when !managed:
            case LocalViewReply.ManagedAllowed when managed:
                break;
            default:
                return (RemoteSupportV3AgentStage.TargetUnavailable, new(RemoteSupportV3ViewEndReason.HelperUnavailable));
        }

        consent.Token.ThrowIfCancellationRequested();
        if (!managed)
            await ReportAsync(view.Id, RemoteSupportV3AgentStage.AllowView, send, ct).ConfigureAwait(false);
        await ReportAsync(view.Id, managed ? RemoteSupportV3AgentStage.ManagedReady : RemoteSupportV3AgentStage.Ready,
            send, ct).ConfigureAwait(false);
        var outcome = await RunApprovedViewAsync(view, helper, pipe, pipeName, logonSid, target, managedAccount,
            presence, accessToken).ConfigureAwait(false);
        if (RemoteSupportV3ViewLifetime.NeedsLogonCheck(outcome.Reason) && _targets.HasLogonEnded(target))
            outcome = outcome with { Reason = RemoteSupportV3ViewEndReason.LogonChanged };
        return outcome.Reason switch
        {
            RemoteSupportV3ViewEndReason.LocalStop => (RemoteSupportV3AgentStage.Stop, outcome),
            RemoteSupportV3ViewEndReason.Cancelled => (RemoteSupportV3AgentStage.Unspecified, outcome with { Reason = view.StopReason }),
            _ => (RemoteSupportV3AgentStage.CaptureFailed, outcome)
        };
    }

    private async Task<RemoteSupportV3ViewOutcome> RunApprovedViewAsync(ActiveView view, WindowsSupportProcess helper,
        Stream pipe, string pipeName, System.Security.Principal.SecurityIdentifier logonSid,
        RemoteSupportV3WindowsTarget target, SecurityIdentifier? managedAccount, GatewayPresenceSession presence, string accessToken)
    {
        using var viewing = CancellationTokenSource.CreateLinkedTokenSource(view.Token);
        var exited = helper.Process.WaitForExitAsync(viewing.Token);
        var routes = RunMediaRoutesAsync(view, presence, accessToken, pipe, TargetIsCurrent, viewing.Token);
        var targetWatch = WatchTargetAsync(() => (managedAccount is null || managedAccount.Equals(readManagedDesktopAccount())) &&
            TargetIsCurrent(), viewing.Token);
        var input = Task.WhenAll(
            RunControlOffersAsync(view, helper, pipeName, logonSid, target, presence, accessToken, viewing.Token),
            RunVoiceOffersAsync(view, helper, pipeName, logonSid, target, presence, accessToken, viewing.Token));
        return await RemoteSupportV3ViewLifetime.CompleteAsync(exited, routes, targetWatch, input,
            () => helper.Process.HasExited ? helper.Process.ExitCode : null, viewing,
            message => log($"{message} session={view.Id} epoch={presence.ConnectionEpoch}.")).ConfigureAwait(false);

        bool TargetIsCurrent()
        {
            using var token = _targets.OpenMatchingToken(target, out _, out var logonChanged, managedAccount);
            if (logonChanged) throw new WindowsSupportLogonChangedException();
            return token is not null;
        }
    }

    private async Task RunMediaRoutesAsync(ActiveView view, GatewayPresenceSession presence, string accessToken, Stream pipe,
        Func<bool> targetIsCurrent, CancellationToken ct)
    {
        var previousEpoch = 0L;
        await foreach (var grant in view.Grants.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (grant.RouteEpoch <= previousEpoch)
                throw new IOException("The Remote Support route grant is stale.");
            previousEpoch = grant.RouteEpoch;
            view.BeginMediaRoute(grant.RouteEpoch);

            try
            {
                await RemoteSupportV3MediaClient.RunAsync(endpoint, presence, accessToken, grant, pipe, targetIsCurrent, ManagedDesktopEnabled, ct)
                    .ConfigureAwait(false);
            }
            catch (RpcException exception) when (!ct.IsCancellationRequested && GatewayReconnectPolicy.IsRecoverable(exception))
            {
                // The relay may replace the route without replacing the native
                // consent or helper. Only the next authenticated grant may use it.
                log($"Remote Support V3 media route retired ({exception.StatusCode}).");
            }
            finally { await ObserveInputCancellationAsync(view.EndMediaRouteAsync(), view.Id).ConfigureAwait(false); }
        }
    }

    private static async Task WatchTargetAsync(Func<bool> targetIsCurrent, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (!targetIsCurrent()) throw new IOException("The exact target is no longer active.");
        }
    }

    internal static RemoteSupportV3Presence ToHello(GatewayPresenceSession presence, bool managedDesktop) => new()
    {
        Version = RemoteSupportV3Protocol.Version,
        ConnectionId = presence.ConnectionId.ToString("D"),
        ConnectionEpoch = presence.ConnectionEpoch,
        ForegroundInput = true,
        PasteVersion = 1,
        VoiceVersion = 1,
        MicrophoneVersion = OperatingSystem.IsWindows() && WindowsSupportRdpHost.RecordingAllowed() ? 1u : 0u,
        AdaptiveCapture = true,
        ManagedDesktop = managedDesktop,
        BrowserRdp = true
    };

    internal static Metadata RpcHeaders(GatewayPresenceSession presence, string accessToken) =>
        new() { { "Authorization", $"Bearer {presence.GetAccessToken(accessToken)}" } };

    private static Task ReportAsync(string id, RemoteSupportV3AgentStage stage,
        Func<RemoteSupportV3AgentControl, CancellationToken, Task> send, CancellationToken ct,
        RemoteSupportV3ViewEndReason endReason = RemoteSupportV3ViewEndReason.Unspecified) =>
        send(new() { Status = new() { SessionId = id, Stage = stage, EndReason = endReason } }, ct);

    private async Task CancelViewAsync(ActiveView view, RemoteSupportV3ViewEndReason reason)
    {
        var observed = ObserveAsync();
        await Task.WhenAny(observed, Task.Delay(TimeSpan.FromMilliseconds(500))).ConfigureAwait(false);

        async Task ObserveAsync()
        {
            try { await view.CancelAsync(reason).ConfigureAwait(false); }
            catch (Exception error)
            {
                log($"Remote Support V3 view stop failed. session={view.Id} reason={reason} failure={GatewayFailure.Describe(error)}.");
            }
        }
    }

    private sealed partial class ActiveView(string id, string managedDesktopEnrollmentId, CancellationToken ct) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        public string Id { get; } = id;
        public string ManagedDesktopEnrollmentId { get; } = managedDesktopEnrollmentId;
        public CancellationToken Token => _stop.Token;
        public Channel<RemoteSupportV3MediaGrant> Grants { get; } = Channel.CreateBounded<RemoteSupportV3MediaGrant>(
            new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
        public Task Completion { get; set; } = Task.CompletedTask;
        public RemoteSupportV3ViewEndReason StopReason { get; private set; } = RemoteSupportV3ViewEndReason.Cancelled;
        public void SetDeadline(TimeSpan deadline) => _stop.CancelAfter(deadline);
        public Task CancelAsync(RemoteSupportV3ViewEndReason reason)
        {
            StopReason = reason;
            return _stop.CancelAsync();
        }
        public void Dispose()
        {
            Grants.Writer.TryComplete();
            CompleteInputOffers();
            EndVoiceOffers();
            _stop.Dispose();
        }
    }
}
