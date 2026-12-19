using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;
using NetRatel.Client.Service.Logging;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal sealed partial class RemoteSupportV3Client
{
    private async Task RunControlOffersAsync(ActiveView view, WindowsSupportProcess helper, string pipeName,
        SecurityIdentifier logonSid, RemoteSupportV3WindowsTarget target, GatewayPresenceSession presence, string accessToken,
        CancellationToken ct)
    {
        await foreach (var request in view.InputOffers.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, request.Token);
            try
            {
                await RunControlAsync(helper, pipeName, logonSid, target, request.Offer, presence, accessToken, stop.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (!GatewayFailure.IsOwnerCancellation(error, stop.Token))
                    log($"Remote Support V3 input failed. session={view.Id} controller={request.Offer.ControllerId} routeEpoch={request.Offer.RouteEpoch} connectionEpoch={presence.ConnectionEpoch} failure={GatewayFailure.Describe(error)}.");
            }
            finally { view.CompleteInput(request); }
        }
    }

    private async Task RunControlAsync(WindowsSupportProcess helper, string pipeName, SecurityIdentifier logonSid,
        RemoteSupportV3WindowsTarget target, RemoteSupportV3InputOffer offer, GatewayPresenceSession presence,
        string accessToken, CancellationToken ct)
    {
        using var consent = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var offered = Stopwatch.GetTimestamp();
        var timeout = TimeSpan.FromSeconds(offer.ConsentTimeoutSeconds);
        consent.CancelAfter(timeout);
        using var pipe = WindowsSupportProcess.CreatePipe(WindowsSupportControlPipe.Name(pipeName), logonSid);
        await pipe.WaitForConnectionAsync(consent.Token).ConfigureAwait(false);
        using (var token = _targets.OpenMatchingToken(target, out _))
        {
            if (token is null || !helper.IsExpectedPeer(pipe, target.SessionId))
                throw new IOException("The input pipe peer is not the helper for this logon.");
        }

        var remaining = (int)(timeout - Stopwatch.GetElapsedTime(offered)).TotalSeconds;
        if (remaining <= 0) return;
        await pipe.WriteAsync(new[] { (byte)(remaining | (offer.Paste ? 0x80 : 0)) }, consent.Token).ConfigureAwait(false);
        var reply = new byte[1];
        await pipe.ReadExactlyAsync(reply, consent.Token).ConfigureAwait(false);
        var decision = (LocalViewReply)reply[0];
        LogManager.WriteLog(decision == LocalViewReply.LocalPriorityUnavailable ? LogLevel.Warning : LogLevel.Information,
            $"Remote Support V3 input consent reply. session={offer.SessionId} controller={offer.ControllerId} routeEpoch={offer.RouteEpoch} decision={decision}.",
            "NetRatel.Client.RemoteSupport");
        var managed = offer.ManagedDesktopEnrollmentId.Length > 0;
        var allowed = (LocalViewReply)reply[0] == (managed ? LocalViewReply.ManagedAllowed : LocalViewReply.Allowed);
        using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            MaxSendMessageSize = 1024,
            MaxReceiveMessageSize = RemoteSupportPaste.MaximumPacketBytes + 32
        });
        var input = new AgentRemoteSupportV3InputGateway.AgentRemoteSupportV3InputGatewayClient(channel);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(RemoteSupportV3ControlProtocol.LeaseLifetime);
        using var stream = input.Connect(RpcHeaders(presence, accessToken), cancellationToken: lifetime.Token);

        await stream.RequestStream.WriteAsync(new()
        {
            Hello = new()
            {
                Presence = ToHello(presence, ManagedDesktopEnabled),
                SessionId = offer.SessionId,
                ControllerId = offer.ControllerId,
                RouteEpoch = offer.RouteEpoch,
                LocallyApproved = allowed && !managed,
                ManagedDesktopEnrollmentId = allowed && managed ? offer.ManagedDesktopEnrollmentId : string.Empty,
                AttachGrant = offer.AttachGrant,
                Refusal = decision switch
                {
                    LocalViewReply.LocalPriorityUnavailable => RemoteSupportV3InputOutcome.LocalPriorityUnavailable,
                    LocalViewReply.DesktopUnavailable => RemoteSupportV3InputOutcome.DesktopUnavailable,
                    _ => RemoteSupportV3InputOutcome.Unspecified
                }
            }
        }, consent.Token).ConfigureAwait(false);
        if (!allowed)
        {
            _ = await stream.ResponseStream.MoveNext(consent.Token).ConfigureAwait(false);
            return;
        }
        await RelayInputAsync(stream, pipe, target, offer, lifetime.Token).ConfigureAwait(false);
    }

    private async Task RelayInputAsync(AsyncDuplexStreamingCall<RemoteSupportV3AgentInput, RemoteSupportV3GatewayInput> stream,
        Stream pipe, RemoteSupportV3WindowsTarget target, RemoteSupportV3InputOffer offer, CancellationToken ct)
    {
        var sequence = new RemoteSupportV3InputSequence();
        var verifiedAt = Stopwatch.GetTimestamp();
        using var helperRead = new CancellationTokenSource();
        Task<byte>? reply = null;
        var phase = "gateway_read";
        var attempted = 0;
        var emitted = 0;
        var injected = 0;
        var noOp = 0;
        var refused = 0;
        var discarded = 0;
        var acknowledged = 0;
        var timedOut = false;
        var terminal = RemoteSupportV3InputOutcome.Unspecified;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                phase = "gateway_read";
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
                exchange.CancelAfter(sequence.ReadTimeout);
                reply ??= ReadHelperReplyAsync(pipe, helperRead.Token);
                var request = stream.ResponseStream.MoveNext(exchange.Token);
                if (await Task.WhenAny(reply, request).ConfigureAwait(false) == reply)
                {
                    terminal = (RemoteSupportV3InputOutcome)await reply.ConfigureAwait(false);
                    if (!IsTerminalInputOutcome(terminal)) throw new IOException("Unexpected Windows input notification.");
                    exchange.CancelAfter(RemoteSupportV3ControlProtocol.InputTimeout);
                    await ReportInputAsync(stream, offer, 0, terminal, exchange.Token).ConfigureAwait(false);
                    if (offer.InputResults) _ = await request.ConfigureAwait(false);
                    return;
                }
                if (!await request.ConfigureAwait(false)) return;
                exchange.CancelAfter(RemoteSupportV3ControlProtocol.InputTimeout);
                phase = "sequence_and_display_check";
                var packet = stream.ResponseStream.Current.Input.Memory;
                if (!RemoteSupportPaste.Read(packet.Span, DateTimeOffset.UtcNow, out var input) ||
                    input.Kind == RemoteSupportV3InputKind.Paste && (!offer.Paste || !offer.InputResults) ||
                    !sequence.TryAdvance(input))
                {
                    discarded++;
                    throw new IOException("Invalid remote input sequence or display.");
                }

                var realInput = input.Kind is >= RemoteSupportV3InputKind.Move and <= RemoteSupportV3InputKind.KeyUp;
                if (realInput) attempted++;
                if (input.Kind is RemoteSupportV3InputKind.Activate or RemoteSupportV3InputKind.Paste || Stopwatch.GetElapsedTime(verifiedAt) >= TimeSpan.FromMilliseconds(500))
                {
                    phase = "logon_check";
                    using var targetToken = _targets.OpenMatchingToken(target, out _);
                    if (targetToken is null)
                    {
                        if (realInput) discarded++;
                        await ReportInputAsync(stream, offer, input.Sequence, RemoteSupportV3InputOutcome.TargetChanged, exchange.Token)
                            .ConfigureAwait(false);
                        _ = await stream.ResponseStream.MoveNext(exchange.Token).ConfigureAwait(false);
                        return;
                    }
                    verifiedAt = Stopwatch.GetTimestamp();
                }

                phase = "helper_write";
                await pipe.WriteAsync(packet, exchange.Token).ConfigureAwait(false);
                if (realInput) emitted++;
                phase = "helper_ack";
                var outcome = (RemoteSupportV3InputOutcome)await reply.WaitAsync(exchange.Token).ConfigureAwait(false);
                reply = null;
                if (IsTerminalInputOutcome(outcome))
                {
                    terminal = outcome;
                    if (realInput) refused++;
                    phase = "helper_refused";
                    await ReportInputAsync(stream, offer, input.Sequence, outcome, exchange.Token).ConfigureAwait(false);
                    _ = await stream.ResponseStream.MoveNext(exchange.Token).ConfigureAwait(false);
                    return;
                }
                if (input.Kind == RemoteSupportV3InputKind.Paste ?
                    outcome is < RemoteSupportV3InputOutcome.ClipboardRefused or > RemoteSupportV3InputOutcome.ChordUncertain :
                    realInput ? outcome is not (RemoteSupportV3InputOutcome.Injected or RemoteSupportV3InputOutcome.NoOp)
                    : outcome != RemoteSupportV3InputOutcome.Lifecycle)
                    throw new IOException("The interactive desktop did not acknowledge remote input.");
                if (outcome == RemoteSupportV3InputOutcome.Injected) injected++;
                if (outcome == RemoteSupportV3InputOutcome.NoOp) noOp++;
                phase = "gateway_ack";
                await ReportInputAsync(stream, offer, input.Sequence, outcome, exchange.Token).ConfigureAwait(false);
                if (realInput) acknowledged++;
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled or StatusCode.DeadlineExceeded })
        {
            timedOut = true;
            throw;
        }
        finally
        {
            var release = terminal == RemoteSupportV3InputOutcome.Unspecified
                ? await ReleaseHelperInputAsync(pipe, reply, helperRead).ConfigureAwait(false) ? "Confirmed" : "Unconfirmed"
                : "HelperEnded";
            var level = timedOut || discarded != 0 || release == "Unconfirmed" ||
                terminal is RemoteSupportV3InputOutcome.NativeRefused or RemoteSupportV3InputOutcome.HigherIntegrity or
                    RemoteSupportV3InputOutcome.HeldReleaseFailed
                ? LogLevel.Warning : LogLevel.Information;
            LogManager.WriteLog(level,
                $"Remote Support V3 input summary. session={offer.SessionId} controller={offer.ControllerId} routeEpoch={offer.RouteEpoch} attempted={attempted} emitted={emitted} injected={injected} noOp={noOp} refused={refused} acknowledged={acknowledged} discarded={discarded} timedOut={timedOut} lastStage={phase} outcome={terminal} release={release}.",
                "NetRatel.Client.RemoteSupport");
        }
    }

    private static bool IsTerminalInputOutcome(RemoteSupportV3InputOutcome outcome) =>
        outcome is >= RemoteSupportV3InputOutcome.NativeRefused and <= RemoteSupportV3InputOutcome.Expired;

    private static Task ReportInputAsync(AsyncDuplexStreamingCall<RemoteSupportV3AgentInput, RemoteSupportV3GatewayInput> stream,
        RemoteSupportV3InputOffer offer, long sequence, RemoteSupportV3InputOutcome outcome, CancellationToken ct)
    {
        if (offer.InputResults)
            return stream.RequestStream.WriteAsync(new() { Result = new() { Sequence = sequence, Outcome = outcome } }, ct);
        if (sequence == 0) return Task.CompletedTask;
        return stream.RequestStream.WriteAsync(IsTerminalInputOutcome(outcome)
            ? new() { DesktopRefusedInput = true } : new() { AcknowledgedSequence = sequence }, ct);
    }

    private static async Task<byte> ReadHelperReplyAsync(Stream pipe, CancellationToken ct)
    {
        var reply = new byte[1];
        await pipe.ReadExactlyAsync(reply, ct).ConfigureAwait(false);
        return reply[0];
    }

    private async Task<bool> ReleaseHelperInputAsync(Stream pipe, Task<byte>? pending, CancellationTokenSource helperRead)
    {
        helperRead.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            await pipe.WriteAsync(new byte[RemoteSupportV3ControlProtocol.EventBytes], helperRead.Token).ConfigureAwait(false);
            var reply = await (pending ?? ReadHelperReplyAsync(pipe, helperRead.Token)).ConfigureAwait(false);
            if (reply is (byte)RemoteSupportV3InputOutcome.Injected or (byte)RemoteSupportV3InputOutcome.NoOp or (byte)RemoteSupportV3InputOutcome.Lifecycle)
                reply = await ReadHelperReplyAsync(pipe, helperRead.Token).ConfigureAwait(false);
            return reply == WindowsSupportControlPipe.Released;
        }
        catch (Exception error)
        {
            log($"Warning: Remote Support V3 input pipe ended before release acknowledgement. failure={GatewayFailure.Describe(error)}.");
            return false;
        }
        finally
        {
            await helperRead.CancelAsync().ConfigureAwait(false);
            if (pending is not null)
            {
                try { _ = await pending.ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or OperationCanceledException)
                {
                    log($"Remote Support V3 helper read ended ({error.GetType().Name}).");
                }
            }
        }
    }

    private async Task ObserveInputCancellationAsync(Task cancellation, string session)
    {
        var observed = ObserveAsync();
        await Task.WhenAny(observed, Task.Delay(TimeSpan.FromMilliseconds(500))).ConfigureAwait(false);

        async Task ObserveAsync()
        {
            try { await cancellation.ConfigureAwait(false); }
            catch (Exception error)
            {
                log($"Remote Support V3 input cancellation failed. session={session} failure={GatewayFailure.Describe(error)}.");
            }
        }
    }

    private sealed partial class ActiveView
    {
        private readonly object _inputGate = new();
        private long _mediaEpoch;
        private ActiveInput? _input;

        public Channel<ActiveInput> InputOffers { get; } = Channel.CreateBounded<ActiveInput>(
            new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });

        public void BeginMediaRoute(long epoch)
        {
            lock (_inputGate) _mediaEpoch = epoch;
        }

        public Task EndMediaRouteAsync()
        {
            lock (_inputGate)
            {
                _mediaEpoch = 0;
                _ = _voice?.Stop.CancelAsync();
                return _input?.CancelAsync() ?? Task.CompletedTask;
            }
        }

        public void QueueInput(RemoteSupportV3InputOffer offer)
        {
            if (offer.RouteEpoch <= 0 || offer.ConsentTimeoutSeconds is 0 or > 30 ||
                offer.ManagedDesktopEnrollmentId != ManagedDesktopEnrollmentId ||
                offer.AttachGrant.Length != RemoteSupportV3Protocol.GrantBytes ||
                !Guid.TryParseExact(offer.ControllerId, "D", out var id) || id == Guid.Empty)
                return;
            lock (_inputGate)
            {
                if (Token.IsCancellationRequested || _mediaEpoch != offer.RouteEpoch || _input is not null)
                    return;

                var pending = new ActiveInput(offer, Token);
                if (InputOffers.Writer.TryWrite(pending)) _input = pending;
                else pending.Dispose();
            }
        }

        public Task StopInputAsync(string id)
        {
            lock (_inputGate)
            {
                return _input?.Offer.ControllerId == id ? _input.CancelAsync() : Task.CompletedTask;
            }
        }

        public void CompleteInput(ActiveInput request)
        {
            lock (_inputGate)
            {
                if (ReferenceEquals(_input, request)) _input = null;
                request.Dispose();
            }
        }

        public void CompleteInputOffers()
        {
            InputOffers.Writer.TryComplete();
            while (InputOffers.Reader.TryRead(out var request)) CompleteInput(request);
        }
    }

    private sealed class ActiveInput(RemoteSupportV3InputOffer offer, CancellationToken owner) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(owner);

        public RemoteSupportV3InputOffer Offer { get; } = offer;
        public CancellationToken Token => _stop.Token;
        public Task CancelAsync() => _stop.CancelAsync();
        public void Dispose() => _stop.Dispose();
    }
}
