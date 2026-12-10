using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.AgentDirectory;
using NetRatel.API.Services.Monitoring;
using NetRatel.API.Services.Search;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Netclaw;

namespace NetRatel.API.Endpoints.Search;

public static partial class GlobalSearchEndpoints
{
    private static async Task<IResult> SearchAlertsAsync([FromServices] OrchestratorDbContext db, [FromServices] IEffectiveAccessService access,
        ClaimsPrincipal principal, [FromServices] DatabaseCommandMetricsInterceptor metrics, [FromServices] ILoggerFactory log,
        [FromQuery] string? q, [FromQuery] int pageSize = 6, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        var allowed = await SearchAlertAccess.ReadAsync(principal, access, ct);
        var term = NormalizeOpsTerm(q); var take = NormalizePageSize(pageSize);
        if (!allowed.CanSearch) return Results.Ok(new PagedResult<GlobalSearchAlertDto>([], Math.Clamp(page, 1, 4000), take, 0));
        metrics.Reset(); var started = Stopwatch.GetTimestamp();
        var rows = await BuildAlertQuery(db, term, allowed.Wide, allowed).Skip(OpsOffset(page, take)).Take(take).ToListAsync(ct);
        var elapsed = Stopwatch.GetElapsedTime(started);
        LogSearch(log, metrics, "alerts", term, rows.Count, rows.Count, started, elapsed, TimeSpan.Zero);
        return Results.Ok(new PagedResult<GlobalSearchAlertDto>(rows, Math.Clamp(page, 1, 4000), take, rows.Count));
    }

