using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Endpoints;

public static partial class JobEndpoints
{
    internal static Task<IResult> QueryDefinitionsAsync(HttpContext http, [FromServices] OrchestratorDbContext db,
        [FromServices] IEffectiveAccessService access, int? tenantId, string? search, ClientEnvironment? environment,
        int page = 0, int pageSize = 50, CancellationToken ct = default) =>
        QueryDefinitionPageAsync(http, db, access, tenantId, search, environment, page, pageSize, false, ct);

    internal static async Task<IResult> QueryDefinitionPageAsync(HttpContext http, OrchestratorDbContext db, IEffectiveAccessService access,
        int? tenantId, string? search, ClientEnvironment? environment, int page, int pageSize, bool canonicalOnly, CancellationToken ct)
    {
        if (tenantId is <= 0 || search?.Length > 512 || (environment is { } env && !Enum.IsDefined(env)) ||
            page < 0 || pageSize is < 1 or > 100 || page > int.MaxValue / pageSize)
            return Results.BadRequest(new { code = "job_definition_query_invalid" });

        var authorized = await access.GetAuthorizedTenantIdsAsync(http.User, NetRatelPermissions.JobManagement, ct);
        var readable = (!canonicalOnly || tenantId.HasValue) && authorized is not null
            ? await access.GetAuthorizedTenantIdsAsync(http.User, NetRatelPermissions.JobRead, ct) : [];
        var tenantQuery = db.Tenants.AsNoTracking();
        var jobs = db.Jobs.AsNoTracking();
        if (canonicalOnly)
        {
            if (tenantId.HasValue) tenantQuery = tenantQuery.Where(tenant => tenant.Id == tenantId);
            jobs = CanonicalJobs(db);
        }
        if (authorized is not null)
        {
            if (readable is not null)
            {
                var visibleTenants = authorized.Concat(readable).Distinct().ToArray();
                tenantQuery = tenantQuery.Where(tenant => visibleTenants.Contains(tenant.Id));
            }
            var canonical = CanonicalJobs(db);
            jobs = jobs.Where(job => job.TenantId.HasValue && (authorized.Contains(job.TenantId.Value) ||
                (readable == null || readable.Contains(job.TenantId.Value)) && canonical.Any(candidate => candidate.Id == job.Id)));
        }

        var tenants = await tenantQuery.OrderBy(tenant => tenant.Name).ThenBy(tenant => tenant.Id)
            .Select(tenant => new JobDefinitionTenant(tenant.Id, tenant.Name) { CanManage = authorized == null || authorized.Contains(tenant.Id) }).ToArrayAsync(ct);
        if (tenantId.HasValue) jobs = jobs.Where(job => job.TenantId == tenantId);
        if (environment is { } selected)
        {
            // The environment is persisted as a numeric execution option. The legacy column is text
            // and can contain definitions older than the JSON format, so querying it must tolerate invalid JSON.
            var pattern = "[,{][[:space:]]*\"executionEnvironment\"[[:space:]]*:[[:space:]]*" + (int)selected + "[[:space:]]*[,}]";
            if (!db.Database.IsNpgsql()) pattern = pattern.Replace("[[:space:]]", "\\s", StringComparison.Ordinal);
            jobs = jobs.Where(job => job.OptionsJson != null && Regex.IsMatch(job.OptionsJson, pattern));
        }

        if (!string.IsNullOrWhiteSpace(search))
            jobs = SearchDefinitionQuery(db, jobs, tenantQuery, search.Trim().ToLowerInvariant());

        var folders = await jobs.GroupBy(job => new { job.TenantId, job.FolderPath })
            .OrderBy(folder => folder.Key.TenantId).ThenBy(folder => folder.Key.FolderPath)
            .Select(folder => new JobDefinitionFolderCount(folder.Key.TenantId, folder.Key.FolderPath, folder.Count()))
            .ToArrayAsync(ct);
        var items = await jobs.OrderBy(job => job.TenantId).ThenBy(job => job.FolderPath).ThenBy(job => job.Name)
            .ThenBy(job => job.Id).Skip(page * pageSize).Take(pageSize)
            .Select(job => new JobDefinitionListItem((ulong)job.Id, job.TenantId, job.FolderPath, job.Name, job.Description,
                job.ScheduleActivation, job.AgentId != null || job.TargetJson != null)
            { CanManage = authorized == null || job.TenantId.HasValue && authorized.Contains(job.TenantId.Value) })
            .ToArrayAsync(ct);
        var allTenants = (!canonicalOnly || tenantId is null) && (authorized is null || tenants.Length > 1);
        return Results.Ok(new JobDefinitionPage(items, folders, tenants, allTenants, folders.Sum(folder => folder.Count)));
    }

