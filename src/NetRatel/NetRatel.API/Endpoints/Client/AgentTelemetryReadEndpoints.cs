using NetRatel.API.Gateway;
using NetRatel.API.Realtime;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Services.AgentDirectory;
using NetRatel.Application.Telemetry;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Application.Presence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Threading.Channels;

namespace NetRatel.API.Endpoints.Client;

/// <summary>
/// Gateway-native telemetry read surface keyed by the enrolled agent directory ID.
/// It does not reinterpret the established v1 client-identity routes.
/// </summary>
public static class AgentTelemetryReadEndpoints
{
    private static readonly JsonSerializerOptions SseSerializerOptions = new(JsonSerializerDefaults.Web);
    public static IEndpointRouteBuilder MapAgentTelemetryReadEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/agent-telemetry", ListAsync)
            .WithName("AgentTelemetry_List")
            .WithTags("Agent Telemetry")
            .RequireAuthorization("InstanceAdministrator")
            .Produces<IReadOnlyList<AgentTelemetrySnapshotResponse>>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound);

        app.MapPost("/api/v2/agent-telemetry/fleet", FleetAsync)
            .WithName("AgentTelemetry_Fleet")
            .WithTags("Agent Telemetry")
            .RequireAuthorization("InteractiveAccount")
            .Produces<IReadOnlyList<AgentTelemetrySnapshotResponse>>()
            .Produces(StatusCodes.Status400BadRequest);

        app.MapGet("/api/v2/agents/{tenantId:int}/{agentId:guid}/telemetry", GetAsync)
            .WithName("AgentTelemetry_Get")
            .WithTags("Agent Telemetry")
            .RequireAuthorization(MonitoringAuthorization.TelemetryResourceReadPolicy)
            .Produces<AgentTelemetrySnapshotResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound);

        app.MapGet("/api/v2/agents/{tenantId:int}/{agentId:guid}/telemetry/stream", StreamAsync)
            .WithName("AgentTelemetry_Stream")
            .WithTags("Agent Telemetry")
            .RequireAuthorization(MonitoringAuthorization.TelemetryResourceReadPolicy)
            .Produces(StatusCodes.Status200OK);

        return app;
    }

    private static async Task<IResult> ListAsync(
        [FromServices] IClientTelemetryRouter telemetry,
        CancellationToken cancellationToken)
    {
        var readModel = await telemetry.GetReadModelAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(readModel.Snapshots.Select(Map).ToArray());
    }

    private static async Task<IResult> FleetAsync([FromBody] FleetTelemetryClient[] clients, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, IClientTelemetryRouter telemetry, CancellationToken ct)
    {
        if (clients.Length > FleetTelemetryClient.MaximumBatchSize ||
            clients.Any(client => client is null || client.TenantId <= 0 || client.AgentId == Guid.Empty))
            return Results.BadRequest(new { code = "invalid_fleet_telemetry_batch" });

        http.Response.Headers.CacheControl = "no-store";
        var permitted = new HashSet<ClientKey>();
        foreach (var tenant in clients.GroupBy(client => client.TenantId))
        {
            var tenantId = tenant.Key;
            var ids = tenant.Select(client => client.AgentId).ToArray();
            var visible = await access.GetAuthorizedResourceIdsAsync(http.User, NetRatelPermissions.ClientRead, tenantId,
                AccessResourceKind.Client, ct).ConfigureAwait(false);
            if (visible is not null) ids = ids.Intersect(visible).ToArray();
            if (ids.Length == 0) continue;
            var readable = await access.GetAuthorizedResourceIdsAsync(http.User, NetRatelPermissions.TelemetryRead, tenantId,
                AccessResourceKind.Client, ct).ConfigureAwait(false);
            if (readable is not null) ids = ids.Intersect(readable).ToArray();
            if (ids.Length == 0) continue;
            var current = await AgentDirectorySearch.Current(db.Agents.AsNoTracking())
                .Where(agent => agent.TenantId == tenantId && ids.Contains(agent.Id))
                .Select(agent => agent.Id).ToArrayAsync(ct).ConfigureAwait(false);
            permitted.UnionWith(current.Select(id => new ClientKey(tenantId, id)));
        }

        if (permitted.Count == 0) return Results.Ok(Array.Empty<AgentTelemetrySnapshotResponse>());
        var readModel = await telemetry.GetReadModelAsync(ct).ConfigureAwait(false);
        return Results.Ok(readModel.Snapshots.Where(snapshot => permitted.Contains(snapshot.Client)).Select(Map).ToArray());
    }

    private static async Task<IResult> GetAsync(
        int tenantId,
        Guid agentId,
        HttpContext http,
        IEffectiveAccessService access,
        [FromServices] IClientTelemetryRouter telemetry,
        CancellationToken cancellationToken)
    {
        if (!await CanReadAsync(http, access, tenantId, agentId, cancellationToken).ConfigureAwait(false))
        {
            return Results.Forbid();
        }

        var state = await telemetry.GetSnapshotAsync(new(tenantId, agentId), cancellationToken).ConfigureAwait(false);
        http.Response.Headers.CacheControl = "no-store";
        return state.Latest is null ? Results.NotFound() : Results.Ok(Map(state.Latest));
    }

    private static async Task<bool> CanReadAsync(HttpContext http, IEffectiveAccessService access, int tenantId, Guid agentId, CancellationToken ct)
    {
        if (await access.AuthorizeAsync(http.User, NetRatelPermissions.TelemetryRead, tenantId, ct).ConfigureAwait(false)) return true;
        if (!await access.AuthorizeResourceAsync(http.User, NetRatelPermissions.TelemetryRead, tenantId,
            new(AccessResourceKind.Client, agentId), ct).ConfigureAwait(false)) return false;
        var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
        return await AgentDirectorySearch.Current(db.Agents.AsNoTracking()).AnyAsync(agent =>
            agent.TenantId == tenantId && agent.Id == agentId, ct).ConfigureAwait(false);
    }

    private static AgentTelemetrySnapshotResponse Map(TelemetrySnapshot snapshot) => new(
        snapshot.Client.TenantId,
        snapshot.Client.AgentId,
        snapshot.ObservedAtUtc,
        snapshot.ReceivedAtUtc,
        snapshot.Cpu,
        snapshot.Memory,
        snapshot.Disks,
        snapshot.Networks,
        snapshot.TransportHealth,
        snapshot.Source,
        snapshot.IsAuthoritative);

    private static async Task StreamAsync(
        int tenantId,
        Guid agentId,
        [FromQuery] int? samplePeriodMs,
        HttpContext http,
        [FromServices] IEffectiveAccessService access,
        [FromServices] IClientTelemetryRouter telemetry,
        [FromServices] IGatewayTelemetryLiveRegistry live,
        [FromServices] ITelemetryInteractiveDemandRegistry demand,
        [FromServices] IAgentTelemetryGatewaySessionRegistry sessions,
        [FromServices] TimeProvider timeProvider)
    {
        if (!await CanReadAsync(http, access, tenantId, agentId, http.RequestAborted).ConfigureAwait(false))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var client = new NetRatel.Application.Presence.ClientKey(tenantId, agentId);
        var period = Math.Clamp(samplePeriodMs ?? 1000, 1000, 60_000);
        TelemetryInteractiveLease? lease = null;
        GatewayTelemetryLiveSubscription? subscription = null;
        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        Task<GatewayTelemetryLiveUpdate>? pendingRead = null;
        Task<bool>? pendingTick = null;
        try
        {
            lease = demand.Acquire(client, period);
            subscription = live.Subscribe(client);
            PrepareSse(http.Response);
            var sentEpoch = -1L;
            ulong sentSequence = 0;
            var state = await telemetry.GetSnapshotAsync(client, streamCancellation.Token).ConfigureAwait(false);
            var initialMode = live.GetMode(client) ?? CreateMode(demand.GetPolicy(client), sessions.GetStatus(client));
            if (state.Latest is not null)
            {
                await WriteAsync(http.Response, CreateEnvelope(state.Latest, initialMode, period), streamCancellation.Token).ConfigureAwait(false);
                sentEpoch = state.Latest.ConnectionEpoch;
                sentSequence = state.Latest.Sequence;
            }
            else
            {
                await WriteAsync(http.Response, CreateEnvelope(null, initialMode, period), streamCancellation.Token).ConfigureAwait(false);
            }

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), timeProvider);
            while (!streamCancellation.IsCancellationRequested)
            {
                pendingRead ??= subscription.Reader.ReadAsync(streamCancellation.Token).AsTask();
                pendingTick ??= timer.WaitForNextTickAsync(streamCancellation.Token).AsTask();
                var completed = await Task.WhenAny(pendingRead, pendingTick).ConfigureAwait(false);
                if (completed == pendingTick || pendingTick.IsCompleted)
                {
                    if (!await pendingTick.ConfigureAwait(false)) break;
                    if (!await CanReadAsync(http, access, tenantId, agentId, streamCancellation.Token).ConfigureAwait(false)) break;
                    pendingTick = null;
                    demand.Renew(lease);
                    await http.Response.WriteAsync(": keep-alive\n\n", streamCancellation.Token).ConfigureAwait(false);
                    await http.Response.Body.FlushAsync(streamCancellation.Token).ConfigureAwait(false);
                    continue;
                }

                var update = await pendingRead.ConfigureAwait(false);
                pendingRead = null;
                if (update.Mode is { } mode)
                {
                    await WriteAsync(http.Response, CreateEnvelope(null, mode, period), streamCancellation.Token).ConfigureAwait(false);
                    continue;
                }
                if (update.Snapshot is not { } snapshot || snapshot.Snapshot.ConnectionEpoch < sentEpoch ||
                    snapshot.Snapshot.ConnectionEpoch == sentEpoch && snapshot.Snapshot.Sequence <= sentSequence)
                {
                    continue;
                }
                var currentMode = live.GetMode(client) ?? CreateMode(demand.GetPolicy(client), sessions.GetStatus(client));
                await WriteAsync(http.Response, CreateEnvelope(snapshot.Snapshot, currentMode, period), streamCancellation.Token).ConfigureAwait(false);
                sentEpoch = snapshot.Snapshot.ConnectionEpoch;
                sentSequence = snapshot.Snapshot.Sequence;
                demand.Renew(lease);
            }
        }
        catch (OperationCanceledException) when (streamCancellation.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            streamCancellation.Cancel();
            await ObserveCancellationAsync(pendingRead).ConfigureAwait(false);
            await ObserveCancellationAsync(pendingTick).ConfigureAwait(false);
            if (subscription is not null) await subscription.DisposeAsync().ConfigureAwait(false);
            if (lease is not null) demand.Release(lease);
        }
    }

    private static void PrepareSse(HttpResponse response)
    {
        response.Headers.CacheControl = "no-cache, no-store";
        response.Headers["X-Accel-Buffering"] = "no";
        response.ContentType = "text/event-stream";
        response.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
    }

    private static Task WriteAsync(HttpResponse response, AgentTelemetryLiveResponse envelope, CancellationToken cancellationToken) =>
        WriteAndFlushAsync(response, $"event: telemetry\ndata: {JsonSerializer.Serialize(envelope, SseSerializerOptions)}\n\n", cancellationToken);

    private static async Task WriteAndFlushAsync(HttpResponse response, string text, CancellationToken cancellationToken)
    {
        await response.WriteAsync(text, cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ObserveCancellationAsync(Task? task)
    {
        if (task is null) return;
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            System.Diagnostics.Trace.WriteLine("Telemetry SSE pending operation was cancelled during response cleanup.");
        }
        catch (ChannelClosedException)
        {
            System.Diagnostics.Trace.WriteLine("Telemetry SSE subscription completed during response cleanup.");
        }
    }

    private static GatewayTelemetryLiveMode CreateMode(TelemetrySamplingPolicyState policy, AgentTelemetryGatewaySessionStatus session)
    {
        var effectiveInteractive = policy.Interactive && session.SupportsDynamicSampling;
        return new(
        session.Connected ? session.SupportsDynamicSampling ? "Live" : "Unsupported" : "Offline",
        session.SupportsDynamicSampling,
        policy.Interactive,
        effectiveInteractive,
        effectiveInteractive ? policy.FastIntervalMilliseconds : 5000,
        session.AgentVersion,
        policy.Revision,
        policy.ExpiresAtUtc,
        effectiveInteractive ? policy.Reason : session.Connected ? "client-upgrade-required" : "telemetry-session-unavailable");
    }

    private static AgentTelemetryLiveResponse CreateEnvelope(TelemetrySnapshot? snapshot, GatewayTelemetryLiveMode mode, int requestedPeriodMilliseconds) => new(
        mode.ConnectionState,
        mode.ConnectionState,
        snapshot?.ConnectionEpoch,
        snapshot?.Sequence,
        snapshot is null ? null : Map(snapshot),
        mode.EffectiveSamplePeriodMilliseconds,
        mode.InteractiveRequested,
        mode.InteractiveEffective,
        mode.SupportsDynamicSampling,
        requestedPeriodMilliseconds,
        mode.AgentVersion,
        mode.PolicyRevision,
        mode.PolicyExpiresAtUtc,
        mode.StateReason);
}

public sealed record AgentTelemetrySnapshotResponse(
    int TenantId,
    Guid AgentId,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset ReceivedAtUtc,
    TelemetryCpu? Cpu,
    TelemetryMemory? Memory,
    IReadOnlyList<TelemetryDisk> Disks,
    IReadOnlyList<TelemetryNetwork> Networks,
    TelemetryTransportHealth? TransportHealth,
    string Source,
    bool IsAuthoritative);

public sealed record AgentTelemetryLiveResponse(
    string State,
    string ConnectionState,
    long? ConnectionEpoch,
    ulong? Sequence,
    AgentTelemetrySnapshotResponse? Snapshot,
    int EffectiveSamplePeriodMilliseconds,
    bool InteractiveRequested,
    bool InteractiveEffective,
    bool SupportsDynamicSampling,
    int RequestedSamplePeriodMilliseconds,
    string? AgentVersion,
    long PolicyRevision,
    DateTimeOffset PolicyExpiresAtUtc,
    string StateReason);
