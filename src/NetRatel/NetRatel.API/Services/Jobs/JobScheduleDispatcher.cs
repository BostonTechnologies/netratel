using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Secrets;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Services.Jobs;

public sealed class JobScheduleDispatcher(OrchestratorDbContext db, JobScheduleClock clock,
    IAkkaJobAuthorityService authority, JobAggregateOrchestrator aggregates, IJobAggregateWakeup wakeup,
    ILogger<JobScheduleDispatcher> logger)
{
    internal async Task DispatchAsync(JobScheduleClaim claim, CancellationToken ct)
    {
        var scheduled = claim.Admission;
        var jobId = checked((long)scheduled.JobId);
        JobRunInfo? parent = null;
        JobScheduleOutcome outcome;
        string? reason;
        var recovered = false;

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            // All mutations and scheduled admissions for a job take the same row
            // first. This also fences overlap across schedule revisions.
            var active = await JobDefinitionMutationFence.LockActiveAsync(db, jobId, ct);
            var job = active ? await db.Jobs.AsTracking().SingleAsync(row => row.Id == jobId, ct) : null;
            var row = await LockOccurrenceAsync(scheduled, ct);
            var now = await clock.GetUtcNowAsync(ct);
            if (row?.Outcome == JobScheduleOutcome.Admitted)
            {
                JobScheduleTelemetry.RecordDuplicate();
                return;
            }
            if (row is null || row.Outcome != JobScheduleOutcome.Claimed || row.LeaseToken != claim.Token ||
                row.LeaseUntilUtc <= now) return;

            parent = await aggregates.FindScheduledAsync(scheduled, ct);
            if (parent is not null)
            {
                RequireOriginalAdmission(scheduled, parent);
                recovered = true;
                outcome = JobScheduleOutcome.Admitted;
                reason = null;
            }
            else if (job is null || job.TenantId != scheduled.TenantId || job.ScheduleRevision != scheduled.Revision ||
                job.ScheduleActivation != JobScheduleActivation.Active)
            {
                outcome = JobScheduleOutcome.StaleSchedule;
                reason = "schedule_replaced_disabled_or_retired";
            }
            else if (now >= scheduled.ClosesAtUtc)
            {
                outcome = JobScheduleOutcome.Missed;
                reason = "admission_window_elapsed";
            }
            else if (await HasActiveScheduledRunAsync(jobId, ct))
            {
                outcome = JobScheduleOutcome.OverlapSkipped;
                reason = "scheduled_run_still_active";
            }
            else
            {
                const string savepoint = "scheduled_admission";
                await transaction.CreateSavepointAsync(savepoint, ct);
                try
                {
                    parent = await authority.StartScheduledAsync(scheduled, ct);
                    RequireOriginalAdmission(scheduled, parent);
                    if (await clock.GetUtcNowAsync(ct) >= scheduled.ClosesAtUtc)
                        throw new JobScheduleWindowClosedException();
                    outcome = JobScheduleOutcome.Admitted;
                    reason = null;
                }
                catch (Exception error) when (TryClassify(error, out outcome, out reason))
                {
                    // Undo any partially staged aggregate, worker selection or
                    // provider binding before recording a definitive rejection.
                    await transaction.RollbackToSavepointAsync(savepoint, ct);
                    db.ChangeTracker.Clear();
                    parent = null;
                    row = (await LockOccurrenceAsync(scheduled, ct))!;
                    job = await db.Jobs.AsTracking().SingleOrDefaultAsync(job => job.Id == jobId, ct);
                }
            }

            JobScheduleStore.Finish(row, job, await clock.GetUtcNowAsync(ct), outcome, reason, parent);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        JobScheduleTelemetry.RecordOutcome(outcome);
        if (reason is not null)
            logger.LogDebug("Scheduled occurrence ended as {Outcome} with reason {Reason}.", outcome, reason);
        if (parent is null) return;
        if (recovered) JobScheduleTelemetry.RecordDuplicate();
        else JobScheduleTelemetry.RecordAdmission(parent.Scheduling!);

        // The existing aggregate recovery worker will also discover this
        // committed parent if this wakeup or the process fails.
        if (!JobAggregateOrchestrator.IsTerminal(parent.Status)) await wakeup.WakeAsync(parent.Id, ct);
    }

    private Task<JobScheduleOccurrenceRecord?> LockOccurrenceAsync(JobScheduleAdmission scheduled, CancellationToken ct) =>
        db.JobScheduleOccurrences.FromSqlInterpolated($"""
            SELECT * FROM "JobScheduleOccurrences" WHERE "JobId" = {checked((long)scheduled.JobId)}
                AND "Revision" = {scheduled.Revision} AND "ScheduledAtUtc" = {scheduled.ScheduledAtUtc}
            FOR UPDATE
            """).AsTracking().SingleOrDefaultAsync(ct);

    private Task<bool> HasActiveScheduledRunAsync(long jobId, CancellationToken ct) =>
        (from run in db.JobRuns.AsNoTracking()
         join control in db.JobAggregateControls.AsNoTracking() on run.Id equals control.ParentRunId
         where run.JobId == jobId && run.IsAggregate &&
               (run.StartedBy == JobScheduleAdmission.Source || run.StartedBy == "hangfire:schedule") &&
               (control.SourceKind == "schedule" || control.SourceKind == "legacy-schedule" || control.SourceKind == "mcp-schedule") &&
               (run.Status == (int)JobRunState.Pending || run.Status == (int)JobRunState.Running)
         select run.Id).AnyAsync(ct);

    private static void RequireOriginalAdmission(JobScheduleAdmission scheduled, JobRunInfo parent)
    {
        if (!parent.IsAggregate || parent.JobId != scheduled.JobId || parent.TenantId != scheduled.TenantId ||
            parent.StartedBy != JobScheduleAdmission.Source || parent.Scheduling is not { } timing ||
            timing.Revision != scheduled.Revision || timing.ScheduledAtUtc != scheduled.ScheduledAtUtc)
            throw new InvalidOperationException("The schedule admission key resolved to a different aggregate.");
    }

    private static bool TryClassify(Exception error, out JobScheduleOutcome outcome, out string? reason)
    {
        (outcome, reason) = error switch
        {
            JobScheduleStaleException or JobDefinitionUnavailableException or KeyNotFoundException
                => (JobScheduleOutcome.StaleSchedule, "schedule_definition_unavailable"),
            JobScheduleWindowClosedException => (JobScheduleOutcome.Missed, "admission_window_elapsed"),
            JobScheduleMcpDenial denial => (denial.Status == 403 ? JobScheduleOutcome.AuthorityRejected :
                JobScheduleOutcome.ValidationRejected, denial.Code),
            ExecutionAdmissionDeniedException => (JobScheduleOutcome.AuthorityRejected, "configuring_authority_unavailable"),
            JobTargetValidationException target when target.StatusCode == 403 => (JobScheduleOutcome.AuthorityRejected, target.Code),
            JobTargetValidationException target => (JobScheduleOutcome.ValidationRejected, target.Code),
            ExecutionAccountException account when account.StatusCode == 403 => (JobScheduleOutcome.AuthorityRejected, account.Code),
            ExecutionAccountException account => (JobScheduleOutcome.ValidationRejected, account.Code),
            InvalidOperationException or ArgumentException => (JobScheduleOutcome.ValidationRejected, "execution_definition_invalid"),
            _ => (JobScheduleOutcome.Claimed, null)
        };
        return reason is not null;
    }
}