    internal static IQueryable<JobDefinition> CanonicalJobs(OrchestratorDbContext db) => db.Jobs.AsNoTracking()
        .Where(job => db.Tenants.Any(tenant => tenant.Id == job.TenantId) && !db.McpOperatorJobs.Any(owner => owner.JobId == job.Id) &&
            !db.DevelopmentMcpMarkerJobs.Any(owner => owner.JobId == job.Id));

    internal static async Task<IResult> ReadCanonicalDefinitionAsync(ulong id, int tenantId, bool details, HttpContext http,
        OrchestratorDbContext db, IEffectiveAccessService access, CancellationToken ct)
    {
        if (!await CanManageAsync(http, access, tenantId, ct) ||
            !await CanonicalJobs(db).AnyAsync(job => job.Id == (long)id && job.TenantId == tenantId, ct))
            return Results.NotFound(new { code = "job_not_found" });
        var jobs = http.RequestServices.GetRequiredService<IJobDefinitionService>();
        var detail = details ? await jobs.GetDetailsAsync(id, ct) : null;
        var job = details ? detail?.Job : await jobs.GetAsync(id, ct);
        if (job?.TenantId != tenantId) return Results.NotFound(new { code = "job_not_found" });
        var tenants = await db.Tenants.AsNoTracking().Where(tenant => tenant.Id == tenantId).ToDictionaryAsync(tenant => tenant.Id, tenant => tenant.Name, ct);
        var agents = await db.Agents.AsNoTracking().Where(agent => agent.TenantId == tenantId && agent.Id == job.AgentId).ToDictionaryAsync(agent => agent.Id, ct);
        var dto = MapJob(job, tenants, agents);
        if (detail is null) return Results.Ok(dto);
        var browse = await access.AuthorizeAsync(http.User, NetRatelPermissions.SecretBrowse, tenantId, ct);
        return Results.Ok(new JobWithDetailsDto(dto, detail.Steps.Select(MapStep).ToList(), detail.Params.Select(parameter => MapParam(parameter, browse)).ToList()));
    }

    private static IQueryable<JobDefinition> SearchDefinitionQuery(OrchestratorDbContext db,
        IQueryable<JobDefinition> jobs, IQueryable<Tenant> tenants, string term) => jobs.Where(job =>
        job.Name.ToLower().Contains(term) || job.FolderPath.ToLower().Contains(term) ||
        (job.Description != null && job.Description.ToLower().Contains(term)) ||
        tenants.Any(tenant => tenant.Id == job.TenantId && tenant.Name.ToLower().Contains(term)) ||
        db.Agents.Any(agent => agent.TenantId == job.TenantId &&
            (job.AgentId == agent.Id || job.TargetJson != null && job.TargetJson.ToLower().Contains(agent.Id.ToString())) &&
            ((agent.Name ?? "").ToLower().Contains(term) || (agent.FriendlyName ?? "").ToLower().Contains(term) ||
                agent.Id.ToString().Contains(term))) ||
        db.ExecutionGroups.Any(group => group.TenantId == job.TenantId && job.TargetJson != null &&
            job.TargetJson.ToLower().Contains(group.Id.ToString()) && group.Name.ToLower().Contains(term)));
}
