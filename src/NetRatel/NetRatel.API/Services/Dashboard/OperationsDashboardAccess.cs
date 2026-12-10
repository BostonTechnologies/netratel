using System.Security.Claims;
using NetRatel.API.Services.Monitoring;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Services.Dashboard;

internal sealed record OperationsDashboardAccess(Guid[]? Fleet, MonitoringResourceFilter Alerts,
    bool TenantMonitoring, bool RecentJobs, bool Deliveries)
{
    public bool CanReadFleet => Fleet is not { Length: 0 };
    public bool CanReadAlerts => TenantMonitoring || Alerts.Clients is not { Length: 0 } || Alerts.Sensors is not { Length: 0 };
    public bool CanOpen => CanReadFleet || CanReadAlerts || RecentJobs || Deliveries;

    public static async Task<OperationsDashboardAccess> ReadAsync(IEffectiveAccessService access, ClaimsPrincipal user,
        int tenantId, CancellationToken ct)
    {
        var fleet = await access.GetAuthorizedResourceIdsAsync(user, NetRatelPermissions.ClientRead, tenantId,
            AccessResourceKind.Client, ct).ConfigureAwait(false);
        var monitoring = await access.AuthorizeAsync(user, NetRatelPermissions.MonitoringRead, tenantId, ct).ConfigureAwait(false);
        var alerts = await MonitoringAlertAccess.ForTenantAsync(access, user, tenantId, NetRatelPermissions.AlertRead, ct).ConfigureAwait(false);
        var (jobs, managesJobs) = await ReadJobPermissionsAsync(access, user, tenantId, ct).ConfigureAwait(false);
        var deliveries = await access.AuthorizeAsync(user, NetRatelPermissions.FlowRead, tenantId, ct).ConfigureAwait(false) &&
            (monitoring || managesJobs || await access.AuthorizeAsync(user, NetRatelPermissions.ScriptExecute, tenantId, ct).ConfigureAwait(false));
        return new(fleet, alerts, monitoring, jobs, deliveries);
    }

    public static async Task<(bool CanRead, bool CanManage)> ReadJobPermissionsAsync(IEffectiveAccessService access,
        ClaimsPrincipal user, int tenantId, CancellationToken ct)
    {
        var canManage = await access.AuthorizeAsync(user, NetRatelPermissions.JobManagement, tenantId, ct).ConfigureAwait(false);
        var canRead = canManage || await access.AuthorizeAsync(user, NetRatelPermissions.JobRead, tenantId, ct).ConfigureAwait(false);
        return (canRead, canManage);
    }

    public static async Task<int[]?> TenantIdsAsync(IEffectiveAccessService access, ClaimsPrincipal user, CancellationToken ct)
    {
        var fleet = await access.GetAuthorizedTenantResourcesAsync(user, NetRatelPermissions.ClientRead, AccessResourceKind.Client, ct).ConfigureAwait(false);
        if (fleet is null) return null;
        var monitors = await access.GetAuthorizedTenantIdsAsync(user, NetRatelPermissions.MonitoringRead, ct).ConfigureAwait(false);
        if (monitors is null) return null;
        var clients = await access.GetAuthorizedTenantResourcesAsync(user, NetRatelPermissions.AlertRead, AccessResourceKind.Client, ct).ConfigureAwait(false);
        if (clients is null) return null;
        var sensors = await MonitoringAlertAccess.SensorTenantsAsync(access, user, NetRatelPermissions.AlertRead, ct).ConfigureAwait(false);
        if (sensors is null) return null;
        var jobManagers = await access.GetAuthorizedTenantIdsAsync(user, NetRatelPermissions.JobManagement, ct).ConfigureAwait(false);
        if (jobManagers is null) return null;
        var jobReaders = await access.GetAuthorizedTenantIdsAsync(user, NetRatelPermissions.JobRead, ct).ConfigureAwait(false);
        if (jobReaders is null) return null;
        var flows = await access.GetAuthorizedTenantIdsAsync(user, NetRatelPermissions.FlowRead, ct).ConfigureAwait(false);
        var scripts = await access.GetAuthorizedTenantIdsAsync(user, NetRatelPermissions.ScriptExecute, ct).ConfigureAwait(false);
        var deliveries = flows is null ? scripts : scripts is null ? flows : flows.Intersect(scripts);
        return deliveries is null ? null : fleet.Select(tenant => tenant.TenantId).Concat(monitors)
            .Concat(clients.Select(tenant => tenant.TenantId)).Concat(sensors.Select(tenant => tenant.TenantId))
            .Concat(jobManagers).Concat(jobReaders).Concat(deliveries).Distinct().ToArray();
    }
}
