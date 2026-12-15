using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Monitoring;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class SensorStore
{
    public async Task<SensorListPage> ListAsync(int tenantId, SensorListQuery request, CancellationToken ct,
        Guid[]? authorizedSensors = null, Guid[]? authorizedClients = null, Guid[]? historySensors = null)
    {
        RequireTenant(tenantId);
        if (request.Offset is < 0 or > SensorLimits.MaximumSensorsPerTenant ||
            request.PageSize is < 1 or > SensorLimits.MaximumListSize ||
            request.Search?.Length > 128 || request.Tag?.Length > 40 || !Enum.IsDefined(request.Sort) ||
            request.Kind is { } kind && !Enum.IsDefined(kind) ||
            request.State is { } state && !Enum.IsDefined(state) ||
            request.Source is { } source && !Enum.IsDefined(source))
            throw new SensorValidationException("sensor_invalid_query");

        var query = ListRows(tenantId);
        if (authorizedSensors is not null) query = query.Where(row => authorizedSensors.Contains(row.SensorId));
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var pattern = "%" + EscapeLike(request.Search.Trim()) + "%";
            query = query.Where(row => EF.Functions.ILike(row.Name, pattern, "\\") ||
                EF.Functions.ILike(row.TargetLabel, pattern, "\\"));
        }
        if (request.Kind is { } selectedKind) query = query.Where(row => row.Kind == selectedKind);
        if (request.State is { } selectedState) query = query.Where(row => row.State == selectedState);
        if (request.Source is { } selectedSource) query = query.Where(row => row.SourceKind == selectedSource);
        if (!string.IsNullOrWhiteSpace(request.Tag)) query = query.Where(row => row.Tags.Contains(request.Tag));
        var total = await query.CountAsync(ct).ConfigureAwait(false);
        var ordered = (request.Sort, request.Descending) switch
        {
            (SensorSort.Name, true) => query.OrderByDescending(row => row.Name),
            (SensorSort.Kind, false) => query.OrderBy(row => row.Kind),
            (SensorSort.Kind, true) => query.OrderByDescending(row => row.Kind),
            (SensorSort.State, false) => query.OrderBy(row => row.State),
            (SensorSort.State, true) => query.OrderByDescending(row => row.State),
            (SensorSort.LastPoll, false) => query.OrderBy(row => row.LastPollUtc),
            (SensorSort.LastPoll, true) => query.OrderByDescending(row => row.LastPollUtc),
            _ => query.OrderBy(row => row.Name)
        };
        var rows = await ordered.ThenBy(row => row.SensorId).Skip(request.Offset).Take(request.PageSize)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var ids = rows.Select(row => row.SensorId).ToArray();
        if (historySensors is not null) ids = ids.Intersect(historySensors).ToArray();
        var coverage = await CoverageAsync(tenantId, ids, timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
        var agents = rows.Select(row => row.AgentId).OfType<Guid>().Distinct().ToArray();
        if (authorizedClients is not null) agents = agents.Intersect(authorizedClients).ToArray();
        var names = await db.Agents.AsNoTracking().Where(row => row.TenantId == tenantId && agents.Contains(row.Id))
            .ToDictionaryAsync(row => row.Id, row => row.FriendlyName ?? row.Name, ct).ConfigureAwait(false);
        var items = rows.Select(row =>
        {
            var samples = coverage.GetValueOrDefault(row.SensorId);
            return new SensorListItem(row.SensorId, row.Revision, row.Name, row.Kind,
                new(row.SourceKind, row.AgentId is { } sourceId && agents.Contains(sourceId) ? sourceId : null),
                row.TargetLabel, row.State, row.Tags.ToImmutableArray(), row.LastPollUtc,
                ReadResult(row.ResultJson), row.NextSlotUtc, row.LastKnownOutcome, row.LastKnownAtUtc,
                row.AgentId is { } agent ? names.GetValueOrDefault(agent) : null,
                samples is { Known: > 0 } ? samples.Up * 100d / samples.Known : null)
            {
                Coverage24Hours = samples is { Expected: > 0 } ? samples.Known * 100d / samples.Expected : null,
                MonitoringFault = samples?.Revision == row.Revision && row.State != SensorState.Paused
                    ? SensorResultValidation.MonitoringFault(ReadResult(samples.ResultJson)) : null
            };
        }).ToArray();
        return new(items, total, request.Offset, request.PageSize);
    }

    private sealed record ScheduleCoverage(Guid SensorId, long Up, long Known, long Expected, long? Revision, string? ResultJson);

    // Match AvailabilityAsync's half-open window. A manual poll must not hide a blocked schedule.
    private Task<Dictionary<Guid, ScheduleCoverage>> CoverageAsync(int tenantId, Guid[] ids, DateTimeOffset until, CancellationToken ct)
    {
        var from = until.AddHours(-24);
        return db.Database.SqlQuery<ScheduleCoverage>($"""
            SELECT selected.id AS "SensorId", observed.up AS "Up", observed.known AS "Known",
                observed.total + gaps.skipped AS "Expected", latest."DefinitionRevision" AS "Revision", latest."ResultJson"
            FROM unnest({ids}) selected(id)
            CROSS JOIN LATERAL (
                SELECT count(*) AS total, count(*) FILTER (WHERE "Outcome" = 1) AS up,
                    count(*) FILTER (WHERE "Outcome" IN (1, 2)) AS known
                FROM "SensorPolls"
                WHERE "TenantId" = {tenantId} AND "SensorId" = selected.id AND "Trigger" = 0
                    AND "SlotUtc" >= {from} AND "SlotUtc" < {until} AND "CompletedAtUtc" IS NOT NULL
            ) AS observed
            CROSS JOIN LATERAL (
                SELECT coalesce(sum(greatest(0,
                    floor(extract(epoch FROM (least("LastSlotUtc", {until} - interval '1 microsecond') - "FirstSlotUtc")) / "IntervalSeconds")
                    - ceil(extract(epoch FROM (greatest("FirstSlotUtc", {from}) - "FirstSlotUtc")) / "IntervalSeconds") + 1)), 0)::bigint AS skipped
                FROM "SensorScheduleGaps" WHERE "TenantId" = {tenantId} AND "SensorId" = selected.id
                    AND "LastSlotUtc" >= {from} AND "FirstSlotUtc" < {until}
            ) AS gaps
            LEFT JOIN LATERAL (
                SELECT "DefinitionRevision", "ResultJson" FROM "SensorPolls"
                WHERE "TenantId" = {tenantId} AND "SensorId" = selected.id AND "Trigger" = 0
                    AND "SlotUtc" >= {from} AND "SlotUtc" < {until} AND "CompletedAtUtc" IS NOT NULL
                ORDER BY "SlotUtc" DESC, "Ordinal" DESC LIMIT 1
            ) AS latest ON true
            """).ToDictionaryAsync(row => row.SensorId, ct);
    }

    public async Task<SensorStateCount[]> CountStatesAsync(int tenantId, CancellationToken ct, Guid[]? authorizedSensors = null)
    {
        RequireTenant(tenantId);
        var query = ListRows(tenantId);
        if (authorizedSensors is not null) query = query.Where(row => authorizedSensors.Contains(row.SensorId));
        return await query.GroupBy(row => row.State)
            .Select(group => new SensorStateCount(group.Key, group.Count())).ToArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<SensorAlertLink[]> ActiveAlertsAsync(int tenantId, Guid sensorId, bool includeFlow, CancellationToken ct)
    {
        await GetRecordAsync(tenantId, sensorId, false, ct).ConfigureAwait(false);
        var rows = await db.MonitoringSeries.AsNoTracking().Where(row => row.TenantId == tenantId && row.RuleId == sensorId &&
            row.ResourceKey.StartsWith(SensorMonitoringRule.ResourcePrefix) && row.ActiveOccurrenceId != null)
            .OrderBy(row => row.ResourceKey).Select(row => new { row.ActiveOccurrenceId, row.ResourceKey, row.StateJson })
            .Take(8).ToArrayAsync(ct).ConfigureAwait(false);
        var alerts = new List<SensorAlertLink>(rows.Length);
        foreach (var row in rows)
        {
            var state = JsonSerializer.Deserialize<MonitoringSeriesState>(row.StateJson);
            if (state is not { Occurrence: { EndedAtUtc: null } occurrence } || occurrence.OccurrenceId != row.ActiveOccurrenceId ||
                occurrence.PinnedRule.Sensor is not { } sensor || state.Series.TenantId != tenantId || state.Series.RuleId != sensorId ||
                state.Series.ResourceKey != row.ResourceKey || !SensorMonitoringRule.Matches(state.Series, occurrence.PinnedRule))
                continue;

            var outcome = includeFlow ? occurrence.FlowOutcome : null;
            var receipt = outcome is { Outcome: MonitoringFlowOutcomeKind.Succeeded or MonitoringFlowOutcomeKind.PartiallySucceeded,
                Receipt: { } confirmed } && MonitoringContractValidator.TryValidateIncidentReceipt(confirmed, out _) ? confirmed : null;
            alerts.Add(new(occurrence.OccurrenceId, sensor.Condition.Name, state.Phase, outcome?.FlowRunId, receipt?.IncidentUrl)
            {
                ConditionId = sensor.Condition.ConditionId,
                TrackingNumber = receipt?.TrackingNumber
            });
        }
        return alerts.ToArray();
    }

    public async Task<SensorHistoryPage> HistoryAsync(int tenantId, Guid sensorId, DateTimeOffset fromUtc,
        DateTimeOffset toExclusiveUtc, long? beforeOrdinal, int limit, CancellationToken ct)
    {
        RequireHistoryRange(fromUtc, toExclusiveUtc);
        if (limit is < 1 or > SensorLimits.MaximumHistorySize || beforeOrdinal <= 0)
            throw new SensorValidationException("sensor_invalid_history_page");
        await GetRecordAsync(tenantId, sensorId, false, ct).ConfigureAwait(false);
        var query = HistoryRows(tenantId, sensorId, fromUtc.ToUniversalTime(), toExclusiveUtc.ToUniversalTime());
        if (beforeOrdinal is { } before) query = query.Where(row => row.Ordinal < before);
        var rows = await query.OrderByDescending(row => row.Ordinal).Take(limit + 1).ToArrayAsync(ct).ConfigureAwait(false);
        return new(rows.Take(limit).Select(ToSample).ToArray(), rows.Length > limit ? rows[limit - 1].Ordinal : null);
    }

    public async Task<SensorAvailabilityPoint[]> AvailabilityAsync(int tenantId, Guid sensorId, DateTimeOffset fromUtc,
        DateTimeOffset toExclusiveUtc, int points, CancellationToken ct)
    {
        RequireHistoryRange(fromUtc, toExclusiveUtc);
        if (points is < 1 or > 120) throw new SensorValidationException("sensor_invalid_point_budget");
        await GetRecordAsync(tenantId, sensorId, false, ct).ConfigureAwait(false);
        var from = fromUtc.ToUniversalTime();
        var until = toExclusiveUtc.ToUniversalTime();
        var bin = TimeSpan.FromSeconds(Math.Ceiling((until - from).TotalSeconds / points));
        return await db.Database.SqlQuery<SensorAvailabilityPoint>($"""
            WITH bins AS (
              SELECT {from} + point * {bin} AS "FromUtc",
                least({until}, {from} + (point + 1) * {bin}) AS "ToExclusiveUtc"
              FROM generate_series(0, {points - 1}) AS point
              WHERE {from} + point * {bin} < {until}
            )
            SELECT bins."FromUtc", bins."ToExclusiveUtc", observed.total + gaps.skipped AS "Expected",
              observed.up AS "Up", observed.down AS "Down", durations.p50 AS "P50Milliseconds", durations.p95 AS "P95Milliseconds",
              durations.samples AS "DurationSampleCount", durations.latest AS "LatestDurationMilliseconds",
              gaps.skipped AS "CompressedGapCount"
            FROM bins
            CROSS JOIN LATERAL (
              SELECT count(*) AS total, count(*) FILTER (WHERE "Outcome" = 1) AS up,
                count(*) FILTER (WHERE "Outcome" = 2) AS down
              FROM "SensorPolls" WHERE "TenantId" = {tenantId} AND "SensorId" = {sensorId} AND "Trigger" = 0
                AND "SlotUtc" >= bins."FromUtc" AND "SlotUtc" < bins."ToExclusiveUtc" AND "CompletedAtUtc" IS NOT NULL
            ) AS observed
            CROSS JOIN LATERAL (
              WITH eligible AS (
                SELECT "TotalMilliseconds", "SlotUtc", "Ordinal"
                FROM "SensorPolls" WHERE "TenantId" = {tenantId} AND "SensorId" = {sensorId} AND "Trigger" = 0
                  AND "SlotUtc" >= bins."FromUtc" AND "SlotUtc" < bins."ToExclusiveUtc" AND "CompletedAtUtc" IS NOT NULL
                  AND "Outcome" = 1 AND "TotalMilliseconds" BETWEEN 0 AND {SensorLimits.MaximumRecordedDurationMilliseconds}
              )
              SELECT count(*) AS samples,
                percentile_cont(0.5) WITHIN GROUP (ORDER BY "TotalMilliseconds") AS p50,
                percentile_cont(0.95) WITHIN GROUP (ORDER BY "TotalMilliseconds") AS p95,
                (SELECT "TotalMilliseconds" FROM eligible ORDER BY "SlotUtc" DESC, "Ordinal" DESC LIMIT 1) AS latest
              FROM eligible
            ) AS durations
            CROSS JOIN LATERAL (
              SELECT coalesce(sum(greatest(0,
                  floor(extract(epoch FROM (least("LastSlotUtc", bins."ToExclusiveUtc" - interval '1 microsecond') - "FirstSlotUtc")) / "IntervalSeconds")
                  - ceil(extract(epoch FROM (greatest("FirstSlotUtc", bins."FromUtc") - "FirstSlotUtc")) / "IntervalSeconds") + 1)), 0)::bigint AS skipped
              FROM "SensorScheduleGaps" WHERE "TenantId" = {tenantId} AND "SensorId" = {sensorId}
                AND "LastSlotUtc" >= bins."FromUtc" AND "FirstSlotUtc" < bins."ToExclusiveUtc"
            ) AS gaps
            ORDER BY bins."FromUtc"
            """).ToArrayAsync(ct).ConfigureAwait(false);
    }

    private IQueryable<SensorPollRecord> HistoryRows(int tenantId, Guid sensorId, DateTimeOffset fromUtc,
        DateTimeOffset toExclusiveUtc) => db.SensorPolls.AsNoTracking().Where(row => row.TenantId == tenantId &&
            row.SensorId == sensorId && row.SlotUtc >= fromUtc && row.SlotUtc < toExclusiveUtc && row.CompletedAtUtc != null);

    private static SensorSample ToSample(SensorPollRecord row) => new(row.PollId, row.DefinitionRevision,
        new(row.SourceKind, row.AgentId), row.Trigger, row.SlotUtc, row.ObservedAtUtc!.Value,
        row.CompletedAtUtc!.Value, ReadResult(row.ResultJson) ?? throw new InvalidDataException("sensor_sample_empty"));

    private static void RequireHistoryRange(DateTimeOffset fromUtc, DateTimeOffset toExclusiveUtc)
    {
        if (fromUtc >= toExclusiveUtc || toExclusiveUtc - fromUtc > TimeSpan.FromDays(SensorLimits.RawRetentionDays))
            throw new SensorValidationException("sensor_invalid_history_range");
    }

    private IQueryable<ListRow> ListRows(int tenantId)
    {
        var now = timeProvider.GetUtcNow();
        return from sensor in ActiveDefinitions(tenantId).AsNoTracking()
            join current in db.SensorLatest.AsNoTracking() on
                new { sensor.TenantId, sensor.SensorId, DefinitionRevision = sensor.Revision }
                equals new { current.TenantId, current.SensorId, current.DefinitionRevision } into results
            from latest in results.DefaultIfEmpty()
            select new ListRow
            {
                SensorId = sensor.SensorId, Revision = sensor.Revision, Name = sensor.Name, Kind = sensor.Kind,
                SourceKind = sensor.SourceKind, AgentId = sensor.AgentId, TargetLabel = sensor.TargetLabel, Tags = sensor.Tags,
                State = !sensor.Enabled ? SensorState.Paused :
                    latest == null || latest.FreshUntilUtc < now ? SensorState.Unknown :
                    latest.Outcome == SensorOutcome.Up ?
                        (db.MonitoringSeries.Any(series => series.TenantId == tenantId && series.RuleId == sensor.SensorId &&
                            series.ResourceKey.StartsWith(SensorMonitoringRule.ResourcePrefix) &&
                            (series.ActiveOccurrenceId != null || series.Phase == MonitoringPhase.Pending))
                            ? SensorState.Degraded : SensorState.Up) :
                    latest.Outcome == SensorOutcome.Down ? SensorState.Down : SensorState.Unknown,
                LastPollUtc = latest == null ? null : latest.ReceivedAtUtc,
                ResultJson = latest == null ? null : latest.ResultJson,
                NextSlotUtc = sensor.NextSlotUtc,
                LastKnownOutcome = latest == null ? null : latest.LastKnownOutcome,
                LastKnownAtUtc = latest == null ? null : latest.LastKnownAtUtc
            };
    }

    private static string EscapeLike(string input) => input.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private sealed class ListRow
    {
        public Guid SensorId { get; init; }
        public long Revision { get; init; }
        public required string Name { get; init; }
        public SensorKind Kind { get; init; }
        public SensorSourceKind SourceKind { get; init; }
        public Guid? AgentId { get; init; }
        public required string TargetLabel { get; init; }
        public required string[] Tags { get; init; }
        public SensorState State { get; init; }
        public DateTimeOffset? LastPollUtc { get; init; }
        public string? ResultJson { get; init; }
        public DateTimeOffset? NextSlotUtc { get; init; }
        public SensorOutcome? LastKnownOutcome { get; init; }
        public DateTimeOffset? LastKnownAtUtc { get; init; }
    }
}
