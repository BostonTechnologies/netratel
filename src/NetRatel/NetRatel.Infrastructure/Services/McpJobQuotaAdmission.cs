using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Application.Jobs;

namespace NetRatel.Infrastructure.Services;

/// <summary>Serializes reviewed whole-job capacity across manual admissions and cron occurrences.</summary>
public sealed class McpJobQuotaAdmission(OrchestratorDbContext db)
{
    public async Task<bool> LockCurrentPoliciesAsync(IReadOnlyList<McpJobTargetQuota> quotas, CancellationToken ct)
    {
        foreach (var quota in quotas.OrderBy(quota => quota.PolicyId))
        {
            var policy = db.Database.IsRelational()
                ? await db.McpOperatorPolicies.FromSqlInterpolated($"""SELECT * FROM "McpOperatorPolicies" WHERE "Id" = {quota.PolicyId} FOR UPDATE""")
                    .AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false)
                : await db.McpOperatorPolicies.AsNoTracking().SingleOrDefaultAsync(policy => policy.Id == quota.PolicyId, ct).ConfigureAwait(false);
            if (policy is null || policy.Version != quota.PolicyVersion || policy.DisabledAtUtc is not null ||
                policy.LifecycleState != McpOperatorPolicyLifecycleState.Active || policy.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                return false;
        }
        return true;
    }

    public async Task<string?> CapacityFailureAsync(IReadOnlyList<McpJobTargetQuota> quotas, CancellationToken ct)
    {
        var activeRuns = db.JobRuns.AsNoTracking().Where(run => run.IsAggregate &&
            (run.Status == (int)JobRunState.Pending || run.Status == (int)JobRunState.Running));
        foreach (var quota in quotas)
        {
            if (quota.MaximumConcurrentJobTargets is null && quota.MaximumConcurrentCommands is null) continue;

            // Pending manual confirmations own capacity before a native run exists.
            // A committed occurrence owns capacity as long as its aggregate is live.
            var manual = from reservation in db.Set<McpJobTargetReservationRecord>().AsNoTracking()
                         join admission in db.McpOperatorIdempotencyRecords.AsNoTracking() on reservation.IdempotencyId equals admission.Id
                         where reservation.PolicyId == quota.PolicyId &&
                             (admission.Outcome == McpOperatorIdempotencyOutcome.Pending ||
                              admission.Outcome == McpOperatorIdempotencyOutcome.Succeeded &&
                              activeRuns.Any(run => run.TenantId == admission.TenantId &&
                                  (admission.ResultReference == run.Id.ToString() || db.McpOperatorJobRuns.Any(owned =>
                                      owned.IdempotencyId == admission.Id && run.Id == owned.JobRunId))))
                         select new
                         {
                             Targets = (long)reservation.TargetCount,
                             Commands = (long)(reservation.CommandCount == 0 ? reservation.TargetCount : reservation.CommandCount)
                         };
            var scheduled = from reservation in db.Set<McpScheduledJobReservationRecord>().AsNoTracking()
                            join run in activeRuns on reservation.ParentRunId equals run.Id
                            where reservation.PolicyId == quota.PolicyId
                            select new { Targets = (long)reservation.TargetCount, Commands = (long)reservation.CommandCount };
            var totals = await manual.Concat(scheduled).GroupBy(_ => 1)
                .Select(group => new { Targets = group.Sum(row => row.Targets), Commands = group.Sum(row => row.Commands) })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (quota.MaximumConcurrentJobTargets is { } maxTargets && (totals?.Targets ?? 0) + quota.TargetCount > maxTargets)
                return "job_target_quota_exhausted";
            var commandCount = quota.CommandCount == 0 ? quota.TargetCount : quota.CommandCount;
            if (quota.MaximumConcurrentCommands is { } maxCommands && (totals?.Commands ?? 0) + commandCount > maxCommands)
                return "job_command_quota_exhausted";
        }
        return null;
    }
}
