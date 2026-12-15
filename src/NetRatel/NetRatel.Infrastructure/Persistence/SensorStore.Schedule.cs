using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.Infrastructure.Persistence;

public sealed record SensorPollBudget(int Global, int PerTenant, int PerTarget, int ServerSlots, int BatchSize);

public sealed record SensorPollLease(int TenantId, Guid SensorId, Guid PollId, long Revision, Guid LeaseId,
    long? ClientEpoch, DateTimeOffset SlotUtc, DateTimeOffset DeadlineUtc, SensorSource Source, Guid? ClientConnectionId = null);

public sealed partial class SensorStore
{
    private const int AdmissionGraceSeconds = 4;
    private static readonly Guid UnassignedLease = Guid.Empty;

    public async Task<SensorPollLease[]> AdmitDueAsync(SensorPollBudget budget, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        var ownsAdmission = await db.Database.SqlQuery<bool>(
            $"""SELECT pg_try_advisory_xact_lock({TenantMutationLock}, 0) AS "Value" """).FirstAsync(ct).ConfigureAwait(false);
        if (!ownsAdmission) return [];
        await ExpireAsync(now, budget.BatchSize * 2, ct).ConfigureAwait(false);

        var active = await db.SensorPolls.AsNoTracking().Where(row => row.CompletedAtUtc == null)
            .Select(row => new { row.TenantId, row.TargetLabel }).ToListAsync(ct).ConfigureAwait(false);
        var server = new List<SensorPollLease>();
        if (active.Count < budget.Global)
        {
            var candidates = await DueAsync(now, budget, ct).ConfigureAwait(false);
            var admitted = 0;
            foreach (var sensor in candidates)
            {
                if (!sensor.Enabled || sensor.RetiredAtUtc is not null) continue;
                var settings = Settings(sensor);
                if (!MovePastMissedSlots(sensor, settings, now) && sensor.ManualRequestedAtUtc is null)
                    continue;
                if (admitted == budget.BatchSize || active.Count >= budget.Global ||
                    sensor.SourceKind == SensorSourceKind.Server && server.Count >= budget.ServerSlots ||
                    active.Count(poll => poll.TenantId == sensor.TenantId) >= budget.PerTenant ||
                    active.Count(poll => poll.TargetLabel == sensor.TargetLabel) >= budget.PerTarget)
                    continue;
                var row = Admit(sensor, settings, now);
                active.Add(new { row.TenantId, row.TargetLabel });
                admitted++;
                if (sensor.SourceKind == SensorSourceKind.Server) server.Add(Lease(row));
            }
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return server.ToArray();
    }

    public async Task<bool> RequestRunAsync(int tenantId, Guid sensorId, long expectedRevision, SensorAuthority actor,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var sensor = await LockSensorAsync(tenantId, sensorId, ct).ConfigureAwait(false);
        if (sensor is null || sensor.RetiredAtUtc is not null) throw NotFound();
        RequireRevision(sensor.Revision, expectedRevision);
        if (!sensor.Enabled) throw new SensorValidationException("sensor_paused");
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        if (sensor.ManualRequestedAtUtc is not null || sensor.LastManualAtUtc > now.AddSeconds(-SensorLimits.MinimumIntervalSeconds) ||
            await OpenPolls(tenantId, sensorId).AnyAsync(ct).ConfigureAwait(false))
            return false;
        sensor.ManualRequestedAtUtc = sensor.LastManualAtUtc = now;
        Audit(tenantId, sensorId, sensor.Revision, "sensor.run", actor, now);
        await SaveAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<SensorPollLease?> TakeClientPollAsync(int tenantId, Guid agentId, long epoch, Guid connectionId,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        if (!await HoldClientOwnerAsync(tenantId, agentId, epoch, connectionId, now, exclusive: true, ct).ConfigureAwait(false))
            return null;
        if (await db.SensorPolls.AnyAsync(poll => poll.TenantId == tenantId && poll.AgentId == agentId &&
            poll.CompletedAtUtc == null && poll.LeaseId != UnassignedLease && poll.DeadlineUtc > now, ct).ConfigureAwait(false))
            return null;
        var definitions = await db.Sensors.FromSqlInterpolated($"""
            SELECT sensor.* FROM "Sensors" AS sensor
            WHERE sensor."Enabled" AND sensor."RetiredAtUtc" IS NULL AND sensor."TenantId" = {tenantId}
              AND sensor."AgentId" = {agentId}
              AND EXISTS (SELECT 1 FROM "SensorPolls" AS poll
                WHERE poll."TenantId" = sensor."TenantId" AND poll."SensorId" = sensor."SensorId"
                  AND poll."DefinitionRevision" = sensor."Revision" AND poll."CompletedAtUtc" IS NULL
                  AND poll."LeaseId" = {UnassignedLease} AND poll."DeadlineUtc" > {now})
            ORDER BY sensor."NextSlotUtc", sensor."SensorId" LIMIT 1 FOR UPDATE OF sensor SKIP LOCKED
            """).AsTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var sensor = definitions.SingleOrDefault();
        if (sensor is null) return null;
        var poll = await OpenPolls(tenantId, sensor.SensorId).AsTracking().SingleAsync(ct).ConfigureAwait(false);
        poll.LeaseId = Guid.NewGuid();
        poll.ClientConnectionEpoch = epoch;
        poll.ClientConnectionId = connectionId;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Lease(poll);
    }

    public async Task<bool> CompleteAsync(SensorPollLease lease, SensorProbeResult result, DateTimeOffset observedAtUtc,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        if (lease.Source.AgentId is { } client &&
            (lease.ClientConnectionId is not { } connection || lease.ClientEpoch is not { } epoch ||
                !await HoldClientOwnerAsync(lease.TenantId, client, epoch, connection, now, exclusive: false, ct).ConfigureAwait(false)))
            return false;
        var sensor = await LockSensorAsync(lease.TenantId, lease.SensorId, ct).ConfigureAwait(false);
        if (sensor is null || !IsCurrent(sensor, lease)) return false;
        var poll = await OpenPolls(lease.TenantId, lease.SensorId).AsTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (poll is null || poll.PollId != lease.PollId || poll.LeaseId != lease.LeaseId || poll.LeaseId == UnassignedLease ||
            poll.DefinitionRevision != lease.Revision || poll.ClientConnectionEpoch != lease.ClientEpoch ||
            poll.ClientConnectionId != lease.ClientConnectionId ||
            poll.DeadlineUtc <= now || !SensorResultValidation.Valid(sensor.Kind, result))
            return false;
        var observed = observedAtUtc.ToUniversalTime();
        if (observed < poll.AdmittedAtUtc || observed > now) observed = now;
        await FinishAsync(sensor, poll, result, observed, now, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> IsCurrentAsync(SensorPollLease lease, CancellationToken ct)
    {
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        return await (
            from sensor in ActiveDefinitions(lease.TenantId).AsNoTracking()
            join poll in OpenPolls(lease.TenantId, lease.SensorId).AsNoTracking()
                on new { sensor.TenantId, sensor.SensorId } equals new { poll.TenantId, poll.SensorId }
            where sensor.Enabled && sensor.Revision == lease.Revision && poll.DefinitionRevision == lease.Revision && poll.PollId == lease.PollId &&
                poll.LeaseId == lease.LeaseId && poll.LeaseId != UnassignedLease && poll.ClientConnectionEpoch == lease.ClientEpoch &&
                poll.ClientConnectionId == lease.ClientConnectionId &&
                poll.DeadlineUtc > now
            select poll.PollId).AnyAsync(ct).ConfigureAwait(false);
    }

    public async Task<SensorAuthority?> GetAuthorityAsync(int tenantId, Guid sensorId, long revision, CancellationToken ct) =>
        await ActiveDefinitions(tenantId).AsNoTracking().Where(row => row.SensorId == sensorId && row.Revision == revision)
            .Select(row => new SensorAuthority(row.PrincipalId, row.IntegrationCredentialId, row.DelegatedPolicyJson))
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);

    private Task<SensorDefinitionRecord[]> DueAsync(DateTimeOffset now, SensorPollBudget budget, CancellationToken ct) =>
        db.Sensors.FromSqlInterpolated($"""
            WITH candidates AS (
              SELECT sensor."TenantId", sensor."SensorId", LEAST(sensor."NextSlotUtc", sensor."ManualRequestedAtUtc") AS due,
                row_number() OVER (PARTITION BY sensor."TenantId"
                  ORDER BY LEAST(sensor."NextSlotUtc", sensor."ManualRequestedAtUtc"), sensor."SensorId") AS rank
              FROM "Sensors" AS sensor WHERE sensor."Enabled" AND sensor."RetiredAtUtc" IS NULL
                AND (sensor."NextSlotUtc" <= {now} OR sensor."ManualRequestedAtUtc" IS NOT NULL)
                AND ({budget.ServerSlots} > 0 OR sensor."SourceKind" = 2)
                AND NOT EXISTS (SELECT 1 FROM "SensorPolls" AS poll WHERE poll."TenantId" = sensor."TenantId"
                  AND poll."SensorId" = sensor."SensorId" AND poll."CompletedAtUtc" IS NULL)
            )
            SELECT sensor.* FROM candidates AS candidate JOIN "Sensors" AS sensor
              ON sensor."TenantId" = candidate."TenantId" AND sensor."SensorId" = candidate."SensorId"
            ORDER BY candidate.rank, candidate.due, candidate."TenantId", candidate."SensorId"
            LIMIT {budget.BatchSize * 4} FOR UPDATE OF sensor SKIP LOCKED
            """).AsTracking().ToArrayAsync(ct);

    private bool MovePastMissedSlots(SensorDefinitionRecord sensor, SensorSettings settings, DateTimeOffset now)
    {
        if (sensor.NextSlotUtc is not { } slot) return false;
        var cutoff = now.AddSeconds(-AdmissionGraceSeconds);
        if (slot < cutoff)
        {
            var interval = TimeSpan.FromSeconds(settings.PollIntervalSeconds);
            var skipped = (cutoff - slot).Ticks / interval.Ticks;
            var lastMissed = slot + interval * skipped;
            db.SensorScheduleGaps.Add(new()
            {
                GapId = Guid.NewGuid(), TenantId = sensor.TenantId, SensorId = sensor.SensorId, Revision = sensor.Revision,
                FirstSlotUtc = slot, LastSlotUtc = lastMissed, IntervalSeconds = settings.PollIntervalSeconds
            });
            sensor.NextSlotUtc = lastMissed + interval;
        }
        return sensor.NextSlotUtc <= now;
    }

    private SensorPollRecord Admit(SensorDefinitionRecord sensor, SensorSettings settings, DateTimeOffset now)
    {
        var manual = sensor.ManualRequestedAtUtc is not null;
        var slot = manual ? sensor.ManualRequestedAtUtc!.Value : sensor.NextSlotUtc!.Value;
        var row = new SensorPollRecord
        {
            TenantId = sensor.TenantId, SensorId = sensor.SensorId, PollId = Guid.NewGuid(),
            DefinitionRevision = sensor.Revision, SourceKind = sensor.SourceKind, AgentId = sensor.AgentId,
            Trigger = manual ? SensorTrigger.Manual : SensorTrigger.Scheduled, TargetLabel = sensor.TargetLabel,
            SlotUtc = slot, AdmittedAtUtc = now, DeadlineUtc = now.AddSeconds(settings.TimeoutSeconds + AdmissionGraceSeconds + 1),
            LeaseId = sensor.SourceKind == SensorSourceKind.Server ? Guid.NewGuid() : UnassignedLease
        };
        db.SensorPolls.Add(row);
        if (manual) sensor.ManualRequestedAtUtc = null;
        else sensor.NextSlotUtc = slot.AddSeconds(settings.PollIntervalSeconds);
        return row;
    }

    private async Task ExpireAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        var sensors = await db.Sensors.FromSqlInterpolated($"""
            SELECT sensor.* FROM "SensorPolls" AS poll JOIN "Sensors" AS sensor USING ("TenantId", "SensorId")
            WHERE poll."CompletedAtUtc" IS NULL AND poll."DeadlineUtc" <= {now}
            ORDER BY poll."DeadlineUtc" LIMIT {limit} FOR UPDATE OF sensor SKIP LOCKED
            """).AsTracking().ToArrayAsync(ct).ConfigureAwait(false);
        foreach (var sensor in sensors)
        {
            var poll = await OpenPolls(sensor.TenantId, sensor.SensorId).AsTracking().SingleAsync(ct).ConfigureAwait(false);
            var failure = sensor.Revision != poll.DefinitionRevision || !sensor.Enabled ? SensorFailure.Cancelled :
                poll.LeaseId == UnassignedLease ? SensorFailure.ExecutorUnavailable : SensorFailure.MissedDeadline;
            await FinishAsync(sensor, poll, SensorProbeRunner.Unknown(failure), now, now, ct).ConfigureAwait(false);
        }
        if (sensors.Length != 0) await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task FinishAsync(SensorDefinitionRecord sensor, SensorPollRecord poll, SensorProbeResult result,
        DateTimeOffset observed, DateTimeOffset now, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(result, SensorJsonContext.Default.SensorProbeResult);
        poll.CompletedAtUtc = now;
        poll.ObservedAtUtc = observed;
        poll.Outcome = result.Outcome;
        poll.TotalMilliseconds = result.Measurements.TotalMilliseconds;
        poll.ResultJson = json;
        if (!sensor.Enabled || sensor.RetiredAtUtc is not null || sensor.Revision != poll.DefinitionRevision) return;
        var latest = await db.SensorLatest.AsTracking().SingleOrDefaultAsync(row => row.TenantId == sensor.TenantId &&
            row.SensorId == sensor.SensorId, ct).ConfigureAwait(false);
        if (latest is null)
        {
            latest = new() { TenantId = sensor.TenantId, SensorId = sensor.SensorId };
            db.SensorLatest.Add(latest);
        }
        var settings = Settings(sensor);
        if (poll.Trigger == SensorTrigger.Scheduled && SensorResultValidation.MonitoringFault(result) is { } fault &&
            (latest.DefinitionRevision != sensor.Revision || SensorResultValidation.MonitoringFault(ReadResult(latest.ResultJson)) != fault))
            logger?.LogWarning("Scheduled sensor {SensorId} in tenant {TenantId}, revision {Revision}, blocked by {Failure}",
                sensor.SensorId, sensor.TenantId, sensor.Revision, fault);
        if (latest.DefinitionRevision != sensor.Revision)
        {
            latest.LastKnownOutcome = null;
            latest.LastKnownAtUtc = null;
        }
        if (result.Outcome != SensorOutcome.Unknown)
        {
            latest.LastKnownOutcome = result.Outcome;
            latest.LastKnownAtUtc = now;
        }
        latest.PollId = poll.PollId;
        latest.DefinitionRevision = sensor.Revision;
        latest.ReceivedAtUtc = now;
        latest.FreshUntilUtc = now.AddSeconds(settings.FreshnessSeconds ?? settings.PollIntervalSeconds * 2);
        latest.Outcome = result.Outcome;
        latest.ResultJson = json;
        if (monitoring is not null)
            await monitoring.StageSensorObservationAsync(db, sensor, ToSample(poll), checked((ulong)poll.Ordinal), ct).ConfigureAwait(false);
    }

    private async Task<SensorDefinitionRecord?> LockSensorAsync(int tenantId, Guid sensorId, CancellationToken ct)
    {
        var rows = await db.Sensors.FromSqlInterpolated($"""
            SELECT * FROM "Sensors" WHERE "TenantId" = {tenantId} AND "SensorId" = {sensorId} FOR UPDATE
            """).AsTracking().ToArrayAsync(ct).ConfigureAwait(false);
        return rows.SingleOrDefault();
    }

    private IQueryable<SensorPollRecord> OpenPolls(int tenantId, Guid sensorId) =>
        db.SensorPolls.Where(row => row.TenantId == tenantId && row.SensorId == sensorId && row.CompletedAtUtc == null);

    private static bool IsCurrent(SensorDefinitionRecord sensor, SensorPollLease lease) =>
        sensor.Enabled && sensor.RetiredAtUtc is null && sensor.Revision == lease.Revision &&
        sensor.SourceKind == lease.Source.Kind && sensor.AgentId == lease.Source.AgentId;

    private static SensorPollLease Lease(SensorPollRecord poll) =>
        new(poll.TenantId, poll.SensorId, poll.PollId, poll.DefinitionRevision, poll.LeaseId, poll.ClientConnectionEpoch,
            poll.SlotUtc, poll.DeadlineUtc, new(poll.SourceKind, poll.AgentId), poll.ClientConnectionId);

    private Task<DateTimeOffset> ScheduleTimeAsync(CancellationToken ct) =>
        timeProvider == TimeProvider.System && db.Database.IsNpgsql() ?
            db.Database.SqlQuery<DateTimeOffset>($"""SELECT clock_timestamp() AS "Value" """).SingleAsync(ct) :
            Task.FromResult(new DateTimeOffset(timeProvider.GetUtcNow().UtcTicks / 10 * 10, TimeSpan.Zero));

    private static DateTimeOffset FirstSlot(Guid sensorId, SensorSettings settings, DateTimeOffset now)
    {
        Span<byte> bytes = stackalloc byte[16];
        sensorId.TryWriteBytes(bytes);
        var jitterMilliseconds = (bytes[0] * 256 + bytes[1]) % Math.Min(30000, settings.PollIntervalSeconds * 250);
        return now.AddMilliseconds(jitterMilliseconds);
    }
}
