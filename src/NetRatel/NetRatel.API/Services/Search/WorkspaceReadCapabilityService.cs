using System.Security.Claims;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Services.Monitoring;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Services.Search;

internal static class WorkspaceReadCapabilityService
{
    public static async Task<WorkspaceReadCapabilities> ReadAsync(ClaimsPrincipal user, IEffectiveAccessService access, CancellationToken ct)
    {
        var snapshot = await access.GetSnapshotAsync(user, null, ct).ConfigureAwait(false);
        if (snapshot.IsInstanceAdministrator || snapshot.IsLegacyOperator)
            return new(["tenants", "clients", "scripts", "jobs", "requests", "automation", "tasks", "alerts", "flows", "investigations"],
                Dashboard: true, Monitoring: true, Sensors: true)
            { AccessAdministration = true, IntegrationAdministration = true, NetclawConfiguration = true,
                HostSetupApproval = snapshot.IsInstanceAdministrator, Notifications = true, TenantMetricsAdministration = true };

        var fleet = await HasResourcesAsync(NetRatelPermissions.ClientRead).ConfigureAwait(false);
        var managesJobs = await HasTenantAsync(NetRatelPermissions.JobManagement).ConfigureAwait(false);
        var jobs = managesJobs || await HasTenantAsync(NetRatelPermissions.JobRead).ConfigureAwait(false);
        var flows = await HasTenantAsync(NetRatelPermissions.FlowRead).ConfigureAwait(false);
        var monitor = await HasTenantAsync(NetRatelPermissions.MonitoringRead).ConfigureAwait(false);
        var alertAccess = await SearchAlertAccess.ReadAsync(user, access, ct).ConfigureAwait(false);
        var sensors = await HasResourcesAsync(NetRatelPermissions.SensorRead, AccessResourceKind.Sensor).ConfigureAwait(false) ||
            await HasResourcesAsync(NetRatelPermissions.SensorHistoryRead, AccessResourceKind.Sensor).ConfigureAwait(false);
        var metrics = await HasResourcesAsync(NetRatelPermissions.MetricHistoryRead).ConfigureAwait(false);
        var aiOps = await HasTenantAsync(NetRatelPermissions.TelemetryRead).ConfigureAwait(false);
        var scriptWrite = await ScriptLibraryAuthorization.WriteAsync(user, access, ct).ConfigureAwait(false);
        var scripts = await ScriptLibraryAuthorization.ReadAsync(user, access, scriptWrite, ct).ConfigureAwait(false);

        var sections = new List<string>();
        if (fleet) sections.Add("clients");
        if (scripts.IncludeShared || scripts.TenantIds is not { Length: 0 }) sections.Add("scripts");
        if (jobs) sections.Add("jobs");
        if (managesJobs) sections.AddRange(["requests", "tasks"]);
        if (managesJobs || flows) sections.Add("automation");
        if (alertAccess.CanSearch) sections.Add("alerts");
        if (flows) sections.Add("flows");
        if (aiOps) sections.Add("investigations");
        var dashboard = fleet || jobs || monitor || alertAccess.HasActive;
        if (!dashboard && flows)
        {
            var flowTenants = await access.GetAuthorizedTenantIdsAsync(user, NetRatelPermissions.FlowRead, ct).ConfigureAwait(false);
            var scriptTenants = await access.GetAuthorizedTenantIdsAsync(user, NetRatelPermissions.ScriptExecute, ct).ConfigureAwait(false);
            dashboard = flowTenants is null ? scriptTenants is not { Length: 0 } :
                scriptTenants is null ? flowTenants.Length > 0 : flowTenants.Intersect(scriptTenants).Any();
        }
        var integrations = await HasTenantAsync(NetRatelPermissions.IntegrationManagement).ConfigureAwait(false);
        return new(sections.ToArray(), dashboard, monitor || alertAccess.CanSearch || metrics, sensors)
        {
            AccessAdministration = await HasTenantAsync(NetRatelPermissions.UserRoleAdministration).ConfigureAwait(false),
            IntegrationAdministration = integrations,
            NetclawConfiguration = await HasTenantAsync(NetRatelPermissions.TenantAdministration).ConfigureAwait(false),
            Notifications = snapshot.Permissions.Contains(NetRatelPermissions.AuditRead) || integrations,
            TenantMetricsAdministration = monitor && await HasTenantAsync(NetRatelPermissions.MonitoringManage).ConfigureAwait(false)
        };

        async Task<bool> HasResourcesAsync(string permission, AccessResourceKind kind = AccessResourceKind.Client) =>
            await access.GetAuthorizedTenantResourcesAsync(user, permission, kind, ct).ConfigureAwait(false) is not { Length: 0 };
        async Task<bool> HasTenantAsync(string permission) =>
            await access.GetAuthorizedTenantIdsAsync(user, permission, ct).ConfigureAwait(false) is not { Length: 0 };
    }
}
