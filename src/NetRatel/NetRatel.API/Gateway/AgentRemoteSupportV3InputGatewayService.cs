using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Gateway;

internal sealed class AgentRemoteSupportV3InputGatewayService(RemoteSupportV3Runtime runtime,
    RemoteSupportV3Admission admission) : AgentRemoteSupportV3InputGateway.AgentRemoteSupportV3InputGatewayBase
{
    public override async Task Connect(IAsyncStreamReader<RemoteSupportV3AgentInput> input,
        IServerStreamWriter<RemoteSupportV3GatewayInput> output, ServerCallContext context)
    {
        using var initial = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        initial.CancelAfter(TimeSpan.FromSeconds(5));
        if (!await input.MoveNext(initial.Token).ConfigureAwait(false)) return;
        if (input.Current.Hello is not { RouteEpoch: > 0 } hello ||
            hello.AttachGrant.Length != RemoteSupportV3Protocol.GrantBytes ||
            !Guid.TryParseExact(hello.SessionId, "D", out var sessionId) || sessionId == Guid.Empty ||
            !Guid.TryParseExact(hello.ControllerId, "D", out var controllerId) || controllerId == Guid.Empty)
            throw new RpcException(new(StatusCode.InvalidArgument, "Invalid Remote Support input envelope."));

        var (client, agent) = await RemoteSupportV3GatewayAdmission.RequireAsync(hello.Presence, context, admission)
            .ConfigureAwait(false);
        if (runtime.FindView(new(client.TenantId, client.AgentId, sessionId)) is not { } view ||
            !await admission.AllowsAgentControlAsync(client, view.Session, context.CancellationToken).ConfigureAwait(false) ||
            view.ClaimControl(agent, controllerId, hello.RouteEpoch, hello.AttachGrant) is not { } attempt)
            throw new RpcException(new(StatusCode.PermissionDenied, "Remote Support input attachment refused."));

        await using var authentication = await AgentGatewayAuthenticationLifetime.AttachAsync(
            context, client, agent.ConnectionId, (ulong)agent.ConnectionEpoch).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(authentication.Token, attempt.Token);
        var allowed = view.Session.ManagedDesktopEnrollmentId is { } enrolled
            ? !hello.LocallyApproved && hello.ManagedDesktopEnrollmentId == enrolled.ToString("D")
            : hello.LocallyApproved && hello.ManagedDesktopEnrollmentId.Length == 0;
        var lifetime = await runtime.DecideControlAsync(view, attempt, agent, allowed, stop.Token).ConfigureAwait(false);
        if (lifetime is not { } remaining)
        {
            attempt.Refusal = hello.Refusal;
            attempt.Connection.TrySetResult(null);
            return;
        }

        stop.CancelAfter(remaining);
        var connection = new RemoteSupportV3AgentInputConnection(output, stop.Token, remaining);
        if (!attempt.Connection.TrySetResult(connection)) return;
        try { await connection.ReadRepliesAsync(input).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
    }
}
