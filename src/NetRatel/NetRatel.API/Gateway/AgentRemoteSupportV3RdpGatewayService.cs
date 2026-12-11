using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Services.RemoteSupport;

namespace NetRatel.API.Gateway;

internal sealed class AgentRemoteSupportV3RdpGatewayService(RemoteSupportV3RdpTunnels tunnels, RemoteSupportV3Admission admission)
    : AgentRemoteSupportV3RdpGateway.AgentRemoteSupportV3RdpGatewayBase
{
    public override async Task Connect(IAsyncStreamReader<RemoteSupportV3RdpFrame> input,
        IServerStreamWriter<RemoteSupportV3RdpFrame> output, ServerCallContext context)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        startup.CancelAfter(TimeSpan.FromSeconds(5));
        if (!await input.MoveNext(startup.Token).ConfigureAwait(false) || input.Current.Attach is not { Offer: { } offer } attach)
            throw new RpcException(new(StatusCode.InvalidArgument, "Expected a Windows sign-in attachment."));

        var (client, agent) = await RemoteSupportV3GatewayAdmission.RequireAsync(attach.Presence, context, admission).ConfigureAwait(false);
        await using var authentication = await AgentGatewayAuthenticationLifetime.AttachAsync(context, client, agent.ConnectionId,
            (ulong)agent.ConnectionEpoch).ConfigureAwait(false);
        await tunnels.AttachAsync(client, agent, offer, input, output, authentication.Token).ConfigureAwait(false);
    }
}
