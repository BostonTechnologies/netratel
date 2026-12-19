using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.WebUtilities;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed partial class RemoteSupportV3Runtime
{
    public async Task<bool> RequestControlAsync(RemoteSupportV3LocalView view, RemoteSupportV3ControlAttempt attempt,
        RemoteSupportV3Operator actor, CancellationToken ct)
    {
        if (!attempt.Attachment.Flow.HasFreshRender) return false;
        var result = await authority.ChangeAsync(new RequestRemoteSupportV3Control(view.Session.Key, attempt.Id,
            _ownerId, attempt.Epoch, actor), ct).ConfigureAwait(false);
        if (result is not { Disposition: RemoteSupportV3Disposition.Applied, Session.Controller: { } pending })
            return false;

        var remaining = pending.ExpiresAtUtc - result.Session.UpdatedAtUtc;
        return remaining.TotalSeconds >= 1 && view.Edge.TrySendInputSignal(new()
        {
            InputOffer = new()
            {
                SessionId = view.Session.Key.RemoteSupportSessionId.ToString("D"),
                RouteEpoch = attempt.Epoch,
                ControllerId = attempt.Id.ToString("D"),
                ConsentTimeoutSeconds = (uint)remaining.TotalSeconds,
                AttachGrant = attempt.AgentGrant(),
                ManagedDesktopEnrollmentId = view.Session.ManagedDesktopEnrollmentId?.ToString("D") ?? string.Empty,
                InputResults = true,
                Paste = attempt.Paste
            }
        });
    }

    public async Task<TimeSpan?> DecideControlAsync(RemoteSupportV3LocalView view, RemoteSupportV3ControlAttempt attempt,
        RemoteSupportV3Agent agent, bool allowed, CancellationToken ct)
    {
        var sentAt = clock.GetTimestamp();
        var result = await authority.ChangeAsync(new DecideRemoteSupportV3Control(view.Session.Key, Guid.NewGuid(),
            _ownerId, attempt.Epoch, attempt.Id, agent, view.Session.Target, allowed), ct).ConfigureAwait(false);
        if (result is not { Disposition: RemoteSupportV3Disposition.Applied, Session.Controller: { Granted: true } grant })
            return null;

        var remaining = grant.ExpiresAtUtc - result.Session.UpdatedAtUtc - clock.GetElapsedTime(sentAt);
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    public async Task<bool> HasControlGrantAsync(RemoteSupportV3LocalView view, RemoteSupportV3ControlAttempt attempt,
        RemoteSupportV3Operator actor, CancellationToken ct)
    {
        var session = await authority.GetAsync(view.Session.Key, actor, ct).ConfigureAwait(false);
        return session is { State: RemoteSupportV3State.Viewing, Route: { } route, Controller: { Granted: true } grant } &&
            session.Operator == actor && session.Agent == view.Edge.Agent && session.Target == view.Session.Target &&
            session.RouteEpoch == attempt.Epoch && route.Epoch == attempt.Epoch && route.Owner == _ownerId &&
            grant.Id == attempt.Id && !attempt.Token.IsCancellationRequested;
    }

    public async Task ReleaseControlAsync(RemoteSupportV3LocalView view, RemoteSupportV3ControlAttempt attempt)
    {
        _ = view.Edge.TrySendInputSignal(new() { StopControllerId = attempt.Id.ToString("D") });
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await authority.ChangeAsync(new ReleaseRemoteSupportV3Control(view.Session.Key, Guid.NewGuid(),
                _ownerId, attempt.Epoch, attempt.Id), budget.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            logger.LogWarning("Remote Support controller release could not be recorded ({FailureType}).",
                error.GetType().Name);
        }
        finally { view.ReleaseControl(attempt); }
    }
}

internal sealed partial class RemoteSupportV3LocalView
{
    private AttachGrant? _controlGrant;
    private RemoteSupportV3ControlAttempt? _controller;

    public RemoteSupportV3ViewerTicket? IssueControlTicket(RemoteSupportV3Operator actor, Guid instance)
    {
        lock (_gate)
        {
            if (ControlBlocker(actor) is not null || instance != ViewerInstance) return null;
            ClearGrant(ref _controlGrant);
            _controlGrant = AttachGrant.Create(_clock, RouteEpoch);
            return new(WebEncoders.Base64UrlEncode(_controlGrant.Bytes));
        }
    }

    public RemoteSupportV3ControlAttempt? AttachControl(RemoteSupportV3Operator actor, byte[] ticket)
    {
        lock (_gate)
        {
            if (ControlBlocker(actor) is not null || _attachment is not { } attachment ||
                _controlGrant?.Matches(ticket, _clock, RouteEpoch) != true)
                return null;

            ClearGrant(ref _controlGrant);
            _controller = new(attachment, RouteEpoch);
            return _controller;
        }
    }

    public string? GetControlBlocker(RemoteSupportV3Operator actor)
    {
        lock (_gate) return ControlBlocker(actor);
    }

    private string? ControlBlocker(RemoteSupportV3Operator actor)
    {
        if (!Edge.AttendedInput) return RemoteSupportV3Readiness.ClientInputUnsupported;
        if (!Consent.InputAvailable) return RemoteSupportV3Readiness.ControlSessionRestartRequired;
        if (_controller is not null) return RemoteSupportV3Readiness.ControlInProgress;
        return !Token.IsCancellationRequested && HasCurrentManagedTarget() && actor == Session.Operator && ViewerInstance.HasValue &&
            _attachment is { RouteEpoch: > 0 } attachment && attachment.RouteEpoch == RouteEpoch &&
            !attachment.MediaToken.IsCancellationRequested && attachment.Flow.HasFreshRender
            ? null : RemoteSupportV3Readiness.ControlSessionNotReady;
    }

    public RemoteSupportV3ControlAttempt? ClaimControl(RemoteSupportV3Agent agent, Guid controllerId, long epoch, ByteString proof)
    {
        lock (_gate)
        {
            if (agent != Session.Agent || !HasCurrentManagedTarget() || _controller is not { } attempt || attempt.Token.IsCancellationRequested ||
                RouteEpoch != epoch || attempt.Epoch != epoch || attempt.Id != controllerId ||
                _attachment != attempt.Attachment || !attempt.ClaimAgent(proof))
                return null;
            return attempt;
        }
    }

    public void ReleaseControl(RemoteSupportV3ControlAttempt attempt)
    {
        lock (_gate)
        {
            if (_controller == attempt) _controller = null;
        }
    }
}

internal sealed class RemoteSupportV3ControlAttempt : IDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly byte[] _agentGrant = RandomNumberGenerator.GetBytes(RemoteSupportV3Protocol.GrantBytes);
    private bool _claimed;

    public RemoteSupportV3ControlAttempt(RemoteSupportV3ViewerAttachment attachment, long epoch)
    {
        Attachment = attachment;
        Epoch = epoch;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(attachment.MediaToken);
        Token = _lifetime.Token;
    }

    public Guid Id { get; } = Guid.NewGuid();
    public long Epoch { get; }
    public RemoteSupportV3ViewerAttachment Attachment { get; }
    public CancellationToken Token { get; }
    public RemoteSupportV3InputOutcome Refusal { get; set; }
    public bool Paste { get; set; }
    public TaskCompletionSource<RemoteSupportV3AgentInputConnection?> Connection { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ByteString AgentGrant() => ByteString.CopyFrom(_agentGrant);

    // The owning view serializes all claims.
    public bool ClaimAgent(ByteString supplied)
    {
        if (_claimed || !CryptographicOperations.FixedTimeEquals(_agentGrant, supplied.Span)) return false;
        _claimed = true;
        CryptographicOperations.ZeroMemory(_agentGrant);
        return true;
    }

    public Task StopAsync() => _lifetime.CancelAsync();

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_agentGrant);
        _lifetime.Dispose();
    }
}

