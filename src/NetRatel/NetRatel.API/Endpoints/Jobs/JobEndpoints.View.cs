using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Scripts;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Endpoints;

public static partial class JobEndpoints
{
    private static async Task<IResult> ReadViewAsync(ulong id, HttpContext http, IJobDefinitionService jobs,
        IEffectiveAccessService access, OrchestratorDbContext db, [FromServices] IJobTargetResolver targets, CancellationToken ct)
    {
        if (id == 0 || id > long.MaxValue || await jobs.GetDetailsAsync(id, ct) is not { } definition)
            return Results.NotFound();
        var job = definition.Job;
        var canManage = await CanManageAsync(http, access, job.TenantId, ct);
        if (!canManage && !await CanReadCanonicalAsync(http, access, db, id, job.TenantId, ct)) return Results.NotFound();
        var tenants = await db.Tenants.AsNoTracking().Where(tenant => tenant.Id == job.TenantId)
            .ToDictionaryAsync(tenant => tenant.Id, tenant => tenant.Name, ct);
        var dto = MapJob(job, tenants, new Dictionary<Guid, Agent>()) with
        { ExecutionPolicy = job.ExecutionPolicy is { } policy ? policy with { RunAs = null } : null };

        var ids = definition.Steps.Where(step => step.ScriptId.HasValue).Select(step => checked((long)step.ScriptId!.Value)).Distinct().ToArray();
        var sources = await db.CanonicalScripts(ScriptLibraryQuery.ForTenant(job.TenantId)).AsNoTracking()
            .Where(script => ids.Contains(script.Id))
            .Select(script => new { script.Id, script.Name, script.ScriptType, script.TenantId }).ToDictionaryAsync(script => script.Id, ct);
        var steps = definition.Steps.Select(step =>
        {
            var source = step.ScriptId.HasValue ? sources.GetValueOrDefault(checked((long)step.ScriptId.Value)) : null;
            return new JobViewStepDto(step.Ordinal, (JobStepTypeDto)step.Type, step.Enabled, step.Runner,
                source?.Name, source?.ScriptType, source is null ? null : source.TenantId is null);
        }).ToArray();
        var inputs = definition.Params.Select(parameter => MapParam(parameter, false))
            .Select(input => input.HasProtectedDefault || input.HasProviderDefault || input.Type.Equals("secret", StringComparison.OrdinalIgnoreCase)
                ? input with { Default = null, OptionsJson = null } : input).ToArray();

        var target = job.Target ?? (job.AgentId is { } agent ? JobTargetDefinition.FromLegacy(agent) : null);
        JobTargetResolution? preview = null;
        string? targetStatus = null;
        if (job.TenantId is { } tenantId && target is not null)
        {
            var defaults = inputs.Where(input => input.Default is not null && !input.HasProtectedDefault && !input.HasProviderDefault &&
                    !input.Type.Equals("secret", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(input => input.Name, input => new[] { input.Default! }, StringComparer.Ordinal);
            try { preview = await targets.ResolveAsync(tenantId, target, dto.Environment, defaults, null, null, ct); }
            catch (JobTargetValidationException) { targetStatus = "The saved selection could not be resolved with its current defaults."; }
        }

        return Results.Ok(new JobViewDto(dto, canManage, steps, inputs, preview?.Nodes.Take(50).ToArray() ?? [],
            preview?.Nodes.Count ?? 0, preview?.GroupName, targetStatus, job.ExecutionPolicy?.RunAs?.Mode));
    }

    internal static async Task<bool> CanReadCanonicalAsync(HttpContext http, IEffectiveAccessService access,
        OrchestratorDbContext db, ulong jobId, int? tenantId, CancellationToken ct) =>
        jobId is > 0 and <= long.MaxValue && tenantId is > 0 &&
        await access.AuthorizeAsync(http.User, NetRatelPermissions.JobRead, tenantId, ct) &&
        await CanonicalJobs(db).AnyAsync(job => job.Id == (long)jobId && job.TenantId == tenantId, ct);

    internal static async Task<IResult> ReadStatsAsync(ulong id, HttpContext http, IJobDefinitionService jobs,
        IEffectiveAccessService access, OrchestratorDbContext db, [FromServices] TimeProvider clock, CancellationToken ct)
    {
        if (id == 0 || id > long.MaxValue || await jobs.GetAsync(id, ct) is not { } job ||
            (!await CanManageAsync(http, access, job.TenantId, ct) && !await CanReadCanonicalAsync(http, access, db, id, job.TenantId, ct)))
            return Results.NotFound();

        var to = clock.GetUtcNow();
        var from = to.AddDays(-30);
        var week2 = from.AddDays(7);
        var week3 = from.AddDays(14);
        var week4 = from.AddDays(21);
        var query = db.JobRuns.AsNoTracking().Where(run => run.JobId == (long)id && run.TenantId == job.TenantId &&
            run.ParentRunId == null && run.CreatedAtUtc >= from && run.CreatedAtUtc < to);
        var outcomes = await query.GroupBy(run => new
            { Bucket = run.CreatedAtUtc < week2 ? 0 : run.CreatedAtUtc < week3 ? 1 : run.CreatedAtUtc < week4 ? 2 : 3, run.Status })
            .Select(group => new { group.Key.Bucket, group.Key.Status, Count = group.Count() }).ToArrayAsync(ct);
        var duration = await query.Where(run => run.Status >= (int)JobRunState.Succeeded && run.Status <= (int)JobRunState.TimedOut &&
                run.StartedAtUtc.HasValue && run.CompletedAtUtc.HasValue && run.CompletedAtUtc >= run.StartedAtUtc)
            .AverageAsync(run => (double?)(run.CompletedAtUtc!.Value - run.StartedAtUtc!.Value).TotalSeconds, ct);
        var last = await query.OrderByDescending(run => run.CreatedAtUtc).ThenByDescending(run => run.Id)
            .Select(run => new JobRunStatsLastExecutionDto((ulong)run.Id, run.CreatedAtUtc, (JobRunStatusDto)run.Status)).FirstOrDefaultAsync(ct);

        int Count(JobRunState state) => outcomes.Where(row => row.Status == (int)state).Sum(row => row.Count);
        var buckets = new[] { from, week2, week3, week4 }.Select((date, index) => new JobRunStatsBucketDto(date,
            outcomes.Where(row => row.Bucket == index && row.Status == (int)JobRunState.Succeeded).Sum(row => row.Count),
            outcomes.Where(row => row.Bucket == index && row.Status is >= (int)JobRunState.Failed and <= (int)JobRunState.TimedOut)
                .Sum(row => row.Count))).ToArray();
        return Results.Ok(new JobRunStatsDto(from, to, outcomes.Sum(row => row.Count), Count(JobRunState.Succeeded),
            Count(JobRunState.Failed), Count(JobRunState.Cancelled), Count(JobRunState.TimedOut), Count(JobRunState.Unknown),
            Count(JobRunState.Pending) + Count(JobRunState.Running), duration, last, buckets));
    }
}