    private static async Task<IResult> SearchFlowsAsync([FromServices] OrchestratorDbContext db, [FromServices] IEffectiveAccessService access,
        ClaimsPrincipal principal, [FromServices] DatabaseCommandMetricsInterceptor metrics, [FromServices] ILoggerFactory log,
        [FromQuery] string? q, [FromQuery] int pageSize = 6, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        var ids = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.FlowRead, ct);
        var term = NormalizeOpsTerm(q); var take = NormalizePageSize(pageSize);
        metrics.Reset(); var started = Stopwatch.GetTimestamp();
        var rows = await BuildFlowQuery(db, term, ids).Skip(OpsOffset(page, take)).Take(take).ToListAsync(ct);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var current = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.FlowRead, ct);
        rows = rows.Where(row => InScope(current, row.TenantId)).Select(row => row with { TenantName = Bound(row.TenantName, 160) ?? "" }).ToList();
        LogSearch(log, metrics, "flows", term, rows.Count, rows.Count, started, elapsed, TimeSpan.Zero);
        return Results.Ok(new PagedResult<GlobalSearchFlowDto>(rows, Math.Clamp(page, 1, 4000), take, rows.Count));
    }

    private static async Task<IResult> SearchInvestigationsAsync([FromServices] OrchestratorDbContext db, [FromServices] IEffectiveAccessService access,
        ClaimsPrincipal principal, [FromServices] DatabaseCommandMetricsInterceptor metrics, [FromServices] ILoggerFactory log,
        [FromQuery] string? q, [FromQuery] int pageSize = 6, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        var ids = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.TelemetryRead, ct);
        var alertIds = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.MonitoringRead, ct);
        var flowIds = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.FlowRead, ct);
        var term = NormalizeOpsTerm(q); var take = NormalizePageSize(pageSize);
        metrics.Reset(); var started = Stopwatch.GetTimestamp();
        var rows = await BuildInvestigationQuery(db, term, ids, alertIds, flowIds).Skip(OpsOffset(page, take)).Take(take).ToListAsync(ct);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var current = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.TelemetryRead, ct);
        var currentAlerts = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.MonitoringRead, ct);
        var currentFlows = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.FlowRead, ct);
        rows = rows.Where(row => InScope(current, row.TenantId) && (row.OccurrenceId is null || InScope(currentAlerts, row.TenantId)))
            .Select(row => row with
            {
                TenantName = Bound(row.TenantName, 160) ?? "", ClientContext = Bound(row.ClientContext, 160),
                FlowRunId = InScope(currentFlows, row.TenantId) ? row.FlowRunId : null
            }).ToList();
        LogSearch(log, metrics, "investigations", term, rows.Count, rows.Count, started, elapsed, TimeSpan.Zero);
        return Results.Ok(new PagedResult<GlobalSearchInvestigationDto>(rows, Math.Clamp(page, 1, 4000), take, rows.Count));
    }

    internal static IQueryable<GlobalSearchFlowDto> BuildFlowQuery(OrchestratorDbContext db, string? term, int[]? ids = null)
    {
        var flows = db.FlowDefinitions.AsNoTracking().Where(row => row.DeletedAtUtc == null);
        if (ids is not null) flows = flows.Where(row => ids.Contains(row.TenantId));
        var query = from flow in flows join tenant in db.Tenants.AsNoTracking() on flow.TenantId equals tenant.Id
                    select new { Flow = flow, TenantName = tenant.Name };
        if (term is not null)
        {
            var like = OpsLike(term); var hasId = Guid.TryParse(term, out var id);
            var enabled = term.Equals("enabled", StringComparison.OrdinalIgnoreCase);
            var disabled = term.Equals("disabled", StringComparison.OrdinalIgnoreCase);
            var published = term.Equals("published", StringComparison.OrdinalIgnoreCase);
            var draft = term.Equals("draft", StringComparison.OrdinalIgnoreCase);
            query = db.Database.IsNpgsql()
                ? query.Where(row => EF.Functions.ILike(row.Flow.Name, like) || EF.Functions.ILike(row.TenantName, like) ||
                    (hasId && (row.Flow.Id == id || row.Flow.PublishedVersionId == id || db.FlowRuns.Any(run => run.TenantId == row.Flow.TenantId && run.FlowId == row.Flow.Id && run.Id == id))) ||
                    (enabled && row.Flow.Enabled) || (disabled && !row.Flow.Enabled) || (published && row.Flow.PublishedVersionNumber > 0) || (draft && row.Flow.PublishedVersionNumber == 0))
                : query.Where(row => row.Flow.Name.ToUpper().Contains(term.ToUpper()) || row.TenantName.ToUpper().Contains(term.ToUpper()) ||
                    (hasId && (row.Flow.Id == id || row.Flow.PublishedVersionId == id || db.FlowRuns.Any(run => run.TenantId == row.Flow.TenantId && run.FlowId == row.Flow.Id && run.Id == id))) ||
                    (enabled && row.Flow.Enabled) || (disabled && !row.Flow.Enabled) || (published && row.Flow.PublishedVersionNumber > 0) || (draft && row.Flow.PublishedVersionNumber == 0));
        }
        return query.OrderBy(row => row.Flow.Name).ThenBy(row => row.Flow.Id)
            .Select(row => new GlobalSearchFlowDto(row.Flow.Id, row.Flow.TenantId, row.Flow.Name,
                row.TenantName.Length > 160 ? row.TenantName.Substring(0, 160) : row.TenantName, row.Flow.Enabled, row.Flow.PublishedVersionNumber));
    }

    internal static IQueryable<GlobalSearchInvestigationDto> BuildInvestigationQuery(OrchestratorDbContext db, string? term,
        int[]? ids = null, int[]? alertIds = null, int[]? flowTenants = null)
    {
        var investigations = db.AiInvestigations.AsNoTracking();
        if (ids is not null) investigations = investigations.Where(row => ids.Contains(row.TenantId));
        if (alertIds is not null) investigations = investigations.Where(row => row.OccurrenceId == null || alertIds.Contains(row.TenantId));
        var query = from investigation in investigations join tenant in db.Tenants.AsNoTracking() on investigation.TenantId equals tenant.Id
                    select new { Investigation = investigation, TenantName = tenant.Name };
        if (term is not null)
        {
            var like = OpsLike(term); var hasId = Guid.TryParse(term, out var id);
            var hasState = Enum.TryParse<InvestigationState>(term, true, out var state) && Enum.IsDefined(state);
            var matchingAgents = db.Database.IsNpgsql() ? MatchingOpsAgents(db, like, ids) : null;
            query = db.Database.IsNpgsql()
                ? query.Where(row => EF.Functions.ILike(row.Investigation.Title, like) || EF.Functions.ILike(row.TenantName, like) ||
                    (hasId && (row.Investigation.Id == id || row.Investigation.OccurrenceId == id ||
                        row.Investigation.FlowRunId == id && (flowTenants == null || flowTenants.Contains(row.Investigation.TenantId)))) ||
                    (hasState && row.Investigation.State == state) ||
                    db.Agents.Any(agent => agent.TenantId == row.Investigation.TenantId && row.Investigation.AgentIds.Contains(agent.Id) &&
                        ((agent.FriendlyName != null && EF.Functions.ILike(agent.FriendlyName, like)) || (agent.Name != null && EF.Functions.ILike(agent.Name, like)) ||
                         agent.Tags.Any(tag => EF.Functions.ILike(tag, like)) || matchingAgents!.Contains(agent.Id))))
                : query.Where(row => row.Investigation.Title.ToUpper().Contains(term.ToUpper()) || row.TenantName.ToUpper().Contains(term.ToUpper()) ||
                    (hasId && (row.Investigation.Id == id || row.Investigation.OccurrenceId == id ||
                        row.Investigation.FlowRunId == id && (flowTenants == null || flowTenants.Contains(row.Investigation.TenantId)))) ||
                    (hasState && row.Investigation.State == state) ||
                    db.Agents.Any(agent => agent.TenantId == row.Investigation.TenantId && row.Investigation.AgentIds.Contains(agent.Id) &&
                        ((agent.FriendlyName != null && agent.FriendlyName.ToUpper().Contains(term.ToUpper())) || (agent.Name != null && agent.Name.ToUpper().Contains(term.ToUpper())) ||
                         agent.Tags.Any(tag => tag.ToUpper().Contains(term.ToUpper())) || DeviceMetadataMatches(agent.DeviceInfoJson, term))));
        }
        return query.OrderByDescending(row => row.Investigation.LastActivityUtc).ThenBy(row => row.Investigation.Id)
            .Select(row => new GlobalSearchInvestigationDto(row.Investigation.Id, row.Investigation.TenantId, row.Investigation.Title,
                row.TenantName.Length > 160 ? row.TenantName.Substring(0, 160) : row.TenantName,
                row.Investigation.State.ToString(), db.Agents.Where(agent => agent.TenantId == row.Investigation.TenantId && row.Investigation.AgentIds.Contains(agent.Id))
                    .OrderBy(agent => agent.Id).Select(agent => (agent.FriendlyName ?? agent.Name ?? "").Substring(0,
                        Math.Min(160, (agent.FriendlyName ?? agent.Name ?? "").Length))).FirstOrDefault(), row.Investigation.OccurrenceId,
                flowTenants == null || flowTenants.Contains(row.Investigation.TenantId) ? row.Investigation.FlowRunId : null,
                row.Investigation.AgentIds.Length == 0));
    }

    internal static IQueryable<GlobalSearchAlertDto> BuildAlertQuery(OrchestratorDbContext db, string? term, int[]? ids = null,
        SearchAlertAccess? grants = null)
    {
        if (!db.Database.IsNpgsql())
        {
            var occurrences = db.MonitoringOccurrences.AsNoTracking().Where(row => !row.ResourceKey.StartsWith("sensor:"));
            if (ids is not null) occurrences = occurrences.Where(row => ids.Contains(row.TenantId));
            var query = from occurrence in occurrences join tenant in db.Tenants.AsNoTracking() on occurrence.TenantId equals tenant.Id
                        join agent in db.Agents.AsNoTracking() on new { occurrence.TenantId, Id = occurrence.AgentId } equals new { agent.TenantId, agent.Id } into clients
                        from agent in clients.DefaultIfEmpty()
                        select new { Occurrence = occurrence, TenantName = tenant.Name, Agent = agent };
            if (term is not null)
                query = query.Where(row => JsonText(row.Occurrence.OccurrenceJson, "PinnedRule", "Name").Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    row.TenantName.Contains(term, StringComparison.OrdinalIgnoreCase) || row.Occurrence.ResourceKey.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    row.Occurrence.OccurrenceId.ToString().Equals(term, StringComparison.OrdinalIgnoreCase) ||
                    (row.Agent != null && ((row.Agent.FriendlyName ?? row.Agent.Name ?? "").Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        row.Agent.Tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase)) || DeviceMetadataMatches(row.Agent.DeviceInfoJson, term))) ||
                    AlertSeverity(row.Occurrence.OccurrenceJson).Equals(term, StringComparison.OrdinalIgnoreCase) ||
                    (row.Occurrence.EndedAtUtc == null ? "Firing" : "Closed").Equals(term, StringComparison.OrdinalIgnoreCase));
            return query.OrderByDescending(row => row.Occurrence.RaisedAtUtc).ThenBy(row => row.Occurrence.OccurrenceId)
                .Select(row => new GlobalSearchAlertDto(row.Occurrence.OccurrenceId, row.Occurrence.TenantId,
                    JsonText(row.Occurrence.OccurrenceJson, "PinnedRule", "Name"), row.TenantName, row.Agent == null ? JsonText(row.Occurrence.OccurrenceJson, "ClientIdentity", "DisplayName") : row.Agent.FriendlyName ?? row.Agent.Name,
                    row.Occurrence.ResourceKey, AlertSeverity(row.Occurrence.OccurrenceJson), row.Occurrence.EndedAtUtc == null ? "Firing" : "Closed"));
        }
        // Read only named presentation fields from the immutable snapshot. Execution
        // principal/credential IDs and arbitrary JSON values are never searchable.
        var unrestricted = ids is null; var scope = ids ?? []; var noTerm = term is null; var like = OpsLike(term ?? "");
        var scoped = grants is null ? "[]" : JsonSerializer.Serialize(
            Rows(grants.ActiveClients, sensor: false, history: false).Concat(Rows(grants.HistoryClients, sensor: false, history: true))
                .Concat(Rows(grants.ActiveSensors, sensor: true, history: false)).Concat(Rows(grants.HistorySensors, sensor: true, history: true)));
        return db.Database.SqlQuery<GlobalSearchAlertDto>($"""
            SELECT o."OccurrenceId", o."TenantId", left(coalesce(o."OccurrenceJson" -> 'PinnedRule' ->> 'Name', 'Monitoring alert'), 200) AS "Title",
                left(t."Name", 160) AS "TenantName",
                left(CASE WHEN p."SensorId" IS NOT NULL THEN p."Name" ELSE
                    coalesce(a."FriendlyName", o."OccurrenceJson" -> 'ClientIdentity' ->> 'DisplayName', a."Name", 'Monitored clients') END, 160) AS "ClientName",
                left(o."ResourceKey", 160) AS "Resource", CASE o."OccurrenceJson" -> 'PinnedRule' ->> 'Severity' WHEN '0' THEN 'Information' WHEN '1' THEN 'Warning' WHEN '2' THEN 'Critical' ELSE 'Unknown' END AS "Severity",
                CASE WHEN o."EndedAtUtc" IS NOT NULL THEN 'Closed' WHEN s."Phase" = 3 THEN 'Recovering' ELSE 'Firing' END AS "State"
            FROM "MonitoringOccurrences" o JOIN "Tenants" t ON t."Id" = o."TenantId"
            LEFT JOIN "Agents" a ON a."TenantId" = o."TenantId" AND a."Id" = o."AgentId" AND o."ResourceKey" NOT LIKE 'sensor:%'
            LEFT JOIN "Sensors" p ON p."TenantId" = o."TenantId" AND p."SensorId" = o."RuleId" AND p."RetiredAtUtc" IS NULL
                AND o."ResourceKey" LIKE 'sensor:%'
            LEFT JOIN "MonitoringSeries" s ON s."TenantId" = o."TenantId" AND s."RuleId" = o."RuleId" AND s."AgentId" = o."AgentId" AND s."ResourceKey" = o."ResourceKey" AND s."ActiveOccurrenceId" = o."OccurrenceId"
            WHERE t."DeletedAtUtc" IS NULL AND (
                (o."ResourceKey" NOT LIKE 'sensor:%' AND ({unrestricted} OR o."TenantId" = ANY({scope})))
                OR EXISTS (
                    SELECT 1 FROM jsonb_to_recordset({scoped}::jsonb) AS grant_scope("TenantId" int, "ResourceId" uuid, "Sensor" bool, "History" bool)
                    WHERE (grant_scope."TenantId" IS NULL OR grant_scope."TenantId"=o."TenantId")
                        AND grant_scope."History" = (o."EndedAtUtc" IS NOT NULL)
                        AND (
                            (grant_scope."Sensor" AND p."SensorId" IS NOT NULL
                                AND (grant_scope."ResourceId" IS NULL OR grant_scope."ResourceId"=p."SensorId"))
                            OR (NOT grant_scope."Sensor" AND a."Id" IS NOT NULL AND a."DeletedAtUtc" IS NULL
                                AND a."RevokedAtUtc" IS NULL AND a."SupersededAtUtc" IS NULL
                                AND (grant_scope."ResourceId" IS NULL OR grant_scope."ResourceId"=a."Id"))
                        )
                )
            ) AND ({noTerm} OR
                o."OccurrenceJson" -> 'PinnedRule' ->> 'Name' ILIKE {like} OR t."Name" ILIKE {like} OR o."ResourceKey" ILIKE {like} OR o."OccurrenceId"::text ILIKE {like} OR
                a."FriendlyName" ILIKE {like} OR a."Name" ILIKE {like} OR p."Name" ILIKE {like} OR
                (CASE WHEN jsonb_typeof((CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) -> 'hostName') = 'string' THEN (CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) ->> 'hostName' END) ILIKE {like} OR
                (CASE WHEN jsonb_typeof((CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) -> 'reportedAddress') = 'string' THEN (CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) ->> 'reportedAddress' END) ILIKE {like} OR
                (CASE WHEN jsonb_typeof((CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) -> 'ipAddress') = 'string' THEN (CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) ->> 'ipAddress' END) ILIKE {like} OR
                (p."SensorId" IS NULL AND (o."OccurrenceJson" -> 'ClientIdentity' ->> 'DisplayName' ILIKE {like}
                    OR o."OccurrenceJson" -> 'ClientIdentity' ->> 'Hostname' ILIKE {like} OR o."OccurrenceJson" -> 'ClientIdentity' ->> 'ReportedAddress' ILIKE {like})) OR
                EXISTS (SELECT 1 FROM unnest(a."Tags") tag WHERE tag ILIKE {like}) OR
                CASE o."OccurrenceJson" -> 'PinnedRule' ->> 'Severity' WHEN '0' THEN 'Information' WHEN '1' THEN 'Warning' WHEN '2' THEN 'Critical' ELSE 'Unknown' END ILIKE {like} OR
                CASE WHEN o."EndedAtUtc" IS NOT NULL THEN 'Closed' WHEN s."Phase" = 3 THEN 'Recovering' ELSE 'Firing' END ILIKE {like})
            ORDER BY o."RaisedAtUtc" DESC, o."OccurrenceId"
            """);
    }

    private static IEnumerable<SearchAlertGrant> Rows(AuthorizedTenantResources[]? grants, bool sensor, bool history) =>
        grants is null ? [new(null, null, sensor, history)] : grants.SelectMany(grant => grant.ResourceIds is null
            ? [new SearchAlertGrant(grant.TenantId, null, sensor, history)]
            : grant.ResourceIds.Select(id => new SearchAlertGrant(grant.TenantId, id, sensor, history)));

    private sealed record SearchAlertGrant(int? TenantId, Guid? ResourceId, bool Sensor, bool History);

    private static IQueryable<Guid> MatchingOpsAgents(OrchestratorDbContext db, string like, int[]? ids)
    {
        var unrestricted = ids is null; var scope = ids ?? [];
        return db.Database.SqlQuery<Guid>($"""
        SELECT a."Id" AS "Value" FROM "Agents" a WHERE ({unrestricted} OR a."TenantId" = ANY({scope})) AND (
            (CASE WHEN jsonb_typeof((CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) -> 'hostName') = 'string' THEN (CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) ->> 'hostName' END) ILIKE {like} OR
            (CASE WHEN jsonb_typeof((CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) -> 'reportedAddress') = 'string' THEN (CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) ->> 'reportedAddress' END) ILIKE {like} OR
            (CASE WHEN jsonb_typeof((CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) -> 'ipAddress') = 'string' THEN (CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb ELSE 'null'::jsonb END) ->> 'ipAddress' END) ILIKE {like})
        """);
    }

    private static async Task<IResult> AlertDetailAsync(int tenantId, Guid occurrenceId, [FromServices] OrchestratorDbContext db,
        [FromServices] IEffectiveAccessService access, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (tenantId <= 0) return Results.Forbid();
        var wide = await access.AuthorizeAsync(principal, NetRatelPermissions.MonitoringRead, tenantId, ct);
        if (!wide)
        {
            var hasScope = false;
            foreach (var permission in new[] { NetRatelPermissions.AlertRead, NetRatelPermissions.AlertHistoryRead })
            {
                var clients = await access.GetAuthorizedResourceIdsAsync(principal, permission, tenantId, AccessResourceKind.Client, ct);
                var sensors = await access.GetAuthorizedResourceIdsAsync(principal, permission, tenantId, AccessResourceKind.Sensor, ct);
                if (clients is not { Length: 0 } || sensors is not { Length: 0 }) { hasScope = true; break; }
            }
            if (!hasScope) return Results.Forbid();
        }
        var row = await db.MonitoringOccurrences.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && row.OccurrenceId == occurrenceId, ct);
        if (row is null) return Results.NotFound();
        var sensor = row.ResourceKey.StartsWith(NetRatel.Application.Monitoring.SensorMonitoringRule.ResourcePrefix, StringComparison.Ordinal);
        if (!wide)
        {
            var permission = row.EndedAtUtc.HasValue ? NetRatelPermissions.AlertHistoryRead : NetRatelPermissions.AlertRead;
            var resource = sensor ? new AccessResource(AccessResourceKind.Sensor, row.RuleId) : new(AccessResourceKind.Client, row.AgentId);
            if (!await access.AuthorizeResourceAsync(principal, permission, tenantId, resource, ct)) return Results.NotFound();
            var current = sensor
                ? await access.AuthorizeResourceAsync(principal, NetRatelPermissions.SensorRead, tenantId, resource, ct) &&
                    await db.Sensors.AnyAsync(item => item.TenantId == tenantId && item.SensorId == resource.Id && item.RetiredAtUtc == null, ct)
                : await AgentDirectorySearch.Current(db.Agents).AnyAsync(item => item.TenantId == tenantId && item.Id == resource.Id, ct);
            if (!current) return Results.NotFound();
        }
        var occurrence = JsonSerializer.Deserialize<MonitoringOccurrenceDto>(row.OccurrenceJson);
        if (occurrence is null || occurrence.OccurrenceId != occurrenceId || occurrence.PinnedRule.TenantId != tenantId || occurrence.PinnedRule.RuleId != row.RuleId) return Results.NotFound();
        if (wide && occurrence.PinnedRule.Sensor is not null &&
            !await access.AuthorizeAsync(principal, NetRatelPermissions.SensorRead, tenantId, ct)) return Results.Forbid();
        if (!wide && sensor != (occurrence.PinnedRule.Sensor is not null)) return Results.NotFound();
        return Results.Ok(new MonitoringAlertDetailDto(tenantId, row.RuleId, !wide && sensor ? Guid.Empty : row.AgentId, row.ResourceKey,
            wide ? occurrence : ScopedAlertProjection.Occurrence(occurrence)));
    }

    private static bool InScope(int[]? ids, int tenantId) => ids is null || ids.Contains(tenantId);
    private static int OpsOffset(int page, int take) => (Math.Clamp(page, 1, 4000) - 1) * take;
    private static string OpsLike(string term) => $"%{term.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";
    private static string? NormalizeOpsTerm(string? term) => NormalizeTerm(term) is { } value ? value[..Math.Min(200, value.Length)] : null;
    private static string? Bound(string? value, int length) => value is null ? null : new string(value.Where(character => !char.IsControl(character)).Take(length).ToArray());
    private static bool DeviceMetadataMatches(string? json, string term)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object && new[] { "hostName", "reportedAddress", "ipAddress" }.Any(field =>
                document.RootElement.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Contains(term, StringComparison.OrdinalIgnoreCase) == true);
        }
        catch (JsonException) { return false; }
    }
    private static string JsonText(string json, string parent, string field)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(parent, out var element) && element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var value)
            ? value.ToString() : "";
    }
    private static string AlertSeverity(string json) => int.TryParse(JsonText(json, "PinnedRule", "Severity"), out var severity) && Enum.IsDefined(typeof(MonitoringSeverity), severity)
        ? ((MonitoringSeverity)severity).ToString() : "Unknown";
}
