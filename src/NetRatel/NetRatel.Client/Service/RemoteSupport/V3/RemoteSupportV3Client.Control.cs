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
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;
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
        await pipe.WriteAsync(new[] { (byte)remaining }, consent.Token).ConfigureAwait(false);
        var reply = new byte[1];
        await pipe.ReadExactlyAsync(reply, consent.Token).ConfigureAwait(false);
        log($"Remote Support V3 input consent reply. session={offer.SessionId} controller={offer.ControllerId} routeEpoch={offer.RouteEpoch} decision={(LocalViewReply)reply[0]}.");
        var managed = offer.ManagedDesktopEnrollmentId.Length > 0;
        var allowed = (LocalViewReply)reply[0] == (managed ? LocalViewReply.ManagedAllowed : LocalViewReply.Allowed);
        using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            MaxSendMessageSize = 1024,
            MaxReceiveMessageSize = 1024
        });
        var input = new AgentRemoteSupportV3InputGateway.AgentRemoteSupportV3InputGatewayClient(channel);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(RemoteSupportV3ControlProtocol.LeaseLifetime);
        using var stream = input.Connect(RpcHeaders(presence, accessToken), cancellationToken: lifetime.Token);

        try
        {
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
                    AttachGrant = offer.AttachGrant
                }
            }, consent.Token).ConfigureAwait(false);
            if (!allowed)
            {
                _ = await stream.ResponseStream.MoveNext(consent.Token).ConfigureAwait(false);
                return;
            }
            await RelayInputAsync(stream, pipe, target, offer, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            if (allowed) await ReleaseHelperInputAsync(pipe).ConfigureAwait(false);
        }
    }

    private async Task RelayInputAsync(AsyncDuplexStreamingCall<RemoteSupportV3AgentInput, RemoteSupportV3GatewayInput> stream,
        Stream pipe, RemoteSupportV3WindowsTarget target, RemoteSupportV3InputOffer offer, CancellationToken ct)
    {
        var sequence = new RemoteSupportV3InputSequence();
        var verifiedAt = Stopwatch.GetTimestamp();
        var result = new byte[1];
        var phase = "gateway_read";
        var attempted = 0;
        var applied = 0;
        var acknowledged = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                phase = "gateway_read";
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
                exchange.CancelAfter(sequence.ReadTimeout);
                if (!await stream.ResponseStream.MoveNext(exchange.Token).ConfigureAwait(false)) return;
                exchange.CancelAfter(RemoteSupportV3ControlProtocol.InputTimeout);
                phase = "sequence_and_display_check";
                var packet = stream.ResponseStream.Current.Input.Memory;
                if (!RemoteSupportV3ControlProtocol.TryRead(packet.Span, out var input) ||
                    !sequence.TryAdvance(input) || (input.Kind != RemoteSupportV3InputKind.Pause && input.DisplayGeneration != 1))
                    throw new IOException("Invalid remote input sequence or display.");

                if (input.Kind == RemoteSupportV3InputKind.Activate || Stopwatch.GetElapsedTime(verifiedAt) >= TimeSpan.FromMilliseconds(500))
                {
                    phase = "logon_check";
                    using var targetToken = _targets.OpenMatchingToken(target, out _);
                    if (targetToken is null) return;
                    verifiedAt = Stopwatch.GetTimestamp();
                }

                phase = "helper_write";
                var realInput = input.Kind is >= RemoteSupportV3InputKind.Move and <= RemoteSupportV3InputKind.KeyUp;
                if (realInput) attempted++;
                await pipe.WriteAsync(packet, exchange.Token).ConfigureAwait(false);
                phase = "helper_ack";
                await pipe.ReadExactlyAsync(result, exchange.Token).ConfigureAwait(false);
                if (result[0] == WindowsSupportControlPipe.Refused)
                {
                    phase = "desktop_refused";
                    await stream.RequestStream.WriteAsync(new() { DesktopRefusedInput = true }, exchange.Token).ConfigureAwait(false);
                    _ = await stream.ResponseStream.MoveNext(exchange.Token).ConfigureAwait(false);
                    return;
                }
                if (result[0] != WindowsSupportControlPipe.Applied)
                    throw new IOException("The interactive desktop did not acknowledge remote input.");
                if (realInput) applied++;
                phase = "gateway_ack";
                await stream.RequestStream.WriteAsync(new() { AcknowledgedSequence = input.Sequence }, exchange.Token).ConfigureAwait(false);
                if (realInput) acknowledged++;
            }
        }
        finally
        {
            var severity = phase == "desktop_refused" || attempted != acknowledged ? "Warning: " : string.Empty;
            log($"{severity}Remote Support V3 native input totals. session={offer.SessionId} controller={offer.ControllerId} routeEpoch={offer.RouteEpoch} attempted={attempted} applied={applied} acknowledged={acknowledged} lastStage={phase} cancelled={ct.IsCancellationRequested}.");
        }
    }

    private async Task ReleaseHelperInputAsync(Stream pipe)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            await pipe.WriteAsync(new byte[RemoteSupportV3ControlProtocol.EventBytes], budget.Token).ConfigureAwait(false);
            var reply = new byte[1];
            await pipe.ReadExactlyAsync(reply, budget.Token).ConfigureAwait(false);
            if (reply[0] != WindowsSupportControlPipe.Released)
                log("Remote Support V3 helper did not confirm input release.");
        }
        catch (Exception error)
        {
            log($"Warning: Remote Support V3 input pipe ended before release acknowledgement. failure={GatewayFailure.Describe(error)}.");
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
