using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Endpoints;

public static partial class JobRunEndpoints
{
    private static async Task<PagedJobRunsDto> QueryHistoryAsync(
        HttpContext http, [FromServices] IEffectiveAccessService access, IJobRunService runs,
        [FromServices] OrchestratorDbContext db, ulong? jobId, int? tenantId, Guid? agentId,
        string? search, JobRunStatusDto? status, ClientEnvironment? environment, string? folder,
        int page = 0, int pageSize = 20, CancellationToken ct = default)
    {
        if (jobId > long.MaxValue) return new([], 0);

        var candidates = db.JobRuns.AsNoTracking().Where(run => run.ParentRunId == null);
        if (jobId is { } requestedJob) candidates = candidates.Where(run => run.JobId == (long)requestedJob);
        if (tenantId is { } requestedTenant) candidates = candidates.Where(run => run.TenantId == requestedTenant);
        if (agentId is { } requestedAgent) candidates = candidates.Where(run => run.AgentId == requestedAgent);
        if (status is { } state) candidates = candidates.Where(run => run.Status == (int)state);
        if (environment is { } env) candidates = candidates.Where(run => run.Environment == env);

        // Use the point authorization contract, including tenant-less runs and
        // attenuated credentials. Each distinct scope is evaluated once.
        int?[] scopes = tenantId.HasValue
            ? [tenantId]
            : await candidates.Select(run => run.TenantId).Distinct().ToArrayAsync(ct);
        var permitted = new List<int?>(scopes.Length);
        var canManage = true;
        foreach (var scope in scopes)
            if (await CanManageAsync(http, access, scope, ct)) permitted.Add(scope);
        if (permitted.Count == 0 && jobId is { } exactJob && tenantId.HasValue &&
            await JobEndpoints.CanReadCanonicalAsync(http, access, db, exactJob, tenantId, ct))
        {
            permitted.Add(tenantId);
            canManage = false;
        }

        if (permitted.Count == 0) return new([], 0);
        var allowedTenants = permitted.ToArray();
        var visible = candidates.Where(run => allowedTenants.Contains(run.TenantId));
        var withLabels =
            from run in visible
            join definition in db.Jobs.IgnoreQueryFilters().AsNoTracking()
                on new { run.JobId, run.TenantId } equals new { JobId = definition.Id, definition.TenantId } into definitions
            from definition in definitions.DefaultIfEmpty()
            join tenant in db.Tenants.AsNoTracking() on run.TenantId equals (int?)tenant.Id into tenants
            from tenant in tenants.DefaultIfEmpty()
            join agent in db.Agents.AsNoTracking()
                on new { Id = run.AgentId, run.TenantId } equals new { Id = (Guid?)agent.Id, TenantId = (int?)agent.TenantId } into agents
            from agent in agents.DefaultIfEmpty()
            select new
            {
                run.Id, run.TenantId, run.CreatedAtUtc,
                JobName = definition == null ? "" : definition.Name,
                Folder = definition == null ? null : definition.FolderPath,
                TenantName = tenant == null ? null : tenant.Name,
                AgentName = agent == null ? null : agent.Name,
                ClientName = run.TargetHostName ?? run.TargetDisplayName ?? run.TargetName ??
                    (agent == null || string.IsNullOrWhiteSpace(agent.Name) ? "" : "Linked target: " + agent.Name)
            };

        if (!string.IsNullOrWhiteSpace(search))
        {
            var literal = "%" + EscapeLike(search) + "%";
            withLabels = withLabels.Where(row => EF.Functions.ILike(
                row.JobName + " " + (row.TenantName ?? "") + " " + row.ClientName + " " + row.Id.ToString(), literal, "\\"));
        }

        if (!string.IsNullOrWhiteSpace(folder))
        {
            var prefix = EscapeLike(JobEndpoints.NormalizeFolder(folder)) + "%";
            withLabels = withLabels.Where(row => row.Folder != null && EF.Functions.ILike(row.Folder, prefix, "\\"));
        }

        var size = Math.Clamp(pageSize, 1, 100);
        var offset = (long)Math.Max(page, 0) * size;
        var total = await withLabels.CountAsync(ct);
        if (offset >= total) return new([], total);
        var selected = await withLabels.OrderByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.Id)
            .Skip((int)offset).Take(size)
            .Select(row => new { row.Id, row.TenantId, row.JobName, row.TenantName, row.AgentName }).ToArrayAsync(ct);
        var details = await runs.ListHistoryPageAsync(selected.Select(row => row.Id).ToArray(), allowedTenants, ct);
        var byKey = details.ToDictionary(run => ((long)run.Id, run.TenantId));
        var result = new List<JobRunDto>(selected.Length);
        foreach (var row in selected)
            if (byKey.TryGetValue((row.Id, row.TenantId), out var run))
                result.Add(Map(run, row.JobName, row.TenantName, row.AgentName) with { CanManage = canManage });
        return new(result, total);
    }

    private static async Task<bool> CanReadRunAsync(HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db,
        ulong jobId, int? tenantId, CancellationToken ct) =>
        await CanManageAsync(http, access, tenantId, ct) || await JobEndpoints.CanReadCanonicalAsync(http, access, db, jobId, tenantId, ct);

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
