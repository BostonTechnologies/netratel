using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed class RemoteSupportV3ControlRelay(RemoteSupportV3Runtime runtime, RemoteSupportV3Admission admission,
    TimeProvider clock, ILogger<RemoteSupportV3ControlRelay> logger)
{
    public async Task RunAsync(WebSocket socket, RemoteSupportV3LocalView view, RemoteSupportV3Login login,
        bool inputResults, CancellationToken ct, bool paste = false)
    {
        RemoteSupportV3ControlAttempt? attempt = null;
        RemoteSupportV3AgentInputConnection? agent = null;
        var packet = new byte[paste ? RemoteSupportPaste.MaximumPacketBytes : RemoteSupportV3ControlProtocol.EventBytes];
        Task<int>? pending = null;
        var closeStatus = WebSocketCloseStatus.NormalClosure;
        var closeReason = "Remote control ended.";
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(ct, view.Token);
        try
        {
            attempt = await ReadTicketAsync(socket, view, login, closed.Token).ConfigureAwait(false);
            if (attempt is null || !await IsAuthorizedAsync(view, login, closed.Token).ConfigureAwait(false))
                return;

            attempt.Paste = paste && inputResults && await CanPasteAsync(view, login, closed.Token);
            using var consent = CancellationTokenSource.CreateLinkedTokenSource(closed.Token, attempt.Token);
            consent.CancelAfter(RemoteSupportV3ControlProtocol.ConsentTimeout + TimeSpan.FromSeconds(1));
            if (!await runtime.RequestControlAsync(view, attempt, login.Operator, consent.Token).ConfigureAwait(false))
                return;
            pending = ReadNext();
            var completed = await Task.WhenAny(pending, attempt.Connection.Task).WaitAsync(consent.Token).ConfigureAwait(false);
            if (completed == pending) return;
            agent = await attempt.Connection.Task.ConfigureAwait(false);
            if (agent is null)
            {
                if (attempt.Refusal is RemoteSupportV3InputOutcome.LocalPriorityUnavailable or RemoteSupportV3InputOutcome.DesktopUnavailable)
                    throw new RemoteSupportV3InputRefusedException(attempt.Refusal);
                await socket.SendAsync("NRD3"u8.ToArray().AsMemory(), WebSocketMessageType.Binary, true, consent.Token)
                    .ConfigureAwait(false);
                return;
            }

            using var active = CancellationTokenSource.CreateLinkedTokenSource(closed.Token, attempt.Token, agent.Token);
            active.CancelAfter(agent.Lifetime);
            var monitor = MonitorAsync(view, login, attempt, active);
            try
            {
                if (!await IsAuthorizedAsync(view, login, active.Token).ConfigureAwait(false)) return;
                var resumeAfter = attempt.Attachment.Flow.LastRenderedSequence;
                var approval = new byte[attempt.Paste ? 25 : inputResults ? 24 : 8];
                if (attempt.Paste) approval[24] = 1;
                "NRC3"u8.CopyTo(approval);
                BinaryPrimitives.WriteUInt32LittleEndian(approval.AsSpan(4), (uint)agent.Lifetime.TotalMilliseconds);
                if (inputResults) attempt.Id.TryWriteBytes(approval.AsSpan(8), bigEndian: true, out _);
                await socket.SendAsync(approval.AsMemory(), WebSocketMessageType.Binary, true, active.Token)
                    .ConfigureAwait(false);
                await SendInputAsync(socket, packet, pending, ReadNext, view, login, attempt, agent, resumeAfter, inputResults, active.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (active.IsCancellationRequested)
            {
                closeReason = AgentEndReason(agent, "input_revoked");
            }
            finally
            {
                await active.CancelAsync().ConfigureAwait(false);
                await monitor.ConfigureAwait(false);
            }
        }
        catch (RemoteSupportV3InputRefusedException error)
        {
            closeStatus = WebSocketCloseStatus.PolicyViolation;
            closeReason = RefusalReason(error.Outcome);
            RemoteSupportV3Diagnostics.InputOutcomes.Add(1, new KeyValuePair<string, object?>("outcome", closeReason));
            if (error.Outcome is not (RemoteSupportV3InputOutcome.LocalPriority or RemoteSupportV3InputOutcome.LocalStop or
                RemoteSupportV3InputOutcome.Expired or RemoteSupportV3InputOutcome.DesktopUnavailable))
                logger.LogWarning("Remote Support V3 native control refused for session {SessionId}, controller {ControllerId}, route {RouteEpoch}: {Outcome}.",
                    view.Session.Key.RemoteSupportSessionId, attempt?.Id, attempt?.Epoch, error.Outcome);
        }
        catch (RemoteSupportV3InputRejectedException error)
        {
            closeStatus = WebSocketCloseStatus.PolicyViolation;
            closeReason = error.Reason;
            RemoteSupportV3Diagnostics.InputOutcomes.Add(1, new KeyValuePair<string, object?>("outcome", closeReason));
        }
        catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException or
            Grpc.Core.RpcException or TimeoutException or global::Akka.Remote.RemoteException)
        {
            closeStatus = WebSocketCloseStatus.InternalServerError;
            closeReason = agent is null ? "input_relay_unavailable" : AgentEndReason(agent, "input_relay_unavailable");
            logger.LogDebug("Remote Support V3 input relay failed for session {SessionId}, controller {ControllerId} ({FailureType}).",
                view.Session.Key.RemoteSupportSessionId, attempt?.Id, error.GetType().Name);
        }
        finally
        {
            if (attempt is not null)
            {
                logger.LogInformation("Remote Support V3 controller {ControllerId} ended for session {SessionId}, route {RouteEpoch}: {Outcome}.",
                    attempt.Id, view.Session.Key.RemoteSupportSessionId, attempt.Epoch, closeReason);
                await attempt.StopAsync().ConfigureAwait(false);
                await runtime.ReleaseControlAsync(view, attempt).ConfigureAwait(false);
                attempt.Dispose();
            }
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await socket.CloseOutputAsync(closeStatus, closeReason, timeout.Token)
                        .ConfigureAwait(false);
                    // Cancelling a concurrent receive aborts the transport. Give
                    // the peer time to receive the close reason and reply through
                    // the proxy before cancelling. None of these bytes reach input.
                    if (pending is not null) await pending.WaitAsync(timeout.Token).ConfigureAwait(false);
                    while (socket.State == WebSocketState.CloseSent)
                        _ = await socket.ReceiveAsync(packet.AsMemory(), timeout.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException) { socket.Abort(); }
            }
            await closed.CancelAsync().ConfigureAwait(false);
            if (pending is not null) await ObserveReadAsync(pending).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(packet);
        }

        Task<int> ReadNext() => pending = RemoteSupportV3MediaWire.ReadViewerMessageAsync(socket, packet, closed.Token);
    }

    private static string AgentEndReason(RemoteSupportV3AgentInputConnection agent, string fallback) =>
        agent.Ended.IsCompletedSuccessfully && RemoteSupportV3AgentInputConnection.IsTerminal(agent.Ended.Result)
            ? RefusalReason(agent.Ended.Result) : fallback;

    private static string RefusalReason(RemoteSupportV3InputOutcome outcome) => outcome switch
    {
        RemoteSupportV3InputOutcome.HigherIntegrity => "input_higher_integrity",
        RemoteSupportV3InputOutcome.DesktopUnavailable => "input_desktop_unavailable",
        RemoteSupportV3InputOutcome.TargetChanged => "input_target_changed",
        RemoteSupportV3InputOutcome.LocalPriority => "input_local_priority",
        RemoteSupportV3InputOutcome.LocalStop => "input_local_stop",
        RemoteSupportV3InputOutcome.HeldReleaseFailed => "input_held_release_failed",
        RemoteSupportV3InputOutcome.LocalPriorityUnavailable => "input_local_priority_unavailable",
        RemoteSupportV3InputOutcome.Expired => "expired",
        _ => "input_native_refused"
    };

    private static async Task<RemoteSupportV3ControlAttempt?> ReadTicketAsync(WebSocket socket, RemoteSupportV3LocalView view,
        RemoteSupportV3Login login, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var bytes = new byte[RemoteSupportV3Protocol.GrantBytes];
        try
        {
            await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(socket, bytes, budget.Token).ConfigureAwait(false);
            return view.AttachControl(login.Operator, bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task SendInputAsync(WebSocket socket, byte[] packet, Task<int> received, Func<Task<int>> readNext,
        RemoteSupportV3LocalView view, RemoteSupportV3Login login, RemoteSupportV3ControlAttempt attempt,
        RemoteSupportV3AgentInputConnection agent, long resumeAfter, bool inputResults, CancellationToken ct)
    {
        using var rate = new TokenBucketRateLimiter(new()
        {
            AutoReplenishment = true, QueueLimit = 0, ReplenishmentPeriod = TimeSpan.FromMilliseconds(100),
            TokenLimit = 32, TokensPerPeriod = 16
        });
        using var pasteRate = new TokenBucketRateLimiter(new()
        {
            AutoReplenishment = true, QueueLimit = 0, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            TokenLimit = 4, TokensPerPeriod = 2
        });
        var sequence = new RemoteSupportV3InputSequence();
        var flow = attempt.Attachment.Flow;
        var acknowledgement = new byte[sizeof(long) + 1];
        var accepted = 0;
        var injected = 0;
        var noOp = 0;
        var legacy = 0;
        var acknowledged = 0;
        var discarded = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (await Task.WhenAny(agent.Ended, received).WaitAsync(sequence.ReadTimeout, clock, ct).ConfigureAwait(false) == agent.Ended)
                {
                    var ended = await agent.Ended.ConfigureAwait(false);
                    if (RemoteSupportV3AgentInputConnection.IsTerminal(ended)) throw new RemoteSupportV3InputRefusedException(ended);
                    throw new IOException("The Client input stream closed.");
                }
                var size = await received.ConfigureAwait(false);
                if (size == 0) return;
                using var permit = rate.AttemptAcquire();
                if (!permit.IsAcquired ||
                    !RemoteSupportPaste.Read(packet.AsSpan(0, size), clock.GetUtcNow(), out var input) || !sequence.TryAdvance(input))
                {
                    discarded++;
                    throw new RemoteSupportV3InputRejectedException("input_relay_rejected");
                }

                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
                exchange.CancelAfter(RemoteSupportV3ControlProtocol.InputTimeout);
                if (input.Kind == RemoteSupportV3InputKind.Activate &&
                    (input.RenderedSequence <= resumeAfter ||
                     !await IsAuthorizedAsync(view, login, exchange.Token).ConfigureAwait(false) ||
                     !await runtime.HasControlGrantAsync(view, attempt, login.Operator, exchange.Token).ConfigureAwait(false)))
                {
                    discarded++;
                    throw new RemoteSupportV3InputRejectedException("input_revoked");
                }

                // ACKs and input arrive on independent sockets. Give an ACK in flight
                // a bounded opportunity to reach the render gate before refusing input.
                if (input.Kind != RemoteSupportV3InputKind.Pause && !flow.AllowsInput(input))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), clock, exchange.Token).ConfigureAwait(false);
                    if (!flow.AllowsInput(input))
                    {
                        discarded++;
                        throw new RemoteSupportV3InputRejectedException("input_frame_stale");
                    }
                }

                var pasting = input.Kind == RemoteSupportV3InputKind.Paste;
                if (pasting)
                {
                    using var lease = pasteRate.AttemptAcquire();
                    if (!attempt.Paste || !lease.IsAcquired ||
                        !await CanPasteAsync(view, login, exchange.Token) ||
                        !await IsAuthorizedAsync(view, login, exchange.Token) ||
                        !await runtime.HasControlGrantAsync(view, attempt, login.Operator, exchange.Token) ||
                        !flow.AllowsInput(input) || !RemoteSupportPaste.Read(packet.AsSpan(0, size), clock.GetUtcNow(), out _))
                        throw new RemoteSupportV3InputRejectedException("input_revoked");
                }

                var realInput = input.Kind is >= RemoteSupportV3InputKind.Move and <= RemoteSupportV3InputKind.KeyUp;
                if (realInput) accepted++;
                var sentAt = clock.GetTimestamp();
                var outcome = await agent.SendAsync(packet.AsMemory(0, size), input.Sequence, realInput, exchange.Token).ConfigureAwait(false);
                if (pasting)
                {
                    CryptographicOperations.ZeroMemory(packet.AsSpan(0, size));
                    logger.LogInformation("Inbound paste {Outcome} for session {SessionId}, controller {ControllerId}, mode {Mode}.",
                        outcome, view.Session.Key.RemoteSupportSessionId, attempt.Id, Mode(view));
                }
                if (input.Kind == RemoteSupportV3InputKind.Pause)
                {
                    resumeAfter = flow.LastRenderedSequence;
                    RemoteSupportV3Diagnostics.InputPauses.Add(1);
                }
                else if (input.Kind == RemoteSupportV3InputKind.Activate)
                    RemoteSupportV3Diagnostics.InputActivations.Add(1);
                else if (realInput)
                {
                    if (outcome == RemoteSupportV3InputOutcome.Injected) injected++;
                    else if (outcome == RemoteSupportV3InputOutcome.NoOp) noOp++;
                    else legacy++;
                    RemoteSupportV3Diagnostics.InputOutcomes.Add(1, new KeyValuePair<string, object?>("outcome", outcome.ToString()));
                    RemoteSupportV3Diagnostics.InputRoundTrip.Record(clock.GetElapsedTime(sentAt).TotalMilliseconds);
                }
                BinaryPrimitives.WriteInt64LittleEndian(acknowledgement, input.Sequence);
                acknowledgement[sizeof(long)] = (byte)outcome;
                var length = inputResults && outcome != RemoteSupportV3InputOutcome.Unspecified
                    ? acknowledgement.Length : sizeof(long);
                await socket.SendAsync(acknowledgement.AsMemory(0, length), WebSocketMessageType.Binary, true, exchange.Token).ConfigureAwait(false);
                if (realInput) acknowledged++;
                received = readNext();
            }
        }
        finally
        {
            logger.LogInformation("Remote Support V3 input summary for session {SessionId}, controller {ControllerId}, route {RouteEpoch}: accepted={Accepted}, injected={Injected}, noOp={NoOp}, legacyAck={LegacyAck}, acknowledged={Acknowledged}, discarded={Discarded}.",
                view.Session.Key.RemoteSupportSessionId, attempt.Id, attempt.Epoch, accepted, injected, noOp, legacy, acknowledged, discarded);
        }
    }

    private sealed class RemoteSupportV3InputRejectedException(string reason) : IOException
    {
        public string Reason { get; } = reason;
    }

    private async Task MonitorAsync(RemoteSupportV3LocalView view, RemoteSupportV3Login login,
        RemoteSupportV3ControlAttempt attempt, CancellationTokenSource active)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(active.Token).ConfigureAwait(false))
            {
                using var check = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
                check.CancelAfter(TimeSpan.FromSeconds(1));
                if (!await IsAuthorizedAsync(view, login, check.Token).ConfigureAwait(false) ||
                    !await runtime.HasControlGrantAsync(view, attempt, login.Operator, check.Token).ConfigureAwait(false))
                    break;
            }
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            logger.LogWarning("Remote Support control authorization check ended ({FailureType}).", error.GetType().Name);
        }
        finally { await active.CancelAsync().ConfigureAwait(false); }
    }

    private static RemoteSupportV3AccessMode Mode(RemoteSupportV3LocalView view) =>
        view.Session.ManagedDesktopEnrollmentId.HasValue ? RemoteSupportV3AccessMode.ManagedDesktop : RemoteSupportV3AccessMode.Attended;

    private Task<bool> CanPasteAsync(RemoteSupportV3LocalView view, RemoteSupportV3Login login, CancellationToken ct) =>
        admission.ExtensionAsync(login, view.Edge, Mode(view), NetRatelPermissions.RemoteSupportPaste, ct);

    private async Task<bool> IsAuthorizedAsync(RemoteSupportV3LocalView view, RemoteSupportV3Login login, CancellationToken ct) =>
        view.HasCurrentManagedTarget() &&
        await admission.IsSessionAuthorizedAsync(login, view.Edge.Client, view.Session, control: true, ct).ConfigureAwait(false) &&
        RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(view.Edge.Client, ct).ConfigureAwait(false), view.Edge.Agent);

    private async Task ObserveReadAsync(Task read)
    {
        try { await read.ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException)
        {
            logger.LogDebug("Remote Support control socket read ended ({FailureType}).", error.GetType().Name);
        }
    }
}
