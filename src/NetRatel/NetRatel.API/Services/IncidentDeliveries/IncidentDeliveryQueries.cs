using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.RatelDesk;
using NetRatel.Application.Flows;
using NetRatel.API.Services.Monitoring;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.API.Services.IncidentDeliveries;

public sealed partial class IncidentDeliveryQueries(OrchestratorDbContext db, IEffectiveAccessService access,
    IRatelDeskConnectorStore connectors, IRatelDeskConnectorReadiness readiness, IMonitoringResourceAuthorizer? monitoring = null,
    IFlowExecutionAuthorityVerifier? flowAuthority = null, IRatelDeskConnectorAuthorization? connectorAuthority = null)
{
    internal async Task<Visibility> GetVisibilityAsync(int tenant, ClaimsPrincipal actor, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tenant);
        if (!await access.AuthorizeAsync(actor, NetRatelPermissions.FlowRead, tenant, ct))
            return new(false, false, false, false, false);
        var monitoring = await access.AuthorizeAsync(actor, NetRatelPermissions.MonitoringRead, tenant, ct);
        var jobs = await access.AuthorizeAsync(actor, NetRatelPermissions.JobManagement, tenant, ct);
        var scripts = await access.AuthorizeAsync(actor, NetRatelPermissions.ScriptExecute, tenant, ct);
        var canUseSecrets = await access.AuthorizeAsync(actor, NetRatelPermissions.SecretUse, tenant, ct);
        var resolve = canUseSecrets && await access.AuthorizeAsync(actor, NetRatelPermissions.FlowExecute, tenant, ct);
        return new(monitoring, jobs, scripts, canUseSecrets, resolve);
    }

    public async Task<IncidentDeliveryCountsDto?> CountAsync(int tenant, ClaimsPrincipal actor, CancellationToken ct)
    {
        var visibility = await GetVisibilityAsync(tenant, actor, ct);
        if (!visibility.CanRead) return null;
        var rows = Rows(tenant, visibility);
        var outstanding = Filter(rows, IncidentDeliveryFilter.Outstanding);
        return new(await outstanding.LongCountAsync(ct), await outstanding.Where(row => row.ConnectorId != Guid.Empty)
            .Select(row => row.ConnectorId).Distinct().LongCountAsync(ct),
            await Filter(rows, IncidentDeliveryFilter.AutomaticRetry).LongCountAsync(ct));
    }

    public async Task<IncidentDeliveryPageDto?> ListAsync(int tenant, ClaimsPrincipal actor, IncidentDeliveryFilter filter,
        string? search, Guid? connectorId, int page, int pageSize, bool oldestFirst, CancellationToken ct)
    {
        var visibility = await GetVisibilityAsync(tenant, actor, ct);
        if (!visibility.CanRead) return null;
        var baseline = Filter(Rows(tenant, visibility, includePendingAndSuccessful: filter == IncidentDeliveryFilter.Pending), filter);
        var rows = baseline;
        if (connectorId is { } connector) rows = rows.Where(row => row.ConnectorId == connector);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            rows = rows.Where(row => EF.Functions.ILike(row.FlowName, pattern) ||
                row.ClientName != null && EF.Functions.ILike(row.ClientName, pattern) ||
                row.SourceName != null && EF.Functions.ILike(row.SourceName, pattern) ||
                row.ConnectorName != null && EF.Functions.ILike(row.ConnectorName, pattern) ||
                row.GroupName != null && EF.Functions.ILike(row.GroupName, pattern) ||
                row.ExecutionId != null && EF.Functions.ILike(row.ExecutionId, pattern) ||
                row.FailureCode != null && EF.Functions.ILike(row.FailureCode, pattern) ||
                row.TrackingId != null && EF.Functions.ILike(row.TrackingId, pattern));
            if (Guid.TryParse(search, out var id))
                rows = baseline.Where(row => (!connectorId.HasValue || row.ConnectorId == connectorId) &&
                    (row.RunId == id || row.ActionId == id || row.EventId == id || row.OccurrenceId == id || row.FlowId == id));
        }
        var sorted = oldestFirst ? rows.OrderBy(row => row.CreatedAtUtc) : rows.OrderByDescending(row => row.CreatedAtUtc);
        var total = await rows.LongCountAsync(ct);
        var items = await sorted.ThenBy(row => row.RunId).ThenBy(row => row.ActionId)
            .Skip(page * pageSize).Take(pageSize).ToListAsync(ct);
        var current = new Dictionary<Guid, CurrentConnector>();
        foreach (var id in items.Select(row => row.ConnectorId).Distinct())
            current[id] = await ReadConnectorAsync(tenant, id, ct);
        var canClear = visibility.Resolve && visibility.Monitoring &&
            await access.AuthorizeAsync(actor, NetRatelPermissions.MonitoringClear, tenant, ct);
        return new(items.Select(row => Map(row, current[row.ConnectorId])).ToArray(), total, page, pageSize, visibility.Resolve, canClear);
    }

    public async Task<IncidentDeliveryDetailsDto?> DetailAsync(int tenant, IncidentDeliveryId id,
        ClaimsPrincipal actor, CancellationToken ct)
    {
        var visibility = await GetVisibilityAsync(tenant, actor, ct);
        if (!visibility.CanRead) return null;
        var row = await Rows(tenant, visibility, includePendingAndSuccessful: true).SingleOrDefaultAsync(item => item.RunId == id.RunId && item.ActionId == id.ActionId, ct);
        if (row is null) return null;
        var journal = await db.Set<IncidentDeliveryResolutionRecord>().AsNoTracking()
            .Where(entry => entry.TenantId == tenant && entry.RunId == id.RunId && entry.NodeId == id.ActionId)
            .OrderByDescending(entry => entry.Id).Take(IncidentDeliveryLimits.MaximumBatch)
            .Select(entry => new IncidentDeliveryAuditDto(entry.OperationId, entry.Decision, entry.Resolution,
                entry.Actor, entry.Reason, entry.RequestedAtUtc, entry.FinishedAtUtc,
                entry.ConnectorId.HasValue && entry.ConnectorRevision.HasValue
                    ? new(entry.ConnectorId.Value, entry.ConnectorRevision.Value) : null, entry.PostAttempts, entry.Code))
            .ToListAsync(ct);
        return new(Map(row, await ReadConnectorAsync(tenant, row.ConnectorId, ct)), journal);
    }

    private async Task<CurrentConnector> ReadConnectorAsync(int tenant, Guid id, CancellationToken ct)
    {
        var connector = await connectors.GetAsync(tenant, id, ct);
        if (connector is null) return new(null, null, "connector-revision-unavailable", null);
        var (_, code) = await readiness.CurrentAsync(connector, ct);
        return new(connector.Configuration.Name, connector.Revision, code,
            connector.Readiness?.ConnectorRevision == connector.Revision ? connector.Readiness.TargetValidatedAtUtc : null);
    }

    private static IQueryable<IncidentDeliveryProjection> PendingActions(IQueryable<IncidentDeliveryProjection> rows) =>
        rows.Where(row => !row.StoppedWithParent &&
            (row.Status == FlowActionStatus.Pending || row.Status == FlowActionStatus.Dispatching || row.Status == FlowActionStatus.RetryWaiting));

    private static IQueryable<IncidentDeliveryProjection> Filter(IQueryable<IncidentDeliveryProjection> rows, IncidentDeliveryFilter filter) => filter switch
    {
        IncidentDeliveryFilter.Outstanding => rows.Where(row => !row.StoppedWithParent && row.Status != FlowActionStatus.RetryWaiting &&
            row.Resolution != IncidentDeliveryResolution.Recovered && row.Resolution != IncidentDeliveryResolution.Discarded &&
            row.Resolution != IncidentDeliveryResolution.Cleared),
        IncidentDeliveryFilter.AutomaticRetry => rows.Where(row => !row.StoppedWithParent && row.Status == FlowActionStatus.RetryWaiting),
        IncidentDeliveryFilter.Pending => rows.Where(row => !row.StoppedWithParent && (row.Status == FlowActionStatus.Pending || row.Status == FlowActionStatus.Dispatching)),
        IncidentDeliveryFilter.Uncertain => rows.Where(row => row.DeliveryUncertain && row.Resolution != IncidentDeliveryResolution.Recovered &&
            row.Resolution != IncidentDeliveryResolution.Discarded && row.Resolution != IncidentDeliveryResolution.Cleared),
        IncidentDeliveryFilter.Recovered => rows.Where(row => row.Resolution == IncidentDeliveryResolution.Recovered),
        IncidentDeliveryFilter.Discarded => rows.Where(row => row.Resolution == IncidentDeliveryResolution.Discarded ||
            row.Resolution == IncidentDeliveryResolution.Cleared),
        _ => rows
    };

    private IQueryable<IncidentDeliveryProjection> Rows(int tenant, Visibility visibility, bool includePendingAndSuccessful = false) => db.Database.SqlQuery<IncidentDeliveryProjection>($"""
        SELECT a."RunId", a."NodeId" AS "ActionId", r."FlowId", f."Name" AS "FlowName", r."FlowVersionId",
            v."VersionNumber" AS "FlowVersion", f."PublishedVersionId" AS "CurrentPublishedVersionId",
            f."PublishedVersionNumber" AS "CurrentPublishedVersion", f."Revision" AS "DraftRevision", r."EventId", r."OccurrenceId",
            (r."EventJson" #>> ARRAY['data','ruleId'])::uuid AS "RuleId",
            COALESCE(r."EventJson" #>> ARRAY['data','agentId'], r."EventJson" #>> ARRAY['executionEvent','target','agentId'])::uuid AS "AgentId",
            COALESCE(r."EventJson" #>> ARRAY['data','clientName'], r."EventJson" #>> ARRAY['executionEvent','target','displayName'],
                r."EventJson" #>> ARRAY['executionEvent','target','hostName']) AS "ClientName",
            COALESCE(r."EventJson" #>> ARRAY['data','ruleName'], r."EventJson" #>> ARRAY['executionEvent','definition','name']) AS "SourceName",
            (r."EventJson" #>> ARRAY['executionEvent','sourceKind'])::int AS "SourceKind",
            r."EventJson" #>> ARRAY['executionEvent','executionId'] AS "ExecutionId",
            target."ConnectorId", a."ConnectorRevision" AS "PinnedRevision",
            c."ConfigurationJson" ->> 'Name' AS "ConnectorName",
            a."DraftJson" #>> ARRAY['supportGroup','id'] AS "GroupId",
            a."DraftJson" #>> ARRAY['supportGroup','name'] AS "GroupName",
            (r."CompletedAtUtc" IS NOT NULL AND a."Status" IN (1, 2, 3)) AS "StoppedWithParent",
            r."Code" AS "ParentCode", r."Status" AS "ParentStatus",
            a."Status", a."Code" AS "FailureCode", r."CreatedAtUtc", COALESCE(m."FinishedAtUtc", r."CompletedAtUtc") AS "CompletedAtUtc",
            CASE WHEN {visibility.Receipt} THEN COALESCE(m."ReceiptJson" ->> 'committedAtUtc', e."FullReceiptJson" ->> 'committedAtUtc')::timestamptz END AS "ReceiptAtUtc",
            COALESCE(m."PreviousAttempts" + m."PostAttempts", a."Attempts") AS "AttemptCount",
            COALESCE(m."LastAttemptUtc", a."LastAttemptAtUtc", CASE WHEN a."Attempts" = 1 THEN e."FirstPostAttemptAtUtc" END) AS "LastAttemptUtc",
            (a."Status" = 6 OR a."Attempts" > 0 OR e."FirstPostAttemptAtUtc" IS NOT NULL
                OR COALESCE(m."MayHaveCommitted", false) OR COALESCE(e."MayHaveCommitted", false))
                AND m."ReceiptJson" IS NULL AND e."FullReceiptJson" IS NULL AS "DeliveryUncertain",
            m."Resolution", m."Code" AS "ResolutionCode",
            CASE WHEN {visibility.Receipt} THEN COALESCE(m."ReceiptJson" ->> 'incidentId', e."FullReceiptJson" ->> 'incidentId') END AS "IncidentId",
            CASE WHEN {visibility.Receipt} THEN COALESCE(m."ReceiptJson" ->> 'trackingId', e."FullReceiptJson" ->> 'trackingId') END AS "TrackingId",
            CASE WHEN {visibility.Receipt} THEN COALESCE(m."ReceiptJson" #>> ARRAY['presentationReceipt','publicLink'],
                e."FullReceiptJson" #>> ARRAY['presentationReceipt','publicLink']) END AS "IncidentLink"
        FROM "FlowActions" a
        JOIN "FlowRuns" r ON r."TenantId" = a."TenantId" AND r."Id" = a."RunId"
        JOIN "FlowVersions" v ON v."TenantId" = r."TenantId" AND v."Id" = r."FlowVersionId"
        JOIN "FlowDefinitions" f ON f."TenantId" = r."TenantId" AND f."Id" = r."FlowId"
        LEFT JOIN "FlowReceiverEvidence" e ON e."TenantId" = a."TenantId" AND e."RunId" = a."RunId" AND e."NodeId" = a."NodeId"
        CROSS JOIN LATERAL (SELECT COALESCE((a."DraftJson" ->> 'connectorId')::uuid, {Guid.Empty}) AS "ConnectorId") target
        LEFT JOIN "RatelDeskConnectors" c ON c."TenantId" = a."TenantId" AND c."Id" = target."ConnectorId"
        LEFT JOIN LATERAL (
            SELECT * FROM "IncidentDeliveryResolutions" resolution
            WHERE resolution."TenantId" = a."TenantId" AND resolution."RunId" = a."RunId" AND resolution."NodeId" = a."NodeId"
            ORDER BY resolution."Id" DESC LIMIT 1
        ) m ON true
        WHERE a."TenantId" = {tenant} AND (a."Status" IN (3, 5, 6) OR (r."CompletedAtUtc" IS NOT NULL AND a."Status" IN (1, 2)) OR ({includePendingAndSuccessful} AND a."Status" IN (1, 2, 4)))
          AND COALESCE(a."DraftJson" ->> 'kind', '0') = '0'
          AND (CASE r."EventJson" #>> ARRAY['executionEvent','sourceKind']
               WHEN '1' THEN {visibility.Jobs} WHEN '2' THEN {visibility.Scripts} WHEN '3' THEN {visibility.Jobs}
               ELSE (NOT (r."EventJson" ? 'executionEvent') AND {visibility.Monitoring}) END)
        """);

    private static IncidentDeliveryRowDto Map(IncidentDeliveryProjection row, CurrentConnector connector)
    {
        var failure = row.StoppedWithParent ? "delivery-parent-terminal" : IncidentDeliveryDiagnostic.SafeCode(row.FailureCode);
        return new(new(row.RunId, row.ActionId), row.FlowId, row.FlowName, row.FlowVersionId, row.FlowVersion,
            row.CurrentPublishedVersionId, row.CurrentPublishedVersion, row.DraftRevision, row.EventId, row.OccurrenceId, row.RuleId, row.AgentId,
            row.ClientName, row.SourceName, row.SourceKind, row.ExecutionId, row.ConnectorId, row.PinnedRevision ?? 0,
            connector.Name ?? row.ConnectorName, connector.Revision, connector.Code, connector.VerifiedAtUtc,
            row.GroupId is null ? null : new(row.GroupId, row.GroupName ?? row.GroupId), row.Status,
            failure, IncidentDeliveryDiagnostic.Explain(failure), row.AttemptCount, row.LastAttemptUtc, row.CreatedAtUtc,
            row.DeliveryUncertain, row.Resolution, row.ResolutionCode, row.IncidentId is null ? null : new(row.IncidentId, row.TrackingId,
                Uri.TryCreate(row.IncidentLink, UriKind.Absolute, out var link) && link.Scheme == "https" && link.UserInfo.Length == 0 &&
                link.Query.Length == 0 && link.Fragment.Length == 0 ? row.IncidentLink : null))
        {
            TerminalParentReason = row.StoppedWithParent
                ? IncidentDeliveryDiagnostic.SafeCode(row.ParentCode ?? row.ParentStatus.ToString()) : null
        };
    }

    internal sealed record Visibility(bool Monitoring, bool Jobs, bool Scripts, bool Receipt, bool Resolve)
    {
        public bool CanRead => Monitoring || Jobs || Scripts;
        public bool CanReadSource(FlowExecutionSourceKind? kind) => kind switch
        {
            FlowExecutionSourceKind.Script => Scripts,
            FlowExecutionSourceKind.Job or FlowExecutionSourceKind.Request => Jobs,
            null => Monitoring,
            _ => false
        };
    }

    private sealed record CurrentConnector(string? Name, long? Revision, string Code, DateTimeOffset? VerifiedAtUtc);
}

