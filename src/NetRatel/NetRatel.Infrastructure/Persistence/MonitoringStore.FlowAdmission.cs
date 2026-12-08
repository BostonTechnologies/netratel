using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Flows;
using NetRatel.Infrastructure.Flows;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Presence;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class MonitoringStore
{
    /// <summary>Locks current Monitoring authority in the Flow caller's own transaction before its run/action mutation.</summary>
    public static async Task<FlowDispatchDecision> LockAndAdmitFlowAsync(OrchestratorDbContext db, FlowEventEnvelope input,
        Guid expectedRunId, TimeProvider clock, CancellationToken ct) =>
        await LockAndAdmitFlowCoreAsync(db, input, expectedRunId, clock, false, ct).ConfigureAwait(false);

    /// <summary>A durable local AI admission may outlive completion of its Flow outbox; monitoring state is still current.</summary>
    internal static Task<FlowDispatchDecision> LockAndAdmitInvestigationAsync(OrchestratorDbContext db, FlowEventEnvelope input,
        Guid expectedRunId, TimeProvider clock, CancellationToken ct) =>
        LockAndAdmitFlowCoreAsync(db, input, expectedRunId, clock, true, ct);

    private static async Task<FlowDispatchDecision> LockAndAdmitFlowCoreAsync(OrchestratorDbContext db, FlowEventEnvelope input,
        Guid expectedRunId, TimeProvider clock, bool admittedInvestigation, CancellationToken ct)
    {
        if (!FlowContractValidation.ValidEnvelope(input) || expectedRunId == Guid.Empty ||
            !db.Database.IsNpgsql() || db.Database.CurrentTransaction is null) return new(false, "monitoring-admission-invalid");
        await FlowTenantTransactionLock.AcquireAsync(db, input.TenantId, ct).ConfigureAwait(false);
        var key = $"monitoring:v1:{input.TenantId}:{input.OccurrenceId:D}:{input.EventId:D}:{input.FlowVersionId:D}";
        var candidate = await db.MonitoringFlowOutbox.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == input.TenantId &&
            row.StableFlowDispatchKey == key && row.EventId == input.EventId && row.OccurrenceId == input.OccurrenceId, ct).ConfigureAwait(false);
        if (candidate is null || Deserialize<MonitoringOutboxIntent>(candidate.IntentJson) is not { } intent ||
            MonitoringCanonicalFlowEvent.Create(intent) != input) return new(false, "monitoring-intent-mismatch");
        var configRow = await LockFlowAdmissionConfigurationSnapshotAsync(db, input.TenantId, ct).ConfigureAwait(false);
        var offline = MonitoringOfflinePresentation.IsSeries(intent.Series);
        var synthetic = intent.Series.Sensor is not null;
        var admitted = !offline && !synthetic && intent.EvidenceAdmission is not null;
        var client = new ClientKey(input.TenantId, intent.Series.AgentId);
        OwnerKey? ownerKey = null;
        MonitoringEvidenceFence? fence = null;
        if (!offline && !synthetic && !admitted)
        {
            var observed = await db.MonitoringEvidenceStreams.AsNoTracking().SingleOrDefaultAsync(row =>
                row.TenantId == client.TenantId && row.AgentId == client.AgentId, ct).ConfigureAwait(false);
            if (observed is not { Active: true, CommittedRegistrationOrdinal: > 0 }) return new(false, "monitoring-evidence-unavailable");
            ownerKey = new OwnerKey(client, observed.ConnectionId, observed.ConnectionEpoch);
            if (await ClientConnectionEpochStore.LockEffectiveOwnerSnapshotAsync(db, ownerKey.Value, clock, ct).ConfigureAwait(false) is null)
                return new(false, "monitoring-owner-unavailable");
            var evidence = await LockFlowAdmissionEvidenceSnapshotAsync(db, client, ct).ConfigureAwait(false);
            fence = new MonitoringEvidenceFence(client, observed.ConnectionId, observed.ConnectionEpoch, observed.EvidenceStreamId,
                observed.CommittedRegistrationOrdinal);
            if (evidence is not { Active: true } || !MatchesFence(evidence, fence)) return new(false, "monitoring-evidence-changed");
        }
        var series = await LockFlowAdmissionSeriesSnapshotAsync(db, intent.Series, ct).ConfigureAwait(false);
        var outbox = (await db.MonitoringFlowOutbox.FromSqlInterpolated($"""
            SELECT * FROM "MonitoringFlowOutbox" WHERE "TenantId"={input.TenantId} AND "OutboxId"={candidate.OutboxId} FOR UPDATE
            """).AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
        if (outbox is null || outbox.EventId != input.EventId || outbox.OccurrenceId != input.OccurrenceId ||
            outbox.StableFlowDispatchKey != key || outbox.IntentJson != candidate.IntentJson ||
            outbox.FlowRunId is { } knownRun && knownRun != expectedRunId ||
            !(outbox.Status is MonitoringOutboxStatus.Pending or MonitoringOutboxStatus.Leased ||
                admittedInvestigation && outbox.Status == MonitoringOutboxStatus.Completed))
            return new(false, "monitoring-outbox-changed");
        // This is a nonlocking identity read. The caller next locks this exact run using its existing lease boundary.
        var run = await db.FlowRuns.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == input.TenantId && row.Id == expectedRunId, ct).ConfigureAwait(false);
        if (run is null || run.EventId != input.EventId || run.OccurrenceId != input.OccurrenceId || run.FlowVersionId != input.FlowVersionId ||
            JsonSerializer.Deserialize<FlowEventEnvelope>(run.EventJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)) != input ||
            run.EventFingerprint != FlowContractValidation.Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input, new JsonSerializerOptions(JsonSerializerDefaults.Web)))))
            return new(false, "monitoring-run-mismatch");
        if (!offline && !synthetic && !await db.Agents.AsNoTracking().AnyAsync(agent => agent.TenantId == client.TenantId && agent.Id == client.AgentId &&
            agent.IsEnabled && agent.Status == AgentStatus.Active && agent.RevokedAtUtc == null && agent.DeletedAtUtc == null && agent.SupersededAtUtc == null, ct).ConfigureAwait(false))
            return new(false, "monitoring-target-unavailable");
        var configuration = await ReadFlowAdmissionConfigurationAsync(db, input.TenantId, configRow.Revision, clock, ct).ConfigureAwait(false);
        var rule = synthetic ? await ReadSensorRuleAsync(db, intent.Series, ct).ConfigureAwait(false) :
            configuration.Rules.SingleOrDefault(item => item.TenantId == input.TenantId && item.RuleId == intent.Series.RuleId);
        if (rule is null || !(synthetic ? rule.Enabled : offline ? rule.Enabled && rule.AlertIfOffline : Applicable(rule, client.AgentId, configuration, [client.AgentId])))
            return new(false, "monitoring-target-removed");
        if (!await (from version in db.FlowVersions.AsNoTracking()
            join definition in db.FlowDefinitions.AsNoTracking() on new { version.TenantId, Id = version.FlowId } equals new { definition.TenantId, definition.Id }
            where version.TenantId == input.TenantId && version.Id == input.FlowVersionId && definition.DeletedAtUtc == null && definition.Enabled
            select version.Id).AnyAsync(ct).ConfigureAwait(false)) return new(false, "monitoring-published-flow-unavailable");
        var state = series is null ? null : ReadState(series);
        if (intent.Series.Sensor is { } sensor)
        {
            var sensorNow = await EvidenceNowAsync(db, clock, ct).ConfigureAwait(false);
            return state is not null && new MonitoringSeriesEvaluator(new AdmissionClock(sensorNow)).CanDispatch(
                state, rule, intent, sensor.SensorId, configuration.Bypasses, configuration.Groups)
                ? new(true, "monitoring-dispatch-admitted") : new(false, "sensor-evidence-or-occurrence-unavailable");
        }
        if (offline)
        {
            if (state is null || !await CanDispatchOfflineAsync(db, state, rule, intent, configuration, clock, ct).ConfigureAwait(false))
                return new(false, "monitoring-offline-occurrence-unavailable");
            return new(true, "monitoring-dispatch-admitted");
        }
        if (admitted)
        {
            var occurrence = await ReadAdmittedOccurrenceAsync(db, state, intent, ct).ConfigureAwait(false);
            var admittedNow = await EvidenceNowAsync(db, clock, ct).ConfigureAwait(false);
            return new MonitoringSeriesEvaluator(new AdmissionClock(admittedNow)).CanDispatchAdmitted(
                occurrence, rule, intent, configuration.Bypasses, configuration.Groups)
                ? new(true, "monitoring-dispatch-admitted") : new(false, "monitoring-admitted-occurrence-unavailable");
        }
        var currentOwner = await ClientConnectionEpochStore.LockEffectiveOwnerSnapshotAsync(db, ownerKey!.Value, clock, ct).ConfigureAwait(false);
        if (currentOwner is null) return new(false, "monitoring-owner-expired");
        var now = await EvidenceNowAsync(db, clock, ct).ConfigureAwait(false);
        if (state is null || state.Cursor?.ConnectionEpoch != ownerKey.Value.Epoch ||
            !new MonitoringSeriesEvaluator(new AdmissionClock(now)).CanDispatch(state, rule, intent, fence!.EvidenceStreamId,
                configuration.Bypasses, configuration.Groups)) return new(false, "monitoring-evidence-or-occurrence-unavailable");
        ct.ThrowIfCancellationRequested();
        return new(true, "monitoring-dispatch-admitted");
    }

    private static async Task<MonitoringOccurrenceDto?> ReadAdmittedOccurrenceAsync(OrchestratorDbContext db,
        MonitoringSeriesState? current, MonitoringOutboxIntent intent, CancellationToken ct)
    {
        if (current?.Occurrence is { } occurrence && occurrence.OccurrenceId == intent.OccurrenceId) return occurrence;
        var key = intent.Series;
        var history = await db.MonitoringOccurrences.AsNoTracking().Where(row => row.TenantId == key.TenantId &&
            row.RuleId == key.RuleId && row.AgentId == key.AgentId && row.ResourceKey == key.ResourceKey && row.OccurrenceId == intent.OccurrenceId &&
            row.RaisedEventId == intent.EventId).Select(row => row.OccurrenceJson).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return history is null ? null : Deserialize<MonitoringOccurrenceDto>(history);
    }

    // A Flow worker reuses its scoped context before and after awaited preparation.
    // SQL row locks do not refresh an entity already in EF's identity map: a tracked
    // FOR UPDATE query can otherwise return pre-clear StateJson after Clear commits.
    // Admission reads fresh persisted snapshots under the same locks without changing
    // the tracked helpers used by Monitoring mutations or detaching caller-owned state.
    private static async Task<MonitoringTenantConfigurationRecord> LockFlowAdmissionConfigurationSnapshotAsync(
        OrchestratorDbContext db, int tenant, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""INSERT INTO "MonitoringTenantConfigurations" ("TenantId", "Revision") VALUES ({tenant}, 0) ON CONFLICT ("TenantId") DO NOTHING""", ct).ConfigureAwait(false);
        var rows = await db.MonitoringTenantConfigurations.FromSqlInterpolated($"""
            SELECT * FROM "MonitoringTenantConfigurations" WHERE "TenantId"={tenant} FOR SHARE
            """).AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return rows.Single();
    }

    private static async Task<MonitoringEvidenceStreamRecord?> LockFlowAdmissionEvidenceSnapshotAsync(
        OrchestratorDbContext db, ClientKey client, CancellationToken ct) =>
        (await db.MonitoringEvidenceStreams.FromSqlInterpolated($"""
            SELECT * FROM "MonitoringEvidenceStreams" WHERE "TenantId"={client.TenantId} AND "AgentId"={client.AgentId} FOR SHARE
            """).AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();

    private static async Task<MonitoringSeriesRecord?> LockFlowAdmissionSeriesSnapshotAsync(
        OrchestratorDbContext db, MonitoringSeriesKey key, CancellationToken ct) =>
        (await db.MonitoringSeries.FromSqlInterpolated($"""
            SELECT * FROM "MonitoringSeries" WHERE "TenantId"={key.TenantId} AND "RuleId"={key.RuleId}
                AND "AgentId"={key.AgentId} AND "ResourceKey"={key.ResourceKey} FOR UPDATE
            """).AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();

    private static async Task<MonitoringConfigurationSnapshot> ReadFlowAdmissionConfigurationAsync(OrchestratorDbContext db,
        int tenant, ulong revision, TimeProvider clock, CancellationToken ct)
    {
        var rules = await db.MonitoringRules.AsNoTracking().Where(row => row.TenantId == tenant).OrderBy(row => row.RuleId)
            .Take(MonitoringLimits.MaximumRulesPerTenant + 1).Select(row => row.DefinitionJson).ToListAsync(ct).ConfigureAwait(false);
        var groups = await db.MonitoringGroups.AsNoTracking().Where(row => row.TenantId == tenant).OrderBy(row => row.GroupId)
            .Take(MonitoringLimits.MaximumGroupsPerTenant + 1).Select(row => row.DefinitionJson).ToListAsync(ct).ConfigureAwait(false);
        var bypasses = await db.MonitoringBypasses.AsNoTracking().Where(row => row.TenantId == tenant).OrderBy(row => row.BypassId)
            .Take(MonitoringLimits.MaximumBypassesPerEvaluation + 1).Select(row => row.DefinitionJson).ToListAsync(ct).ConfigureAwait(false);
        if (rules.Count > MonitoringLimits.MaximumRulesPerTenant || groups.Count > MonitoringLimits.MaximumGroupsPerTenant ||
            bypasses.Count > MonitoringLimits.MaximumBypassesPerEvaluation) throw new InvalidOperationException("configuration_capacity_exceeded");
        var config = new MonitoringConfigurationSnapshot(tenant, revision, rules.Select(Deserialize<MonitoringRuleDto>).ToImmutableArray(),
            groups.Select(Deserialize<MonitoringGroupDto>).ToImmutableArray(), bypasses.Select(Deserialize<MonitoringBypassDto>).ToImmutableArray(), clock.GetUtcNow());
        RequireConfigurationSize(config);
        return config;
    }

    private sealed class AdmissionClock(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }
}
