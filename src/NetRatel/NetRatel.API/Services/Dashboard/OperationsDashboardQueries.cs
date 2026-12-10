using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.API.Services.Dashboard;

internal static class OperationsDashboardQueries
{
    public static Task<DashboardPresenceCounts> PresenceAsync(OrchestratorDbContext db, int tenantId,
        Guid[]? clients, DateTimeOffset now, CancellationToken ct) =>
        db.Database.SqlQuery<DashboardPresenceCounts>($"""
            SELECT count(*) FILTER (WHERE a."IsEnabled" AND a."Status"=0 AND a."RevokedAtUtc" IS NULL
                AND o."Active" AND o."AcceptanceGuardAtUtc" IS NOT NULL AND o."ConnectionEpoch">0
                AND o."ConnectionId" IS NOT NULL AND o."LastHeartbeatSequence">0
                AND o."AuthenticationExpiresAtUtc">GREATEST({now},CURRENT_TIMESTAMP)
                AND o."PresenceExpiresAtUtc">GREATEST({now},CURRENT_TIMESTAMP)) AS "OnlineClients",
                count(*) AS "TotalClients"
            FROM "Agents" a LEFT JOIN "ClientConnectionOwners" o
                ON o."TenantId"=a."TenantId" AND o."AgentId"=a."Id"
            WHERE a."TenantId"={tenantId} AND a."DeletedAtUtc" IS NULL AND a."SupersededAtUtc" IS NULL
                AND ({clients == null} OR (a."RevokedAtUtc" IS NULL AND a."Id" = ANY({clients ?? []})))
            """).SingleAsync(ct);

