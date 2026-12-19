using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Services.RemoteSupport;

namespace NetRatel.API.Gateway;

internal sealed class AgentRemoteSupportV3VoiceGatewayService(RemoteSupportV3Runtime runtime, RemoteSupportV3Admission admission)
    : AgentRemoteSupportV3VoiceGateway.AgentRemoteSupportV3VoiceGatewayBase
{
    public override async Task Connect(IAsyncStreamReader<RemoteSupportV3VoicePacket> input,
        IServerStreamWriter<RemoteSupportV3VoicePacket> output, ServerCallContext context)
    {
        using var initial = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        initial.CancelAfter(TimeSpan.FromSeconds(5));
        if (!await input.MoveNext(initial.Token) ||
            input.Current.Hello is not { Presence.VoiceVersion: 1, Offer: { Version: 1 } offer } hello ||
            !Guid.TryParseExact(offer.SessionId, "D", out var session))
            throw new RpcException(new(StatusCode.InvalidArgument, "Invalid voice attachment."));
        var (client, agent) = await RemoteSupportV3GatewayAdmission.RequireAsync(hello.Presence, context, admission);
        await using var authentication = await AgentGatewayAuthenticationLifetime.AttachAsync(
            context, client, agent.ConnectionId, (ulong)agent.ConnectionEpoch);
        var peer = new VoicePeer(input, output, authentication.Token);
        var view = runtime.FindView(new(client.TenantId, client.AgentId, session));
        if (view?.AttachVoice(offer, agent, peer) is not { } call)
            throw new RpcException(new(StatusCode.PermissionDenied, "Expired voice attachment."));
        await call.Done.Task.WaitAsync(authentication.Token);
    }
}
