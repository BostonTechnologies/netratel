using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed class RemoteSupportV3ControlRelay(RemoteSupportV3Runtime runtime, RemoteSupportV3Admission admission,
    TimeProvider clock, ILogger<RemoteSupportV3ControlRelay> logger)
{
    public async Task RunAsync(WebSocket socket, RemoteSupportV3LocalView view, RemoteSupportV3Login login, CancellationToken ct)
    {
        RemoteSupportV3ControlAttempt? attempt = null;
        Task<int>? pending = null;
        var closeStatus = WebSocketCloseStatus.NormalClosure;
        var closeReason = "Remote control ended.";
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(ct, view.Token);
        try
        {
            attempt = await ReadTicketAsync(socket, view, login, closed.Token).ConfigureAwait(false);
            if (attempt is null || !await IsAuthorizedAsync(view, login, closed.Token).ConfigureAwait(false))
                return;

            using var consent = CancellationTokenSource.CreateLinkedTokenSource(closed.Token, attempt.Token);
            consent.CancelAfter(RemoteSupportV3ControlProtocol.ConsentTimeout + TimeSpan.FromSeconds(1));
            if (!await runtime.RequestControlAsync(view, attempt, login.Operator, consent.Token).ConfigureAwait(false))
                return;
            var packet = new byte[RemoteSupportV3ControlProtocol.EventBytes];
            pending = RemoteSupportV3MediaWire.ReadViewerMessageAsync(socket, packet, closed.Token);
            var completed = await Task.WhenAny(pending, attempt.Connection.Task).WaitAsync(consent.Token).ConfigureAwait(false);
            if (completed == pending) return;
            if (await attempt.Connection.Task.ConfigureAwait(false) is not { } agent)
            {
                await socket.SendAsync("NRD3"u8.ToArray().AsMemory(), WebSocketMessageType.Binary, true, consent.Token)
                    .ConfigureAwait(false);
                return;
            }

            using var active = CancellationTokenSource.CreateLinkedTokenSource(closed.Token, attempt.Token, agent.Token);
            active.CancelAfter(agent.Lifetime);
            var monitor = MonitorAsync(view, login, active);
            try
            {
                if (!await IsAuthorizedAsync(view, login, active.Token).ConfigureAwait(false)) return;
                var resumeAfter = attempt.Attachment.Flow.LastRenderedSequence;
                var approval = new byte[8];
                "NRC3"u8.CopyTo(approval);
                BinaryPrimitives.WriteUInt32LittleEndian(approval.AsSpan(4), (uint)agent.Lifetime.TotalMilliseconds);
                await socket.SendAsync(approval.AsMemory(), WebSocketMessageType.Binary, true, active.Token)
                    .ConfigureAwait(false);
                await SendInputAsync(socket, packet, pending, view, login, attempt, agent, resumeAfter, active.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                await active.CancelAsync().ConfigureAwait(false);
                await monitor.ConfigureAwait(false);
            }
        }
        catch (RemoteSupportV3InputRefusedException)
        {
            closeStatus = WebSocketCloseStatus.PolicyViolation;
            closeReason = "Windows refused remote input.";
        }
        catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException or
            Grpc.Core.RpcException or TimeoutException)
        {
            logger.LogDebug("Remote Support control stream ended ({FailureType}).", error.GetType().Name);
        }
        finally
        {
            if (attempt is not null)
            {
                await attempt.StopAsync().ConfigureAwait(false);
                await runtime.ReleaseControlAsync(view, attempt).ConfigureAwait(false);
                attempt.Dispose();
            }
            await closed.CancelAsync().ConfigureAwait(false);
            if (pending is not null) await ObserveReadAsync(pending).ConfigureAwait(false);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await socket.CloseOutputAsync(closeStatus, closeReason, timeout.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException) { socket.Abort(); }
            }
        }
    }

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

    private async Task SendInputAsync(WebSocket socket, byte[] packet, Task<int> received, RemoteSupportV3LocalView view,
        RemoteSupportV3Login login, RemoteSupportV3ControlAttempt attempt, RemoteSupportV3AgentInputConnection agent,
        long resumeAfter, CancellationToken ct)
    {
        using var rate = new TokenBucketRateLimiter(new()
        {
            AutoReplenishment = true, QueueLimit = 0, ReplenishmentPeriod = TimeSpan.FromMilliseconds(100),
            TokenLimit = 32, TokensPerPeriod = 16
        });
        var sequence = new RemoteSupportV3InputSequence();
        var flow = attempt.Attachment.Flow;
        var acknowledgement = new byte[sizeof(long)];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var size = await received.WaitAsync(sequence.ReadTimeout, clock, ct).ConfigureAwait(false);
                if (size == 0) return;
                using var permit = rate.AttemptAcquire();
                if (!permit.IsAcquired || size != packet.Length ||
                    !RemoteSupportV3ControlProtocol.TryRead(packet, out var input) || !sequence.TryAdvance(input))
                    throw new IOException("The viewer sent invalid or excessive remote input.");

                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
                exchange.CancelAfter(RemoteSupportV3ControlProtocol.InputTimeout);
                if (input.Kind == RemoteSupportV3InputKind.Activate &&
                    (input.RenderedSequence <= resumeAfter ||
                     !await IsAuthorizedAsync(view, login, exchange.Token).ConfigureAwait(false) ||
                     !await runtime.HasControlGrantAsync(view, attempt, login.Operator, exchange.Token).ConfigureAwait(false)))
                    throw new IOException("Foreground input authorization could not be confirmed.");

                // ACKs and input arrive on independent sockets. Give an ACK in flight
                // a bounded opportunity to reach the render gate before refusing input.
                if (input.Kind != RemoteSupportV3InputKind.Pause && !flow.AllowsInput(input))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), clock, exchange.Token).ConfigureAwait(false);
                    if (!flow.AllowsInput(input))
                        throw new IOException("The input frame was no longer current.");
                }

                var sentAt = clock.GetTimestamp();
                await agent.SendAsync(packet, input.Sequence, exchange.Token).ConfigureAwait(false);
                if (input.Kind == RemoteSupportV3InputKind.Pause)
                {
                    resumeAfter = flow.LastRenderedSequence;
                    RemoteSupportV3Diagnostics.InputPauses.Add(1);
                }
                else if (input.Kind == RemoteSupportV3InputKind.Activate)
                    RemoteSupportV3Diagnostics.InputActivations.Add(1);
                else if (input.Kind != RemoteSupportV3InputKind.Heartbeat)
                    RemoteSupportV3Diagnostics.InputRoundTrip.Record(clock.GetElapsedTime(sentAt).TotalMilliseconds);
                BinaryPrimitives.WriteInt64LittleEndian(acknowledgement, input.Sequence);
                await socket.SendAsync(acknowledgement.AsMemory(), WebSocketMessageType.Binary, true, exchange.Token).ConfigureAwait(false);
                received = RemoteSupportV3MediaWire.ReadViewerMessageAsync(socket, packet, ct);
            }
        }
        finally
        {
            // A read may still be pending when the local grant expires.
            if (!received.IsCompleted)
            {
                socket.Abort();
                await ObserveReadAsync(received).ConfigureAwait(false);
            }
            CryptographicOperations.ZeroMemory(packet);
        }
    }

    private async Task MonitorAsync(RemoteSupportV3LocalView view, RemoteSupportV3Login login, CancellationTokenSource active)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(active.Token).ConfigureAwait(false))
            {
                using var check = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
                check.CancelAfter(TimeSpan.FromSeconds(1));
                if (!await IsAuthorizedAsync(view, login, check.Token).ConfigureAwait(false))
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

    private async Task<bool> IsAuthorizedAsync(RemoteSupportV3LocalView view, RemoteSupportV3Login login, CancellationToken ct) =>
        await admission.IsControlAuthorizedAsync(login, view.Edge.Client, ct).ConfigureAwait(false) &&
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
