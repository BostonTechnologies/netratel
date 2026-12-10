using System.Collections.Immutable;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Monitoring;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Services.Dashboard;

public sealed class OperationsRecentJobsService(IEffectiveAccessService access, IServiceScopeFactory scopes)
{
    public async Task<ImmutableArray<OperationsRecentJobDto>> ReadAsync(int tenantId, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        ValidateTenant(tenantId);
        var (canRead, manages) = await OperationsDashboardAccess.ReadJobPermissionsAsync(access, user, tenantId, cancellationToken).ConfigureAwait(false);
        if (!canRead) throw new MonitoringApiException(403, "job_permission_required");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var definitions = manages
            ? db.Jobs.IgnoreQueryFilters().AsNoTracking()
            : NetRatel.API.Endpoints.JobEndpoints.CanonicalJobs(db);
        var rows = await (from run in db.JobRuns.AsNoTracking()
                          join job in definitions on run.JobId equals job.Id into matchingDefinitions
                          from job in matchingDefinitions.DefaultIfEmpty()
                          where run.TenantId == tenantId && run.ParentRunId == null
                              && (manages || job != null && job.TenantId == tenantId)
                          orderby run.CreatedAtUtc descending, run.Id descending
                          select new { run.Id, run.JobId, run.AgentId, run.Status,
                              StartedAtUtc = run.StartedAtUtc ?? run.CreatedAtUtc,
                              JobName = job != null && job.TenantId == run.TenantId ? job.Name : "Job unavailable" })
            .Take(6).ToListAsync(cancellationToken).ConfigureAwait(false);
        var visible = await access.GetAuthorizedResourceIdsAsync(user, NetRatelPermissions.ClientRead, tenantId,
            AccessResourceKind.Client, cancellationToken).ConfigureAwait(false);
        var clientIds = rows.Select(row => row.AgentId).OfType<Guid>().Where(id => visible is null || visible.Contains(id));
        var identities = (await MonitoringIdentityProjection.ReadAsync(db, tenantId, clientIds, cancellationToken)
            .ConfigureAwait(false)).ToDictionary(identity => identity.AgentId);
        return rows.Select(row => new OperationsRecentJobDto(row.Id, row.JobId, row.JobName,
            row.AgentId is { } agentId ? identities.GetValueOrDefault(agentId) : null,
            (JobRunStatusDto)row.Status, row.StartedAtUtc)).ToImmutableArray();
    }

    private static void ValidateTenant(int tenantId)
    {
        if (tenantId <= 0) throw new MonitoringApiException(400, "invalid_dashboard_tenant");
    }
}
