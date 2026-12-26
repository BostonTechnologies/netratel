using System.Data.Common;
using System.Security.Claims;
using Akka.Actor;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetRatel.API.Gateway;
using NetRatel.API.Services.Secrets;
using NetRatel.API.Services.AgentDirectory;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Endpoints.Client;

/// <summary>
/// Exposes persisted agent directory entries enriched with the process-local
/// Akka gateway presence projection. Live presence never owns the directory.
/// </summary>
public static class ClientPresenceReadEndpoints
{
    private const int DefaultLimit = 100;
    private const int MaximumLimit = 100;

    public static IEndpointRouteBuilder MapClientPresenceReadEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/client-presence")
            .WithTags("Client Presence")
            .RequireAuthorization("InteractiveAccount");

        group.MapGet("/", async (
            [FromQuery] int? tenantId,
            [FromQuery] string? search,
            [FromQuery] bool? online,
            [FromQuery] int? limit,
            [FromServices] IClientPresenceReadModel readModel,
            [FromServices] IClientPresenceRouter presence,
            [FromServices] TimeProvider timeProvider,
            [FromServices] IAgentTerminalSessionRegistry terminals,
            [FromServices] IAgentFileGatewaySessionRegistry files,
            [FromServices] OrchestratorDbContext db,
            [FromServices] IEffectiveAccessService access,
            [FromServices] ExecutionAccountService accounts,
            [FromServices] ILoggerFactory loggerFactory,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var boundedLimit = limit ?? DefaultLimit;
            if (boundedLimit is < 1 or > MaximumLimit)
            {
                return Results.BadRequest(new { code = "invalid_limit", message = $"limit must be between 1 and {MaximumLimit}." });
            }

            try
            {
                var resources = await access.GetAuthorizedTenantResourcesAsync(httpContext.User, NetRatelPermissions.ClientRead,
                    AccessResourceKind.Client, ct).ConfigureAwait(false);
                if (resources is { Length: 0 } || resources is not null && tenantId is int onlyTenant &&
                    resources.All(scope => scope.TenantId != onlyTenant)) return Results.Forbid();
                var projection = await readModel.GetSnapshotAsync(ct).ConfigureAwait(false);
                var snapshots = projection.Items.ToDictionary(snapshot => snapshot.Client);

                var agents = from agent in AgentDirectorySearch.Restrict(db.Agents.AsNoTracking(), resources)
                             join tenant in db.Tenants.AsNoTracking()
                                 on agent.TenantId equals tenant.Id
                             select new
                             {
                                 agent.TenantId,
                                 agent.Id,
                                 agent.Name,
                                 agent.FriendlyName,
                                 agent.Tags,
                                 agent.IsEnabled,
                                 agent.DeviceInfoJson,
                                 TenantName = tenant.Name
                             };
                if (tenantId.HasValue)
                {
                    agents = agents.Where(agent => agent.TenantId == tenantId.Value);
                }

                if (!string.IsNullOrWhiteSpace(search))
                {
                    var term = search.Trim();
                    var pattern = $"%{EscapeLikePattern(term)}%";
                    // DeviceInfoJson is parsed and unescaped after paging; raw SQL text matching can omit a real host/OS match.
                    agents = agents.Where(agent =>
                        (agent.FriendlyName != null && EF.Functions.ILike(agent.FriendlyName, pattern, "\\")) ||
                        (agent.Name != null && EF.Functions.ILike(agent.Name, pattern, "\\")) ||
                        agent.Tags.Any(tag => EF.Functions.ILike(tag, pattern, "\\")) ||
                        agent.DeviceInfoJson != null ||
                        EF.Functions.ILike("Agent-" + agent.Id.ToString().Substring(0, 8), pattern, "\\") ||
                        EF.Functions.ILike(agent.Id.ToString(), pattern, "\\"));
                }

                const int batchSize = 100;
                var matches = new List<ClientPresenceDto>(boundedLimit);
                var permissionsByTenant = new Dictionary<int, FleetPermissions>();
                var revision = resources is null ? projection.Revision : 0;
                var offset = 0;
                while (matches.Count < boundedLimit)
                {
                    var page = await agents
                        .OrderBy(agent => agent.TenantId)
                        .ThenBy(agent => agent.Name)
                        .ThenBy(agent => agent.Id)
                        .Skip(offset)
                        .Take(batchSize)
                        .ToListAsync(ct)
                        .ConfigureAwait(false);
                    if (page.Count == 0)
                    {
                        break;
                    }

                    var capabilityReadiness = await GatewayReadinessSnapshot.ReadAsync(httpContext.RequestServices,
                        page.Select(row => new ClientKey(row.TenantId, row.Id)).ToArray(), ct).ConfigureAwait(false);

                    offset += page.Count;
                    foreach (var row in page)
                    {
                        var agent = AgentDirectoryPresentation.Create(
                            row.TenantId,
                            row.Id,
                            row.Name,
                            row.IsEnabled,
                            row.DeviceInfoJson,
                            row.TenantName,
                            row.Tags,
                            row.FriendlyName);
                        // The physical projection supplies optional latency only. Shared committed
                        // ownership supplies the current status and exact transport fence.
                        var key = new ClientKey(agent.TenantId, agent.AgentId);
                        var current = await presence.GetSnapshotAsync(key, ct).ConfigureAwait(false);
                        var terminalAvailability = capabilityReadiness is null ? terminals.GetAvailability(key) : capabilityReadiness.Terminal(key, current);
                        var fileAvailability = capabilityReadiness is null ? files.GetAvailability(key) : capabilityReadiness.File(key, current);
                        var item = Map(agent, current, snapshots, terminalAvailability, fileAvailability, revision, timeProvider.GetUtcNow());
                        if ((!online.HasValue || item.Online == online.Value) && Matches(item, search))
                        {
                            if (!permissionsByTenant.TryGetValue(item.TenantId, out var permissions))
                            {
                                permissions = await ReadFleetPermissionsAsync(access, httpContext.User, item.TenantId, ct).ConfigureAwait(false);
                                permissionsByTenant.Add(item.TenantId, permissions);
                            }
                            var terminalGranted = Allows(permissions.Terminal, item.AgentId);
                            var terminal = permissions.WideTerminal;
                            var transport = item.Terminal;
                            if (!terminal && terminalGranted)
                            {
                                var eligible = await accounts.ListScopedTerminalProfilesAsync(httpContext.User, item.TenantId, item.AgentId, ct).ConfigureAwait(false);
                                terminal = eligible.Length > 0;
                                if (terminal && transport is { TransportReady: true })
                                {
                                    if (!eligible.Any(option => terminalAvailability?.Supports(option.Mode) == true))
                                        transport = transport with { TransportReady = false, ReadinessReason = "terminal_saved_account_runtime_unavailable" };
                                }
                            }
                            var actions = new ClientActionPermissions(Allows(permissions.Telemetry, item.AgentId), Allows(permissions.Metrics, item.AgentId),
                                terminal, terminal && !permissions.WideTerminal, Allows(permissions.Files, item.AgentId), permissions.LogsAndInventory,
                                Allows(permissions.RemoteSupport, item.AgentId)) { ScopedTerminalPrerequisiteMissing = terminalGranted && !terminal };
                            matches.Add(item with
                            {
                                CanManage = permissions.Manage,
                                Actions = actions,
                                Terminal = actions.Terminal ? transport : null,
                                File = actions.Files ? item.File : null,
                                Capabilities = item.Capabilities.Where(capability =>
                                    permissions.Manage && (actions.Files || !capability.StartsWith("file-", StringComparison.OrdinalIgnoreCase)) ||
                                    actions.Terminal && capability.StartsWith("terminal-", StringComparison.OrdinalIgnoreCase) ||
                                    actions.Files && capability.StartsWith("file-", StringComparison.OrdinalIgnoreCase) ||
                                    actions.RemoteSupport && capability.StartsWith("remote-support-", StringComparison.OrdinalIgnoreCase) ||
                                    actions.LogsAndInventory && capability.StartsWith("log-", StringComparison.OrdinalIgnoreCase)).ToArray()
                            });
                            if (matches.Count == boundedLimit)
                            {
                                break;
                            }
                        }
                    }

                    if (page.Count < batchSize)
                    {
                        break;
                    }
                }

                httpContext.Response.Headers.CacheControl = "no-store";
                return Results.Ok(new ClientPresenceListDto(
                    "akka",
                    revision,
                    matches));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsDependencyFailure(exception))
            {
                var logger = loggerFactory.CreateLogger("NetRatel.API.Endpoints.Client.ClientPresenceReadEndpoints");
                logger.LogWarning(
                    "Client presence directory dependency failed for trace {TraceId} with {FailureType}.",
                    httpContext.TraceIdentifier,
                    exception.GetType().Name);
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Client directory is temporarily unavailable.",
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = "client_directory_unavailable",
                        ["traceId"] = httpContext.TraceIdentifier
                    });
            }
        })
        .WithName("ClientPresence_List")
        .Produces<ClientPresenceListDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status503ServiceUnavailable);

        return app;
    }

    private static async Task<FleetPermissions> ReadFleetPermissionsAsync(IEffectiveAccessService access, ClaimsPrincipal user, int tenantId, CancellationToken ct)
    {
        var snapshot = await access.GetSnapshotAsync(user, tenantId, ct).ConfigureAwait(false);
        var wide = snapshot.Permissions;
        Task<Guid[]?> Ids(string permission) => wide.Contains(permission) ? Task.FromResult<Guid[]?>(null) :
            access.GetAuthorizedResourceIdsAsync(user, permission, tenantId, AccessResourceKind.Client, ct);
        return new(wide.Contains(NetRatelPermissions.ClientManagement), wide.Contains(NetRatelPermissions.TerminalAccess),
            wide.Contains(NetRatelPermissions.TelemetryRead), await Ids(NetRatelPermissions.FileRead).ConfigureAwait(false),
            await Ids(NetRatelPermissions.TelemetryRead).ConfigureAwait(false), await Ids(NetRatelPermissions.MetricHistoryRead).ConfigureAwait(false),
            await Ids(NetRatelPermissions.TerminalAccess).ConfigureAwait(false), await Ids(NetRatelPermissions.RemoteSupport).ConfigureAwait(false));
    }

    private static bool Allows(Guid[]? scoped, Guid id) => scoped is null || scoped.Contains(id);

    private sealed record FleetPermissions(bool Manage, bool WideTerminal, bool LogsAndInventory,
        Guid[]? Files, Guid[]? Telemetry, Guid[]? Metrics, Guid[]? Terminal, Guid[]? RemoteSupport);

    private static ClientPresenceDto Map(
        AgentDirectoryPresentation agent,
        ClientPresenceSnapshot current,
        IReadOnlyDictionary<ClientKey, ClientPresenceSnapshot> snapshots,
        GatewayTerminalAvailability? terminalAvailability,
        GatewayFileGatewayAvailability? fileAvailability,
        long revision,
        DateTimeOffset now)
    {
        var key = new ClientKey(agent.TenantId, agent.AgentId);
        // Internal PostgreSQL provenance stays unchanged. Only that verified shared
        // read maps to the existing public Akka authority contract.
        var snapshot = GatewayReadinessSnapshot.CommittedPresence(key, current);
        snapshots.TryGetValue(key, out var physical);
        var latencyMatches = snapshot is { Status: ClientPresenceStatus.Online, ConnectionId: not null, ConnectionEpoch: > 0 } &&
            physical is { Status: ClientPresenceStatus.Online } && physical.Client == key &&
            physical.ConnectionId == snapshot.ConnectionId && physical.ConnectionEpoch == snapshot.ConnectionEpoch &&
            physical.LatencyMeasuredAtUtc is { } measuredAt && measuredAt <= snapshot.LastReceivedAtUtc &&
            physical.LatencyExpiresAtUtc > now;
        var terminal = MapTerminal(snapshot, terminalAvailability);
        var file = MapFile(snapshot, fileAvailability);

        return new ClientPresenceDto(
            PresenceId: $"gateway:{agent.TenantId}:{agent.AgentId:N}",
            TenantId: agent.TenantId,
            AgentId: agent.AgentId,
            DisplayName: agent.DisplayName,
            HostName: agent.HostName,
            OperatingSystem: agent.OperatingSystem,
            Architecture: agent.Architecture,
            Online: snapshot?.Status == ClientPresenceStatus.Online,
            IsEnabled: agent.IsEnabled,
            LastReceivedAtUtc: snapshot?.LastReceivedAtUtc,
            AgentVersion: snapshot?.AgentVersion,
            Capabilities: snapshot?.Capabilities ?? Array.Empty<string>(),
            Source: "gateway",
            Authority: snapshot is not null ? "akka" : "unobserved",
            IsAuthoritative: snapshot?.IsAuthoritative ?? false,
            Revision: revision,
            Terminal: terminal,
            TenantName: agent.TenantName,
            File: file,
            LatencyMilliseconds: latencyMatches ? physical!.LatencyMilliseconds : null,
            LatencyMeasuredAtUtc: latencyMatches ? physical!.LatencyMeasuredAtUtc : null,
            LatencyExpiresAtUtc: latencyMatches ? physical!.LatencyExpiresAtUtc : null,
            ReportedAddress: agent.ReportedAddress,
            Tags: agent.Tags,
            FriendlyName: agent.FriendlyName);
    }

    internal static GatewayTerminalCapabilityDto MapTerminal(
        ClientPresenceSnapshot? presence,
        GatewayTerminalAvailability? availability)
    {
        var supported = presence?.Capabilities.Contains("terminal-gateway", StringComparer.OrdinalIgnoreCase) == true;
        var ready = supported && availability is not null &&
            MatchesAuthoritativePresence(presence, availability.ConnectionId, availability.ConnectionEpoch);
        var reason = presence?.Status != ClientPresenceStatus.Online
            ? "terminal_presence_offline"
            : presence?.IsAuthoritative != true
                ? "terminal_presence_not_authoritative"
                : !supported
                    ? "terminal_not_supported"
                    : availability is null
                        ? "terminal_transport_not_admitted"
                        : !ready ? "terminal_transport_fenced" : null;
        return new GatewayTerminalCapabilityDto(
            supported,
            availability?.AvailableShells ?? Array.Empty<string>(),
            ready,
            reason,
            availability?.RegisteredAtUtc);
    }

    private static bool MatchesAuthoritativePresence(ClientPresenceSnapshot? presence, Guid connectionId, ulong epoch) =>
        connectionId != Guid.Empty && epoch != 0 &&
        presence is { Status: ClientPresenceStatus.Online, IsAuthoritative: true, ConnectionEpoch: > 0 } &&
        presence.ConnectionId == connectionId && (ulong)presence.ConnectionEpoch.Value == epoch;

    internal static GatewayFileCapabilityDto MapFile(
        ClientPresenceSnapshot? presence,
        GatewayFileGatewayAvailability? availability)
    {
        // The authenticated hello advertises file-gateway when the agent
        // implementation supports it; active sessions are reported separately.
        var advertised = presence?.Capabilities.Contains("file-gateway", StringComparer.OrdinalIgnoreCase) == true;
        var sessionActive = availability is not null;
        var fenceMatchesPresence = availability is not null &&
            MatchesAuthoritativePresence(presence, availability.ConnectionId, availability.ConnectionEpoch);
        var readinessReason = presence?.Status != ClientPresenceStatus.Online
            ? "file_gateway_presence_offline"
            : presence?.IsAuthoritative != true
                ? "file_gateway_presence_not_authoritative"
                : !advertised
                    ? "file_gateway_not_advertised"
                    : !sessionActive
                        ? "file_gateway_not_admitted"
                        : !fenceMatchesPresence
                            ? "file_gateway_fenced"
                            : null;

        return new GatewayFileCapabilityDto(
            Configured: advertised,
            Advertised: advertised,
            SessionActive: sessionActive,
            FenceMatchesPresence: fenceMatchesPresence,
            ClientVersion: presence?.AgentVersion,
            NegotiatedCapabilities: availability?.NegotiatedCapabilities ?? Array.Empty<string>(),
            PresenceObservedAtUtc: presence?.LastReceivedAtUtc,
            SessionRegisteredAtUtc: availability?.RegisteredAtUtc,
            ReadinessReason: readinessReason);
    }

    private static bool Matches(ClientPresenceDto item, string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
        {
            return true;
        }

        var term = search.Trim();
        return Contains(item.DisplayName, term) ||
               Contains(item.HostName, term) ||
               Contains(item.ReportedAddress, term) ||
               item.Tags?.Any(tag => Contains(tag, term)) == true ||
               Contains(item.OperatingSystem, term) ||
               item.AgentId.ToString("D").Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private static string EscapeLikePattern(string term) =>
        term.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static bool Contains(string? value, string term) =>
        !string.IsNullOrWhiteSpace(value) && value.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static bool IsDependencyFailure(Exception exception) => exception switch
    {
        DbException or DbUpdateException or TimeoutException or AskTimeoutException => true,
        OperationCanceledException => true,
        _ => exception.InnerException is not null && IsDependencyFailure(exception.InnerException)
    };

}
