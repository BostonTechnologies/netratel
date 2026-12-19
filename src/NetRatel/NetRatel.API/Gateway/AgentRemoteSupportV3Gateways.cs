using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Gateway;

internal static class RemoteSupportV3GatewayAdmission
{
    public static async Task<(ClientKey Client, RemoteSupportV3Agent Agent)> RequireAsync(
        RemoteSupportV3Presence? hello, ServerCallContext context, RemoteSupportV3Admission admission)
    {
        var http = context.GetHttpContext();
        if (!AgentGatewayIdentityResolver.TryResolve(http.User, out var identity, out _) || identity is null)
            throw new RpcException(new(StatusCode.PermissionDenied, "Remote Support requires an authenticated Client."));

        if (hello is null || hello.Version != RemoteSupportV3Protocol.Version ||
            hello.ConnectionEpoch is 0 or > long.MaxValue ||
            !Guid.TryParseExact(hello.ConnectionId, "D", out var connection) || connection == Guid.Empty)
            throw new RpcException(new(StatusCode.InvalidArgument, "Invalid Remote Support presence envelope."));

        var client = new ClientKey(identity.TenantId, identity.AgentId);
        if (await admission.GatewayPolicyBlockerAsync(client, hello.ManagedDesktop || hello.BrowserRdp, context.CancellationToken).ConfigureAwait(false) is { } blocker)
        {
            admission.LogBlocker(client, blocker);
            throw new RpcException(new(StatusCode.PermissionDenied, blocker));
        }

        var agent = new RemoteSupportV3Agent(connection, (long)hello.ConnectionEpoch);
        if (!RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(client, context.CancellationToken).ConfigureAwait(false), agent))
            throw new RpcException(new(StatusCode.Aborted, "The Remote Support presence connection is stale."));
        return (client, agent);
    }
}

