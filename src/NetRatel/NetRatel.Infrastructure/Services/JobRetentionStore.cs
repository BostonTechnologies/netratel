using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.Infrastructure.Services;

public sealed class JobRetentionStore(OrchestratorDbContext db, TimeProvider clock)
{
    private const int LockNamespace = 1065;
    internal const int BatchSize = 128;
    private static readonly int[] TerminalRuns = [(int)JobRunState.Succeeded, (int)JobRunState.Failed,
        (int)JobRunState.Cancelled, (int)JobRunState.TimedOut];
    private static readonly string[] TerminalTasks = ["Completed", "Failed", "Cancelled", "TimedOut", "Skipped"];
    private static readonly JobStepRunState[] TerminalSteps = [JobStepRunState.Succeeded, JobStepRunState.Failed,
        JobStepRunState.Cancelled, JobStepRunState.Skipped, JobStepRunState.TimedOut];
    private static readonly JobRetentionCounts Empty = new(0, 0, 0, 0);
    private static readonly JobRetentionPolicy Default = new(0, false, new(), null);

    private IQueryable<JobRetentionPolicyRecord> Policies => db.Set<JobRetentionPolicyRecord>();

    public async Task<JobRetentionPolicy> ReadAsync(int tenant, CancellationToken ct)
    {
        var row = await Policies.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant, ct);
        return row is null ? Default : MapPolicy(row);
    }

    public async Task<JobRetentionStatus> StatusAsync(int tenant, CancellationToken ct)
    {
        var row = await Policies.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant, ct);
        return row is null ? new(0, false, null, null, Empty, null)
            : new(row.Revision, row.Enabled, row.LastSuccessfulPurgeUtc, row.LastAttemptUtc,
                new(row.LastOutputLogs, row.LastOutputPayloads, row.LastObservations, row.LastRunDetails), row.LastError);
    }

    public async Task<JobRetentionPolicy?> SaveAsync(int tenant, SaveJobRetentionPolicy write, string actor, CancellationToken ct)
    {
        Validate(write.Periods);
        if (write.ExpectedRevision < 0 || string.IsNullOrWhiteSpace(write.Reason) ||
            write.Reason.Length > 512 || write.Reason.Any(char.IsControl) || actor.Length is < 1 or > 256)
            throw new ArgumentException("Supply the current revision and a reason of up to 512 characters.");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await TryLockAsync(tenant, ct))
            throw new JobRetentionBusyException();
        var row = await Policies.SingleOrDefaultAsync(x => x.TenantId == tenant, ct);
        if ((row?.Revision ?? 0) != write.ExpectedRevision) return null;
        if (!await db.Tenants.AsNoTracking().AnyAsync(x => x.Id == tenant, ct))
            throw new KeyNotFoundException("Tenant was not found.");
        if (row is null)
        {
            row = new JobRetentionPolicyRecord { TenantId = tenant };
            db.Add(row);
        }

        row.Revision = checked(row.Revision + 1);
        row.Enabled = write.Enabled;
        row.OutputDays = write.Periods.OutputDays;
        row.ObservationDays = write.Periods.ObservationDays;
        row.RunDetailDays = write.Periods.RunDetailDays;
        row.UpdatedAtUtc = clock.GetUtcNow();
        var saved = MapPolicy(row);
        db.Add(new JobRetentionPolicyAuditRecord
        {
            TenantId = tenant, Revision = saved.Revision, Actor = actor, Reason = write.Reason.Trim(),
            ChangedAtUtc = row.UpdatedAtUtc, PolicyJson = JsonSerializer.Serialize(saved)
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return saved;
    }

    public async Task<JobRetentionPreview> PreviewAsync(int tenant, JobRetentionPeriods? periods, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(10);
        var policy = await ReadAsync(tenant, ct);
        periods ??= policy.Periods;
        Validate(periods);
        var now = clock.GetUtcNow();
        var runs = SettledRuns(tenant);
        var outputCutoff = Cutoff(now, periods.OutputDays);
        var output = SettledActivities(db.JobTaskActivities, tenant, runs, outputCutoff);
        var logs = await OutputLogs(tenant, output, outputCutoff).LongCountAsync(ct);
        var payloads = await OutputPayloads(tenant, runs, outputCutoff).LongCountAsync(ct);
        var observations = await Observations(tenant, runs, Cutoff(now, periods.ObservationDays)).LongCountAsync(ct);
        var details = await RunDetails(runs, Cutoff(now, periods.RunDetailDays)).LongCountAsync(ct);
        return new(policy.Revision, policy.Enabled, periods, now, new(logs, payloads, observations, details));
    }

    public Task<int[]> NextTenantsAsync(int after, CancellationToken ct) => Policies.AsNoTracking()
        .Where(x => x.Enabled && x.TenantId > after).OrderBy(x => x.TenantId).Select(x => x.TenantId).Take(16).ToArrayAsync(ct);

    public async Task<JobRetentionCounts?> MaintainAsync(int tenant, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(4);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await TryLockAsync(tenant, ct)) return null;
        var policy = await Policies.SingleOrDefaultAsync(x => x.TenantId == tenant && x.Enabled, ct);
        if (policy is null) return null;

        var now = clock.GetUtcNow();
        var runs = SettledRuns(tenant);
        var outputCutoff = Cutoff(now, policy.OutputDays);
        var output = SettledActivities(db.JobTaskActivities, tenant, runs, outputCutoff);
        var logs = OutputLogs(tenant, output, outputCutoff);
        var outputPayloads = OutputPayloads(tenant, runs, outputCutoff);
        var observations = Observations(tenant, runs, Cutoff(now, policy.ObservationDays));
        var details = RunDetails(runs, Cutoff(now, policy.RunDetailDays));
        var outputIds = await logs.OrderBy(x => x.TimestampUtc).ThenBy(x => x.Id).Take(BatchSize)
            .Select(x => x.Activity!.JobRunId!.Value).ToArrayAsync(ct);
        var observationIds = await observations.OrderBy(x => x.RecordedAtUtc).ThenBy(x => x.Id).Take(BatchSize)
            .Select(x => (long)x.JobRunId).ToArrayAsync(ct);
        var detailIds = await details.OrderBy(x => x.CompletedAtUtc).ThenBy(x => x.Id).Take(BatchSize).Select(x => x.Id).ToArrayAsync(ct);
        var payloadIds = await outputPayloads.OrderBy(x => x.CompletedAtUtc).ThenBy(x => x.Id).Take(BatchSize)
            .Select(x => x.JobRunId!.Value).ToArrayAsync(ct);
        var candidateIds = outputIds.Concat(observationIds).Concat(detailIds).Concat(payloadIds).Distinct().ToArray();
        var locked = candidateIds.Length == 0 ? [] : await LockRunsAsync(candidateIds, ct);

        var deletedLogs = await logs.Where(x => locked.Contains(x.Activity!.JobRunId!.Value))
            .OrderBy(x => x.TimestampUtc).ThenBy(x => x.Id).Take(BatchSize).ExecuteDeleteAsync(ct);
        var deletedObservations = await observations.Where(x => locked.Contains((long)x.JobRunId))
            .OrderBy(x => x.RecordedAtUtc).ThenBy(x => x.Id).Take(BatchSize).ExecuteDeleteAsync(ct);
        var compactedRuns = await details.Where(x => locked.Contains(x.Id))
            .OrderBy(x => x.CompletedAtUtc).ThenBy(x => x.Id).Take(BatchSize)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.InputsJson, (string?)null)
                .SetProperty(x => x.OptionsJson, (string?)null), ct);
        var payloads = await ExpireOutputPayloadsAsync(outputPayloads.Where(x => locked.Contains(x.JobRunId!.Value)), ct);

        policy.LastSuccessfulPurgeUtc = now;
        policy.LastAttemptUtc = now;
        policy.LastOutputLogs = deletedLogs;
        policy.LastOutputPayloads = payloads;
        policy.LastObservations = deletedObservations;
        policy.LastRunDetails = compactedRuns;
        policy.LastError = null;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(deletedLogs, payloads, deletedObservations, compactedRuns);
    }

    public async Task RecordFailureAsync(int tenant, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(3);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await TryLockAsync(tenant, ct)) return;
        var now = clock.GetUtcNow();
        await Policies.Where(x => x.TenantId == tenant && x.Enabled)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.LastAttemptUtc, now)
                .SetProperty(x => x.LastError, "job_retention_batch_failed"), ct);
        await transaction.CommitAsync(ct);
    }

    private IQueryable<JobRunRecord> SettledRuns(int tenant) => db.JobRuns.Where(run =>
        run.TenantId == tenant && run.CompletedAtUtc != null && TerminalRuns.Contains(run.Status) &&
        !db.Set<JobRunControlRecord>().Any(control => control.RunId == run.Id && control.TerminalReadyAtUtc == null) &&
        !db.Set<JobAggregateControlRecord>().Any(control => control.ParentRunId == run.Id && control.TerminalReadyAtUtc == null) &&
        (run.ParentRunId == null || db.JobRuns.Any(parent => parent.TenantId == tenant &&
            parent.Id == run.ParentRunId && TerminalRuns.Contains(parent.Status) && parent.CompletedAtUtc != null &&
            !db.Set<JobAggregateControlRecord>().Any(control => control.ParentRunId == parent.Id && control.TerminalReadyAtUtc == null))));

    private static IQueryable<JobTaskActivityRecord> SettledActivities(IQueryable<JobTaskActivityRecord> activities,
        int tenant, IQueryable<JobRunRecord> runs, DateTimeOffset cutoff) =>
        activities.Where(task => task.TenantId == tenant && task.CompletedAtUtc < cutoff &&
            TerminalTasks.Contains(task.Status) && runs.Any(run => run.Id == task.JobRunId && run.CompletedAtUtc < cutoff));

    private IQueryable<JobTaskLogRecord> OutputLogs(int tenant, IQueryable<JobTaskActivityRecord> activities, DateTimeOffset cutoff) =>
        db.JobTaskLogs.Where(log => log.TenantId == tenant && log.TimestampUtc < cutoff &&
            (log.Stream == "stdout" || log.Stream == "stderr") &&
            activities.Any(task => task.Id == log.JobTaskActivityId && task.RequestId == log.RequestId));

    private IQueryable<JobTaskActivityRecord> OutputPayloads(int tenant, IQueryable<JobRunRecord> runs, DateTimeOffset cutoff) =>
        SettledActivities(db.JobTaskActivities.FromSqlRaw("""
            SELECT * FROM "JobTaskActivities"
            WHERE "ProtectedLegacyOutputJson" IS NULL AND CASE
                WHEN "ResultJson" IS JSON OBJECT WITH UNIQUE KEYS AND pg_input_is_valid("ResultJson", 'jsonb')
                THEN "ResultJson"::jsonb ?| ARRAY['stdout', 'stderr']
                ELSE FALSE
            END
            """), tenant, runs, cutoff);

    private async Task<int> ExpireOutputPayloadsAsync(IQueryable<JobTaskActivityRecord> query, CancellationToken ct)
    {
        var payloads = await query.OrderBy(x => x.CompletedAtUtc).ThenBy(x => x.Id).Take(BatchSize).ToArrayAsync(ct);
        var updated = 0;
        foreach (var task in payloads)
        {
            if (RemoveOutput(task.ResultJson!) is not { } remainder) continue;
            task.ResultJson = remainder;
            updated++;
        }
        return updated;
    }

    private static string? RemoveOutput(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject payload) return null;
            var removed = payload.Remove("stdout");
            removed |= payload.Remove("stderr");
            return removed ? payload.ToJsonString() : null;
        }
        catch (JsonException) { return null; } // Unrecognized evidence remains available for inspection.
    }

    private IQueryable<JobShadowObservationRecord> Observations(int tenant, IQueryable<JobRunRecord> runs, DateTimeOffset cutoff) =>
        db.JobShadowObservations.Where(row => row.TenantId == tenant && row.RecordedAtUtc < cutoff &&
            row.Kind == JobObservationKind.Step && row.JobStepRunId != null &&
            (row.StepStatus == JobStepRunState.Pending || row.StepStatus == JobStepRunState.Running) &&
            runs.Any(run => run.Id == row.JobRunId && run.CompletedAtUtc < cutoff) &&
            db.JobShadowObservations.Any(terminal => terminal.TenantId == tenant && terminal.JobRunId == row.JobRunId &&
                terminal.JobStepRunId == row.JobStepRunId && terminal.SourceSystem == row.SourceSystem &&
                terminal.IsAuthoritative == row.IsAuthoritative && terminal.SourceEventId > row.SourceEventId &&
                terminal.StepStatus != null && TerminalSteps.Contains(terminal.StepStatus.Value) &&
                terminal.JobId == row.JobId && terminal.ClientIdentity == row.ClientIdentity &&
                terminal.StepOrdinal == row.StepOrdinal && (row.TaskRequestId == null || terminal.TaskRequestId == row.TaskRequestId) &&
                (row.JobStepId == null || terminal.JobStepId == row.JobStepId) &&
                (row.StartedAtUtc == null || terminal.StartedAtUtc != null)));

    private static IQueryable<JobRunRecord> RunDetails(IQueryable<JobRunRecord> runs, DateTimeOffset cutoff) =>
        runs.Where(run => run.CompletedAtUtc < cutoff && run.ProtectedExecutionJson != null &&
            (run.InputsJson != null || run.OptionsJson != null));

    private Task<bool> TryLockAsync(int tenant, CancellationToken ct) => db.Database
        .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({LockNamespace}, {tenant}) AS \"Value\"")
        .FirstAsync(ct);

    private Task<long[]> LockRunsAsync(long[] candidates, CancellationToken ct) =>
        db.Database.SqlQuery<long>($"""
            SELECT run_id AS "Value" FROM unnest({candidates}::bigint[]) AS candidates(run_id)
            WHERE pg_try_advisory_xact_lock(-run_id)
            """).ToArrayAsync(ct);

    private static JobRetentionPolicy MapPolicy(JobRetentionPolicyRecord row) =>
        new(row.Revision, row.Enabled, new(row.OutputDays, row.ObservationDays, row.RunDetailDays), row.UpdatedAtUtc);

    private static DateTimeOffset Cutoff(DateTimeOffset now, int? days) =>
        days is { } age ? now.AddDays(-age) : DateTimeOffset.MinValue;

    private static void Validate(JobRetentionPeriods periods)
    {
        if (periods is null || periods.OutputDays is < 1 or > 3650 || periods.ObservationDays is < 1 or > 3650 ||
            periods.RunDetailDays is < 1 or > 3650)
            throw new ArgumentException("Retention periods must be 1–3650 days, or null to retain the category indefinitely.");
    }
}

public sealed class JobRetentionBusyException : InvalidOperationException;
