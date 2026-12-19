using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Net.Client;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal sealed partial class RemoteSupportV3Client
{
    private sealed record ActiveCall(RemoteSupportV3VoiceOffer Offer, CancellationTokenSource Stop);

    private sealed partial class ActiveView
    {
        private ActiveCall? _voice;
        public Channel<ActiveCall> Calls { get; } = Channel.CreateBounded<ActiveCall>(1);

        public void QueueVoice(RemoteSupportV3VoiceOffer offer)
        {
            if (ManagedDesktopEnrollmentId.Length != 0 || offer.RouteEpoch <= 0 ||
                !VoiceFormat.Negotiate(new((int)offer.Version, offer.SampleRate, offer.Channels, offer.SampleBits, offer.FrameMs)) ||
                offer.Grant.Length != RemoteSupportV3Protocol.GrantBytes ||
                !Guid.TryParseExact(offer.Generation, "D", out var id) || id == Guid.Empty ||
                offer.ExpiresUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() is <= 0 or > 31000) return;
            lock (_inputGate)
            {
                if (_voice is not null || _mediaEpoch != offer.RouteEpoch || Token.IsCancellationRequested) return;
                var call = new ActiveCall(offer, CancellationTokenSource.CreateLinkedTokenSource(Token));
                if (Calls.Writer.TryWrite(call)) _voice = call;
                else call.Stop.Dispose();
            }
        }

        public void StopVoice(string generation)
        {
            lock (_inputGate)
                if (_voice?.Offer.Generation == generation) _ = _voice.Stop.CancelAsync();
        }

        public void CompleteVoice(ActiveCall call)
        {
            lock (_inputGate)
            {
                if (_voice == call) _voice = null;
                call.Stop.Dispose();
            }
        }

        public void EndVoiceOffers()
        {
            Calls.Writer.TryComplete();
            while (Calls.Reader.TryRead(out var pending)) CompleteVoice(pending);
        }
    }

    private async Task RunVoiceOffersAsync(ActiveView view, WindowsSupportProcess helper, string pipeName,
        SecurityIdentifier logonSid, RemoteSupportV3WindowsTarget target, GatewayPresenceSession presence,
        string accessToken, CancellationToken ct)
    {
        await foreach (var call in view.Calls.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            using var scope = CancellationTokenSource.CreateLinkedTokenSource(ct, call.Stop.Token);
            try
            {
                await RunCallAsync(call.Offer, helper, pipeName, logonSid, target, presence, accessToken, scope).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                log($"Remote Support voice closed. session={view.Id} generation={call.Offer.Generation} type={error.GetType().Name}.");
            }
            finally { view.CompleteVoice(call); }
        }
    }

    private async Task RunCallAsync(RemoteSupportV3VoiceOffer offer, WindowsSupportProcess helper, string name,
        SecurityIdentifier sid, RemoteSupportV3WindowsTarget target, GatewayPresenceSession presence,
        string accessToken, CancellationTokenSource scope)
    {
        var ct = scope.Token;
        var deadline = DateTimeOffset.FromUnixTimeMilliseconds(offer.ExpiresUnixMs);
        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return;
        scope.CancelAfter(remaining);
        using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { MaxReceiveMessageSize = 1024, MaxSendMessageSize = 1024 });
        var client = new AgentRemoteSupportV3VoiceGateway.AgentRemoteSupportV3VoiceGatewayClient(channel);
        using var stream = client.Connect(RpcHeaders(presence, accessToken), cancellationToken: ct);
        await stream.RequestStream.WriteAsync(new()
        {
            Hello = new() { Presence = ToHello(presence, ManagedDesktopEnabled), Offer = offer }
        }, ct).ConfigureAwait(false);

        using var pipe = WindowsSupportProcess.CreatePipe(WindowsSupportVoice.Name(name), sid);
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
        using (var token = _targets.OpenMatchingToken(target, out _))
            if (token is null || !helper.IsExpectedPeer(pipe, target.SessionId)) return;
        var invitation = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(invitation, offer.ExpiresUnixMs);
        await pipe.WriteAsync(invitation, ct).ConfigureAwait(false);
        var decision = new byte[1];
        var grant = stream.ResponseStream.MoveNext(ct);
        var prompt = pipe.ReadExactlyAsync(decision, ct).AsTask();
        if (await Task.WhenAny(grant, prompt).ConfigureAwait(false) != prompt) return;
        await prompt.ConfigureAwait(false);
        if (decision[0] is not (2 or 3) || DateTimeOffset.UtcNow >= deadline) return;
        await SendAsync(decision).ConfigureAwait(false);
        if (decision[0] == 3)
        {
            _ = await grant.ConfigureAwait(false);
            return;
        }

        scope.CancelAfter(TimeSpan.FromSeconds(30));
        // A local Hang up while the browser permission prompt is open closes
        // the helper pipe. Do not wait for a browser decision to cancel it.
        var devicesReady = pipe.ReadExactlyAsync(decision, ct).AsTask();
        if (await Task.WhenAny(grant, devicesReady).ConfigureAwait(false) != grant) return;
        if (!await grant.ConfigureAwait(false) || stream.ResponseStream.Current.Data.Span is not [4]) return;
        using (var token = _targets.OpenMatchingToken(target, out _))
            if (token is null) return;
        await pipe.WriteAsync(new byte[] { 4 }, ct).ConfigureAwait(false);
        await devicesReady.ConfigureAwait(false);
        if (decision[0] != 5) return;
        await SendAsync(decision).ConfigureAwait(false);
        scope.CancelAfter(Timeout.InfiniteTimeSpan);

        var outgoing = FromHelperAsync();
        var incoming = ToHelperAsync();
        await Task.WhenAny(outgoing, incoming).ConfigureAwait(false);
        await scope.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(outgoing, incoming).ConfigureAwait(false);

        Task SendAsync(byte[] packet) => stream.RequestStream.WriteAsync(new() { Data = ByteString.CopyFrom(packet) }, ct);

        async Task FromHelperAsync()
        {
            var buffer = new byte[VoiceFrames.Size];
            while (true)
            {
                await pipe.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
                if (VoiceFrames.Fresh(buffer, DateTimeOffset.UtcNow)) await SendAsync(buffer).ConfigureAwait(false);
            }
        }

        async Task ToHelperAsync()
        {
            while (await stream.ResponseStream.MoveNext(ct).ConfigureAwait(false))
            {
                var packet = stream.ResponseStream.Current.Data.Memory;
                if (packet.Length != VoiceFrames.Size) return;
                if (VoiceFrames.Fresh(packet.Span, DateTimeOffset.UtcNow)) await pipe.WriteAsync(packet, ct).ConfigureAwait(false);
            }
        }
    }
}