internal sealed class AgentRemoteSupportV3ControlGatewayService(RemoteSupportV3Runtime runtime,
    RemoteSupportV3Admission admission, TimeProvider clock, ILogger<AgentRemoteSupportV3ControlGatewayService> logger,
    RemoteSupportV3ReplicaPeers? peers = null, RemoteSupportV3EdgeDirectory? directory = null, IHostApplicationLifetime? host = null)
    : AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayBase
{
    public override async Task Connect(IAsyncStreamReader<RemoteSupportV3AgentControl> input,
        IServerStreamWriter<RemoteSupportV3GatewayControl> output, ServerCallContext context)
    {
        try
        {
            await ConnectCoreAsync(input, output, context).ConfigureAwait(false);
        }
        catch (Exception error) when (!context.CancellationToken.IsCancellationRequested &&
            GatewayDuplexSession.IsTemporaryFailure(error))
        {
            // Preserve the presence fence. A temporary admission failure must not permanently
            // retire the support extension while the independent heartbeat stays healthy.
            logger.LogWarning("Remote Support control interrupted by {FailureType}. Waiting for Client reconnect.",
                error.GetType().Name);
            throw new RpcException(new(StatusCode.Unavailable, "Remote Support control temporarily unavailable."));
        }
    }

    private async Task ConnectCoreAsync(IAsyncStreamReader<RemoteSupportV3AgentControl> input,
        IServerStreamWriter<RemoteSupportV3GatewayControl> output, ServerCallContext context)
    {
        using var initial = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        initial.CancelAfter(TimeSpan.FromSeconds(5));
        if (!await input.MoveNext(initial.Token).ConfigureAwait(false)) return;

        var (client, agent) = await RemoteSupportV3GatewayAdmission.RequireAsync(input.Current.Hello, context, admission)
            .ConfigureAwait(false);
        await using var authentication = await AgentGatewayAuthenticationLifetime.AttachAsync(
            context, client, agent.ConnectionId, (ulong)agent.ConnectionEpoch).ConfigureAwait(false);
        var location = peers is not null ? new RemoteSupportV3EdgeLocation(peers.Replica, peers.Instance, Guid.NewGuid(), agent) : null;
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(authentication.Token, host?.ApplicationStopping ?? default);
        if (location is not null) await RefreshLeaseAsync(client, location, lease, renew: false).ConfigureAwait(false);
        try { await ServeAsync(input, output, client, agent, location, lease).ConfigureAwait(false); }
        finally
        {
            if (location is not null) await ReleaseLeaseAsync(client, location).ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(IAsyncStreamReader<RemoteSupportV3AgentControl> input,
        IServerStreamWriter<RemoteSupportV3GatewayControl> output, ClientKey client, RemoteSupportV3Agent agent,
        RemoteSupportV3EdgeLocation? location, CancellationTokenSource lease)
    {
        using var edge = runtime.RegisterAgent(client, agent, lease.Token,
            input.Current.Hello.ForegroundInput, input.Current.Hello.AdaptiveCapture, input.Current.Hello.ManagedDesktop,
            input.Current.Hello.BrowserRdp, input.Current.Hello.RdpCertificateSha256, input.Current.Hello.PasteVersion == 1,
            input.Current.Hello.VoiceVersion == 1, input.Current.Hello.MicrophoneVersion == 1) ??
            throw new RpcException(new(StatusCode.ResourceExhausted, "Remote Support control admission is unavailable."));

        logger.LogDebug("Remote Support V3 registered control connection {ConnectionId}, epoch {ConnectionEpoch}.",
            agent.ConnectionId, agent.ConnectionEpoch);
        var writer = WriteCommandsAsync(edge, output);
        try
        {
            while (!edge.Token.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(edge.Token);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(18));
                var read = input.MoveNext(heartbeat.Token);
                if (await Task.WhenAny(read, writer).ConfigureAwait(false) == writer)
                {
                    await heartbeat.CancelAsync().ConfigureAwait(false);
                    try { await read.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (heartbeat.IsCancellationRequested)
                    {
                        logger.LogDebug("Remote Support V3 control receive stopped with its writer.");
                    }
                    await writer.ConfigureAwait(false);
                    break;
                }
                bool received;
                try
                {
                    received = await read.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (heartbeat.IsCancellationRequested && !edge.Token.IsCancellationRequested)
                {
                    throw HeartbeatExpired();
                }

                if (!received)
                {
                    if (heartbeat.IsCancellationRequested && !edge.Token.IsCancellationRequested)
                        throw HeartbeatExpired();
                    break;
                }
                var frame = input.Current;
                if (await admission.GatewayPolicyBlockerAsync(client, edge.ManagedDesktop || edge.BrowserRdp, edge.Token).ConfigureAwait(false) is { } blocker)
                    throw new RpcException(new(StatusCode.PermissionDenied, blocker));
                if (frame.Status is { } status)
                {
                    if (!RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(client, edge.Token).ConfigureAwait(false), agent))
                        break;
                    await runtime.ApplyAgentStatusAsync(edge, status, edge.Token).ConfigureAwait(false);
                }
                else
                {
                    if (frame.Inventory is not { } inventory || !edge.SetInventory(inventory, clock.GetTimestamp()))
                        throw new RpcException(new(StatusCode.InvalidArgument, "Invalid Remote Support inventory."));
                    if (location is not null) await RefreshLeaseAsync(client, location, lease, renew: true).ConfigureAwait(false);
                    if (!edge.TrySend(new() { Accepted = true })) break;
                }
            }
        }
        finally
        {
            runtime.UnregisterAgent(edge);
            logger.LogDebug("Remote Support V3 unregistered control connection {ConnectionId}, epoch {ConnectionEpoch}.",
                agent.ConnectionId, agent.ConnectionEpoch);
            try { await writer.ConfigureAwait(false); }
            catch (OperationCanceledException) when (edge.Token.IsCancellationRequested)
            {
                logger.LogDebug("Remote Support V3 control writer stopped with its authenticated connection.");
            }
        }
    }

    private async Task RefreshLeaseAsync(ClientKey client, RemoteSupportV3EdgeLocation location,
        CancellationTokenSource lease, bool renew)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
        attempt.CancelAfter(TimeSpan.FromSeconds(3));
        TimeSpan remaining;
        try { remaining = await directory!.AcquireAsync(client, location, renew, attempt.Token).ConfigureAwait(false); }
        catch (Exception failure) when (!lease.IsCancellationRequested &&
            failure is Npgsql.NpgsqlException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Remote Support replica lease refresh failed ({FailureType}).", failure.GetType().Name);
            throw new RpcException(new(StatusCode.Unavailable, "Remote Support replica authority is unavailable."));
        }
        if (remaining <= TimeSpan.Zero)
            throw new RpcException(new(StatusCode.Aborted, "Remote Support control is owned by another replica."));
        lease.CancelAfter(remaining);
    }

    private async Task ReleaseLeaseAsync(ClientKey client, RemoteSupportV3EdgeLocation location)
    {
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await directory!.ReleaseAsync(client, location, budget.Token).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is Npgsql.NpgsqlException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Remote Support replica lease could not be relinquished ({FailureType}).", failure.GetType().Name);
        }
    }

    private static RpcException HeartbeatExpired() =>
        new(new(StatusCode.DeadlineExceeded, "Remote Support V3 inventory heartbeat timed out."));

    private static async Task WriteCommandsAsync(RemoteSupportV3ControlEdge edge,
        IServerStreamWriter<RemoteSupportV3GatewayControl> output)
    {
        await foreach (var command in edge.Commands.ReadAllAsync(edge.Token).ConfigureAwait(false))
            await output.WriteAsync(command, edge.Token).ConfigureAwait(false);
    }
}

