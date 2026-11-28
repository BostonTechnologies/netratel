using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Services.Jobs;

public sealed class JobScheduleStore(OrchestratorDbContext db, JobScheduleClock clock, JobScheduleCron cron,
    IOptions<JobScheduleSettings> settings)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly JobScheduleSettings _settings = settings.Value;

    internal async Task<IReadOnlyList<JobScheduleClaim>> ClaimAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = await clock.GetUtcNowAsync(ct);
        var recoveryLimit = Math.Max(1, _settings.BatchSize / 2);
        var expired = await db.JobScheduleOccurrences.FromSqlInterpolated($"""
            SELECT * FROM "JobScheduleOccurrences"
            WHERE "Outcome" = 0 AND "LeaseUntilUtc" <= {now}
            ORDER BY "LeaseUntilUtc", "JobId" LIMIT {recoveryLimit} FOR UPDATE SKIP LOCKED
            """).AsTracking().ToListAsync(ct);
        var claims = expired.Select(row => Lease(row, now)).ToList();
        var outcomes = new List<JobScheduleOutcome>();

        var dueLimit = _settings.BatchSize - claims.Count;
        if (dueLimit > 0)
        {
            var due = await db.Jobs.FromSqlInterpolated($"""
                SELECT job.* FROM "Jobs" AS job
                WHERE job."ScheduleActivation" = 2 AND job."DeletedAtUtc" IS NULL
                  AND job."NextScheduledAtUtc" IS NOT NULL AND job."NextScheduledAtUtc" <= {now}
                  AND NOT EXISTS (SELECT 1 FROM "McpOperatorJobs" AS owner
                    WHERE owner."JobId" = job."Id" AND owner."DeletedAtUtc" IS NOT NULL)
                ORDER BY job."NextScheduledAtUtc", job."Id" LIMIT {dueLimit} FOR UPDATE OF job SKIP LOCKED
                """).IgnoreQueryFilters().AsTracking().ToListAsync(ct);
            foreach (var job in due) Advance(job, now, claims, outcomes);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        JobScheduleTelemetry.RecordExpired(expired.Count);
        foreach (var outcome in outcomes) JobScheduleTelemetry.RecordOutcome(outcome);
        return claims;
    }

    private void Advance(JobDefinition job, DateTimeOffset now, List<JobScheduleClaim> claims,
        List<JobScheduleOutcome> outcomes)
    {
        var scheduledFor = job.NextScheduledAtUtc!.Value;
        var cutoff = now.AddSeconds(-_settings.AdmissionGraceSeconds);
        var missed = scheduledFor <= cutoff;
        DateTimeOffset? eligible;
        DateTimeOffset? next;
        try
        {
            if (JobSchedulePolicy.FromOptionsJson(job.OptionsJson) is not { Enabled: true } policy)
                throw new JobScheduleValidationException("enabled", "The active schedule definition is unavailable.");
            var timeline = cron.Validate(policy, now);
            eligible = missed ? timeline.NextAfter(cutoff) : scheduledFor;
            next = eligible <= now ? timeline.NextAfter(eligible!.Value) : eligible;
            if (next is null || eligible <= now && next < eligible.Value.AddSeconds(_settings.MinimumIntervalSeconds))
                throw new JobScheduleValidationException("cronExpression", "The schedule no longer meets its minimum interval.");
        }
        catch (JobScheduleValidationException)
        {
            RecordResolved(job, scheduledFor, now, JobScheduleOutcome.ValidationRejected, "schedule_cadence_or_definition_invalid");
            outcomes.Add(JobScheduleOutcome.ValidationRejected);
            job.ScheduleActivation = JobScheduleActivation.PendingActivation;
            job.NextScheduledAtUtc = null;
            return;
        }

        if (missed)
        {
            RecordResolved(job, scheduledFor, now, JobScheduleOutcome.Missed, "admission_window_elapsed", cutoff);
            outcomes.Add(JobScheduleOutcome.Missed);
        }
        if (eligible <= now)
        {
            var occurrence = NewOccurrence(job, eligible!.Value, now);
            db.JobScheduleOccurrences.Add(occurrence);
            claims.Add(Lease(occurrence, now));
        }
        job.NextScheduledAtUtc = next;
    }

    private static JobScheduleOccurrenceRecord NewOccurrence(JobDefinition job, DateTimeOffset scheduledFor, DateTimeOffset now) =>
        new()
        {
            JobId = job.Id, TenantId = job.TenantId!.Value, Revision = job.ScheduleRevision,
            ScheduledAtUtc = scheduledFor, ClaimedAtUtc = now
        };

    private JobScheduleClaim Lease(JobScheduleOccurrenceRecord row, DateTimeOffset now)
    {
        var token = Guid.NewGuid();
        row.LeaseToken = token;
        row.LeaseUntilUtc = now.AddSeconds(_settings.LeaseSeconds);
        return new(new(checked((ulong)row.JobId), row.TenantId, row.Revision,
            row.ScheduledAtUtc, row.ScheduledAtUtc.AddSeconds(_settings.AdmissionGraceSeconds)), token);
    }

    private void RecordResolved(JobDefinition job, DateTimeOffset scheduledFor, DateTimeOffset now,
        JobScheduleOutcome outcome, string reason, DateTimeOffset? missedThrough = null)
    {
        var row = NewOccurrence(job, scheduledFor, now);
        row.MissedThroughUtc = missedThrough;
        Finish(row, job, now, outcome, reason);
        db.JobScheduleOccurrences.Add(row);
    }

    internal static void Finish(JobScheduleOccurrenceRecord row, JobDefinition? job, DateTimeOffset now,
        JobScheduleOutcome outcome, string? reason, JobRunInfo? parent = null)
    {
        row.Outcome = outcome;
        row.Reason = reason;
        row.LeaseToken = null;
        row.LeaseUntilUtc = null;
        row.ResolvedAtUtc = now;
        row.AdmittedAtUtc = parent?.Scheduling?.AdmittedAtUtc;
        row.ParentRunId = parent is null ? null : checked((long)parent.Id);
        if (job is not null && job.TenantId == row.TenantId && job.ScheduleRevision == row.Revision &&
            (job.LastScheduleOccurrenceAtUtc is null || job.LastScheduleOccurrenceAtUtc <= row.ScheduledAtUtc))
        {
            job.LastScheduleOccurrenceAtUtc = row.ScheduledAtUtc;
            job.LastScheduleOccurrenceJson = JsonSerializer.Serialize(row.ToDto(), Json);
        }
    }

    internal Task<int> ReadBacklogAsync(CancellationToken ct) => db.JobScheduleOccurrences.AsNoTracking()
        .Where(row => row.Outcome == JobScheduleOutcome.Claimed)
        .OrderBy(row => row.LeaseUntilUtc).Take(_settings.BatchSize * 4).CountAsync(ct);

    internal async Task PruneAsync(CancellationToken ct)
    {
        var cutoff = (await clock.GetUtcNowAsync(ct)).AddDays(-_settings.RetentionDays);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH candidates AS (
                SELECT occurrence."JobId", occurrence."Revision", occurrence."ScheduledAtUtc"
                FROM "JobScheduleOccurrences" AS occurrence
                WHERE occurrence."ResolvedAtUtc" IS NOT NULL AND occurrence."ResolvedAtUtc" < {cutoff}
                  AND (occurrence."ParentRunId" IS NULL OR EXISTS (
                    SELECT 1 FROM "JobAggregateControls" AS control
                    WHERE control."ParentRunId" = occurrence."ParentRunId" AND control."TerminalReadyAtUtc" IS NOT NULL))
                ORDER BY occurrence."ResolvedAtUtc" LIMIT {_settings.BatchSize * 16}
                FOR UPDATE OF occurrence SKIP LOCKED
            )
            DELETE FROM "JobScheduleOccurrences" AS occurrence USING candidates
            WHERE occurrence."JobId" = candidates."JobId" AND occurrence."Revision" = candidates."Revision"
                AND occurrence."ScheduledAtUtc" = candidates."ScheduledAtUtc"
            """, ct);
    }
}

internal sealed record JobScheduleClaim(JobScheduleAdmission Admission, Guid Token);