internal sealed class IncidentDeliveryProjection
{
    public Guid RunId { get; set; }
    public Guid ActionId { get; set; }
    public Guid FlowId { get; set; }
    public string FlowName { get; set; } = "";
    public Guid FlowVersionId { get; set; }
    public int FlowVersion { get; set; }
    public Guid? CurrentPublishedVersionId { get; set; }
    public int CurrentPublishedVersion { get; set; }
    public long DraftRevision { get; set; }
    public Guid EventId { get; set; }
    public Guid OccurrenceId { get; set; }
    public Guid? RuleId { get; set; }
    public Guid? AgentId { get; set; }
    public string? ClientName { get; set; }
    public string? SourceName { get; set; }
    public FlowExecutionSourceKind? SourceKind { get; set; }
    public string? ExecutionId { get; set; }
    public Guid ConnectorId { get; set; }
    public long? PinnedRevision { get; set; }
    public string? ConnectorName { get; set; }
    public string? GroupId { get; set; }
    public string? GroupName { get; set; }
    public bool StoppedWithParent { get; set; }
    public string? ParentCode { get; set; }
    public FlowRunStatus ParentStatus { get; set; }
    public FlowActionStatus Status { get; set; }
    public string? FailureCode { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset? ReceiptAtUtc { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? LastAttemptUtc { get; set; }
    public bool DeliveryUncertain { get; set; }
    public IncidentDeliveryResolution? Resolution { get; set; }
    public string? ResolutionCode { get; set; }
    public string? IncidentId { get; set; }
    public string? TrackingId { get; set; }
    public string? IncidentLink { get; set; }
}
