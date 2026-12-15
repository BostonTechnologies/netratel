using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal sealed partial class RemoteSupportV3Client
{
    private async Task RunRdpTunnelAsync(RemoteSupportV3RdpOffer offer, GatewayPresenceSession presence, string accessToken, CancellationToken ct)
    {
        if (!Guid.TryParseExact(offer.SessionId, "D", out var session) || session == Guid.Empty ||
            offer.AttachGrant.Length != RemoteSupportV3Protocol.GrantBytes ||
            WindowsSupportRdpHost.Probe() != RemoteSupportV3ManagedSignInHostStatus.Configured)
            return;

        try
        {
            // The gateway must accept the exact authenticated presence and one-use offer before opening the socket.
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(8));
            using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
            {
                MaxSendMessageSize = RemoteSupportV3RdpStream.MaximumMessageBytes,
                MaxReceiveMessageSize = RemoteSupportV3RdpStream.MaximumMessageBytes
            });
            var gateway = new AgentRemoteSupportV3RdpGateway.AgentRemoteSupportV3RdpGatewayClient(channel);
            using var call = gateway.Connect(RpcHeaders(presence, accessToken), cancellationToken: ct);
            await call.RequestStream.WriteAsync(new() { Attach = new() { Presence = ToHello(presence, ManagedDesktopEnabled), Offer = offer } },
                startup.Token).ConfigureAwait(false);
            if (!await call.ResponseStream.MoveNext(startup.Token).ConfigureAwait(false) || !call.ResponseStream.Current.Ready)
                return;

            using var desktop = ComputerUse.DesktopPriority.Installed.BeginManual();
            using var rdp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await rdp.ConnectAsync(IPAddress.Loopback, 3389, startup.Token).ConfigureAwait(false);
            await call.RequestStream.WriteAsync(new() { Ready = true }, startup.Token).ConfigureAwait(false);
            startup.CancelAfter(Timeout.InfiniteTimeSpan);
            log($"Remote Support Windows tunnel attached. session={session:D} epoch={presence.ConnectionEpoch}.");
            using var stream = rdp.GetStream();
            await RemoteSupportV3RdpStream.RelayAsync(stream, stream, call.ResponseStream, call.RequestStream, ct).ConfigureAwait(false);
            log($"Remote Support Windows tunnel ended. session={session:D}.");
        }
        catch (Exception failure) when (failure is RpcException or IOException or SocketException or OperationCanceledException)
        {
            if (!GatewayFailure.IsOwnerCancellation(failure, ct))
                log($"Remote Support Windows sign-in connection closed. session={session:D} failure={GatewayFailure.Describe(failure)}.");
        }
    }
}
