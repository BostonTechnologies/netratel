using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Endpoints.Client;

public static partial class McpOperatorJobEndpoints
{
    private static async Task<McpOperatorJobRunSummary?> GetReadableRunAsync(ulong runId, IMcpOperatorJobStore jobs,
        McpOperatorJobContext context, HttpContext http, CancellationToken ct)
    {
        var owned = await GetOwnedRunAsync(runId, jobs, context, ct).ConfigureAwait(false);
        if (owned is not null) return ToRunSummary(owned);
        if (runId is 0 or > long.MaxValue || !await CanReadCanonicalHistoryAsync(context, http, ct).ConfigureAwait(false)) return null;
        var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
        if (!await CanonicalRuns(db, context).AnyAsync(run => run.Id == (long)runId, ct).ConfigureAwait(false)) return null;
        var run = await http.RequestServices.GetRequiredService<IJobRunService>().GetAsync(runId, ct).ConfigureAwait(false);
        return run is null ? null : ToCanonicalRunSummary(run, context);
    }

    private static async Task ListCanonicalRunsAsync(long jobId, McpOperatorJobContext context, HttpContext http,
        IMcpOperatorRouteAdmission admission, List<McpOperatorJobRunSummary> visible, CancellationToken ct)
    {
        if (!await CanReadCanonicalHistoryAsync(context, http, ct).ConfigureAwait(false)) return;
        var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
        var ids = await CanonicalRuns(db, context).Where(run => run.JobId == jobId)
            .OrderByDescending(run => run.CreatedAtUtc).ThenByDescending(run => run.Id).Select(run => run.Id)
            .Take(100).ToArrayAsync(ct).ConfigureAwait(false);
        var runs = await http.RequestServices.GetRequiredService<IJobRunService>()
            .ListHistoryPageAsync(ids, [context.TenantId], ct).ConfigureAwait(false);
        var byId = runs.ToDictionary(run => (long)run.Id);
        var allowed = new Dictionary<Guid, bool>();
        var nodes = await db.JobRunNodes.AsNoTracking().Where(node => ids.Contains(node.ParentRunId) && node.TenantId == context.TenantId)
            .Select(node => new { node.ParentRunId, node.AgentId }).ToListAsync(ct).ConfigureAwait(false);
        var byParent = nodes.ToLookup(node => node.ParentRunId, node => node.AgentId);
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var run)) continue;
            var members = byParent[id];
            foreach (var targetId in members)
                if (!allowed.ContainsKey(targetId))
                    allowed.Add(targetId, (await admission.EvaluateAsync(context.Request with { AgentId = targetId }, ct).ConfigureAwait(false)).Decision.IsAllowed);
            if (members.All(targetId => allowed[targetId])) visible.Add(ToCanonicalRunSummary(run, context));
        }
    }

    private static IQueryable<JobRunRecord> CanonicalRuns(OrchestratorDbContext db, McpOperatorJobContext context) =>
        db.JobRuns.AsNoTracking().Where(run => run.ParentRunId == null && run.TenantId == context.TenantId &&
            db.Jobs.IgnoreQueryFilters().Any(job => job.Id == run.JobId && job.TenantId == context.TenantId) &&
            !db.McpOperatorJobs.Any(owner => owner.JobId == run.JobId) && !db.DevelopmentMcpMarkerJobs.Any(owner => owner.JobId == run.JobId) &&
            (run.AgentId == context.AgentId || (run.IsAggregate && db.JobRunNodes.Any(node => node.ParentRunId == run.Id &&
                node.TenantId == context.TenantId && node.AgentId == context.AgentId))));

    private static Task<bool> CanReadCanonicalHistoryAsync(McpOperatorJobContext context, HttpContext http, CancellationToken ct) =>
        http.RequestServices?.GetService<McpAggregateExecutionAuthority>()?.CanReadCanonicalHistoryAsync(context.Request, http, ct)
        ?? Task.FromResult(false);

    private static McpOperatorJobRunSummary ToCanonicalRunSummary(JobRunInfo run, McpOperatorJobContext context) =>
        new(Decimal(run.Id), Decimal(run.JobId), run.Status.ToString(), run.CurrentStepOrdinal, run.CreatedAtUtc,
            run.StartedAtUtc, run.CompletedAtUtc, null, false, context.CorrelationId)
        {
            IsCanonical = true, IsAggregate = run.IsAggregate, TargetCount = run.IsAggregate ? run.TargetCount : 1, TargetPlanDigest = run.TargetPlanDigest,
            ExecutionPolicy = run.ExecutionPolicy is { } policy ? policy with { RunAs = null } : null,
            EffectiveConcurrency = run.EffectiveConcurrency, NodeCounts = run.NodeCounts, StartedBy = run.StartedBy
        };
}