internal sealed class RemoteSupportV3AgentInputConnection(
    IServerStreamWriter<RemoteSupportV3GatewayInput> output,
    CancellationToken token, TimeSpan lifetime)
{
    private readonly Channel<RemoteSupportV3AgentInput> _replies = Channel.CreateBounded<RemoteSupportV3AgentInput>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
    private readonly TaskCompletionSource<RemoteSupportV3InputOutcome> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _expectedReply;

    public CancellationToken Token { get; } = token;
    public TimeSpan Lifetime { get; } = lifetime;
    public Task<RemoteSupportV3InputOutcome> Ended => _ended.Task;

    public async Task ReadRepliesAsync(IAsyncStreamReader<RemoteSupportV3AgentInput> input)
    {
        try
        {
            while (await input.MoveNext(Token).ConfigureAwait(false))
            {
                var reply = input.Current;
                if (reply.Result is { Sequence: 0 } ended && IsTerminal(ended.Outcome))
                {
                    _ended.TrySetResult(ended.Outcome);
                    return;
                }
                var expected = Interlocked.Exchange(ref _expectedReply, 0);
                if (expected == 0 || (reply.Result is { } result ? result.Sequence != expected :
                    !reply.DesktopRefusedInput && reply.AcknowledgedSequence != expected) || !_replies.Writer.TryWrite(reply))
                    throw new IOException("The Client replied outside the current input exchange.");
            }
        }
        finally
        {
            _ended.TrySetResult(RemoteSupportV3InputOutcome.Unspecified);
            _replies.Writer.TryComplete();
        }
    }

    public async Task<RemoteSupportV3InputOutcome> SendAsync(ReadOnlyMemory<byte> packet, long sequence, bool actualInput, CancellationToken ct)
    {
        Volatile.Write(ref _expectedReply, sequence);
        await output.WriteAsync(new() { Input = ByteString.CopyFrom(packet.Span) }, ct).ConfigureAwait(false);
        RemoteSupportV3AgentInput reply;
        try { reply = await _replies.Reader.ReadAsync(ct).ConfigureAwait(false); }
        catch (ChannelClosedException)
        {
            var outcome = await Ended.ConfigureAwait(false);
            if (IsTerminal(outcome)) throw new RemoteSupportV3InputRefusedException(outcome);
            throw new IOException("The Client input stream closed.");
        }
        if (reply.DesktopRefusedInput) throw new RemoteSupportV3InputRefusedException(RemoteSupportV3InputOutcome.NativeRefused);
        if (reply.Result is not { } result) return RemoteSupportV3InputOutcome.Unspecified;
        if (IsTerminal(result.Outcome)) throw new RemoteSupportV3InputRefusedException(result.Outcome);
        if (packet.Span[RemoteSupportV3ControlProtocol.EventBytes - 1] == (byte)RemoteSupportV3InputKind.Paste ?
            result.Outcome is < RemoteSupportV3InputOutcome.ClipboardRefused or > RemoteSupportV3InputOutcome.ChordUncertain :
            actualInput ? result.Outcome is not (RemoteSupportV3InputOutcome.Injected or RemoteSupportV3InputOutcome.NoOp)
            : result.Outcome != RemoteSupportV3InputOutcome.Lifecycle)
            throw new IOException("The Client reply does not match the current input event.");
        return result.Outcome;
    }

    internal static bool IsTerminal(RemoteSupportV3InputOutcome outcome) =>
        outcome is >= RemoteSupportV3InputOutcome.NativeRefused and <= RemoteSupportV3InputOutcome.Expired;
}

internal sealed class RemoteSupportV3InputRefusedException(RemoteSupportV3InputOutcome outcome) : IOException
{
    public RemoteSupportV3InputOutcome Outcome { get; } = outcome;
}