    public static Task<DashboardAlertCounts> AlertsAsync(OrchestratorDbContext db, int tenantId,
        OperationsDashboardAccess scope, int page, int pageSize, CancellationToken ct) =>
        db.Database.SqlQuery<DashboardAlertCounts>($"""
            WITH tenant_series AS (
                SELECT s.*, (s."ResourceKey" LIKE 'sensor:%') AS "IsSensor"
                FROM "MonitoringSeries" s WHERE s."TenantId"={tenantId}
            ), members AS (
                SELECT DISTINCT s."RuleId", s."AgentId" AS "SeriesAgent", s."ResourceKey",
                    member."Id"::uuid AS "AgentId", s."Phase", s."ActiveOccurrenceId", s."StateJson",
                    s."Acknowledged", s."EvidenceQuality", s."Suppressed"
                FROM tenant_series s CROSS JOIN LATERAL jsonb_array_elements_text(
                    CASE WHEN s."IsSensor" THEN '[]'::jsonb
                    WHEN s."AgentId"={Guid.Empty} AND s."ResourceKey"={MonitoringOfflinePresentation.ResourceKey}
                    THEN COALESCE(s."StateJson" -> 'OfflineAgentIds', '[]'::jsonb)
                    WHEN s."AgentId"<>{Guid.Empty} THEN jsonb_build_array(s."AgentId") ELSE '[]'::jsonb END) AS member("Id")
                WHERE {scope.TenantMonitoring} OR (
                    ({scope.Alerts.Clients == null} OR member."Id"::uuid = ANY({scope.Alerts.Clients ?? []}))
                    AND EXISTS (SELECT 1 FROM "Agents" a WHERE a."TenantId"={tenantId} AND a."Id"=member."Id"::uuid
                        AND a."DeletedAtUtc" IS NULL AND a."RevokedAtUtc" IS NULL AND a."SupersededAtUtc" IS NULL))
            ), visible_sensors AS (
                SELECT s."SensorId", s."Name"
                FROM "Sensors" s WHERE s."TenantId"={tenantId} AND s."RetiredAtUtc" IS NULL
                    AND ({scope.Alerts.Sensors == null} OR s."SensorId" = ANY({scope.Alerts.Sensors ?? []}))
            ), visible_series AS (
                SELECT s.* FROM tenant_series s
                WHERE (s."IsSensor" AND EXISTS (SELECT 1 FROM visible_sensors p WHERE p."SensorId"=s."RuleId"))
                    OR (NOT s."IsSensor" AND ({scope.TenantMonitoring} OR EXISTS (
                        SELECT 1 FROM members m WHERE m."RuleId"=s."RuleId" AND m."SeriesAgent"=s."AgentId" AND m."ResourceKey"=s."ResourceKey")))
            ), rollup AS (
                SELECT m."AgentId", max(COALESCE((m."StateJson" -> 'Occurrence' -> 'PinnedRule' ->> 'Severity')::int, 0)) AS "HighestSeverity",
                    count(*) AS "ActiveOccurrences", count(*) FILTER (WHERE m."Acknowledged") AS "AcknowledgedOccurrences",
                    count(*) FILTER (WHERE m."Phase"={(short)MonitoringPhase.Firing}) AS "FiringOccurrences",
                    count(*) FILTER (WHERE m."EvidenceQuality"={(short)MonitoringEvidenceQuality.Unknown}) AS "UnknownOccurrences",
                    count(*) FILTER (WHERE m."Suppressed") AS "SuppressedOccurrences"
                FROM members m WHERE m."ActiveOccurrenceId" IS NOT NULL
                    AND ({scope.Fleet == null} OR m."AgentId" = ANY({scope.Fleet ?? []}))
                GROUP BY m."AgentId"
            ), page_rows AS (
                SELECT * FROM rollup ORDER BY "HighestSeverity" DESC, "ActiveOccurrences" DESC, "AgentId"
                LIMIT {pageSize} OFFSET {checked(page * pageSize)}
            ), sensor_rows AS (
                SELECT s."ActiveOccurrenceId" AS "OccurrenceId", p."Name",
                    COALESCE((s."StateJson" -> 'Occurrence' -> 'PinnedRule' ->> 'Severity')::int, 0) AS "Severity"
                FROM visible_series s JOIN visible_sensors p ON p."SensorId"=s."RuleId"
                WHERE s."IsSensor" AND s."ActiveOccurrenceId" IS NOT NULL
                ORDER BY "Severity" DESC, "OccurrenceId" LIMIT 6
            )
            SELECT count(*) FILTER (WHERE "ActiveOccurrenceId" IS NOT NULL) AS "ActiveOccurrences",
                (SELECT count(*) FROM rollup WHERE "FiringOccurrences" > 0) AS "FiringClients",
                (SELECT count(*) FROM rollup) AS "AlertingClients",
                count(*) FILTER (WHERE "Phase"={(short)MonitoringPhase.Pending}) AS "PendingSeries",
                count(*) FILTER (WHERE "EvidenceQuality"={(short)MonitoringEvidenceQuality.Unknown}) AS "UnknownSeries",
                count(*) FILTER (WHERE "ActiveOccurrenceId" IS NOT NULL AND "Suppressed") AS "SuppressedOccurrences",
                COALESCE((SELECT jsonb_agg(to_jsonb(p) ORDER BY "HighestSeverity" DESC, "ActiveOccurrences" DESC, "AgentId") FROM page_rows p), '[]'::jsonb)::text AS "Clients",
                COALESCE((SELECT jsonb_agg(to_jsonb(p) ORDER BY "Severity" DESC, "OccurrenceId") FROM sensor_rows p), '[]'::jsonb)::text AS "Sensors"
            FROM visible_series
            """).SingleAsync(ct);

    public static DashboardAlertClientCounts[] ClientRows(DashboardAlertCounts counts) =>
        JsonSerializer.Deserialize<DashboardAlertClientCounts[]>(counts.Clients) ?? [];

    public static OperationsSensorAlertDto[] SensorRows(DashboardAlertCounts counts) =>
        JsonSerializer.Deserialize<OperationsSensorAlertDto[]>(counts.Sensors) ?? [];
}

internal sealed class DashboardPresenceCounts
{
    public long OnlineClients { get; set; }
    public long TotalClients { get; set; }
}

internal sealed class DashboardAlertCounts
{
    public long FiringClients { get; set; }
    public long ActiveOccurrences { get; set; }
    public long AlertingClients { get; set; }
    public long PendingSeries { get; set; }
    public long UnknownSeries { get; set; }
    public long SuppressedOccurrences { get; set; }
    public string Clients { get; set; } = "[]";
    public string Sensors { get; set; } = "[]";
}

internal sealed record DashboardAlertClientCounts(Guid AgentId, int HighestSeverity, long ActiveOccurrences,
    long AcknowledgedOccurrences, long FiringOccurrences, long UnknownOccurrences, long SuppressedOccurrences);