internal sealed class AgentRemoteSupportV3MediaGatewayService(RemoteSupportV3Runtime runtime, RemoteSupportV3Admission admission)
    : AgentRemoteSupportV3MediaGateway.AgentRemoteSupportV3MediaGatewayBase
{
    public override async Task Connect(IAsyncStreamReader<RemoteSupportV3AgentMedia> input,
        IServerStreamWriter<RemoteSupportV3RenderCredit> output, ServerCallContext context)
    {
        using var initial = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        initial.CancelAfter(TimeSpan.FromSeconds(5));
        if (!await input.MoveNext(initial.Token).ConfigureAwait(false)) return;
        var hello = input.Current.Hello;
        if (hello?.Route is not { } route || route.RouteEpoch <= 0 ||
            route.Grant.Length != RemoteSupportV3Protocol.GrantBytes ||
            !Guid.TryParseExact(route.SessionId, "D", out var id) || id == Guid.Empty)
            throw new RpcException(new(StatusCode.InvalidArgument, "Invalid Remote Support media envelope."));

        var (client, agent) = await RemoteSupportV3GatewayAdmission.RequireAsync(hello.Presence, context, admission)
            .ConfigureAwait(false);
        var view = runtime.FindView(new(client.TenantId, client.AgentId, id));
        if (view is null || view.Session.Agent != agent)
            throw new RpcException(new(StatusCode.PermissionDenied, "Remote Support media attachment refused."));

        await using var authentication = await AgentGatewayAuthenticationLifetime.AttachAsync(
            context, client, agent.ConnectionId, (ulong)agent.ConnectionEpoch).ConfigureAwait(false);
        var attachment = view.AttachMedia(agent, route);
        if (attachment is null)
        {
            var status = view.IsRetiredMediaRoute(route.RouteEpoch) ? StatusCode.Aborted : StatusCode.PermissionDenied;
            throw new RpcException(new(status, "Remote Support media attachment refused."));
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(authentication.Token, attachment.MediaToken);
        var stream = new RemoteSupportV3AgentMediaConnection(input, output, stop.Token, hello.DisplaySelection);
        if (!attachment.Media.TrySetResult(stream))
            throw new RpcException(new(StatusCode.PermissionDenied, "Remote Support media attachment refused."));

        try { await Task.Delay(Timeout.InfiniteTimeSpan, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
    }
}
