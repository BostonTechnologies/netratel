using NetRatel.Shared.Connectivity;

namespace NetRatel.Infrastructure.Identity.Authorization;

public sealed record IntegrationPermissionDescriptor(string Id, string Label, string Description);

/// <summary>Human-readable permission descriptions shared by the delegation API and Web editor.</summary>
public static class IntegrationPermissionCatalog
{
    public static int MaximumPermissionsPerScope => InstanceDelegable.Count;
    public static int MaximumTenantGrants => IntegrationCredentialLimits.MaximumTenantScopes * Delegable.Count;

    // Preserve the credential grant allowlist and its ordering independently of the application catalog.
    public static IReadOnlyList<IntegrationPermissionDescriptor> Delegable { get; } = Array.ConvertAll<string, IntegrationPermissionDescriptor>(
    [
        NetRatelPermissions.FlowRead,
        NetRatelPermissions.FlowDelete,
        NetRatelPermissions.FlowEdit,
        NetRatelPermissions.FlowPublish,
        NetRatelPermissions.FlowExecute,
        NetRatelPermissions.TelemetryRead,
        NetRatelPermissions.MonitoringRead,
        NetRatelPermissions.MonitoringManage,
        NetRatelPermissions.MonitoringAcknowledge,
        NetRatelPermissions.MonitoringClear,
        NetRatelPermissions.MonitoringBypass,
        NetRatelPermissions.MonitoringAllTargets,
        NetRatelPermissions.SensorRead,
        NetRatelPermissions.SensorManage,
        NetRatelPermissions.SensorRun,
        NetRatelPermissions.SensorTargetPolicyManage,
        NetRatelPermissions.FileRead,
        NetRatelPermissions.FileWrite,
        NetRatelPermissions.FileDelete,
        NetRatelPermissions.ScriptEdit,
        NetRatelPermissions.ScriptExecute,
        NetRatelPermissions.JobManagement,
        NetRatelPermissions.JobRead,
        NetRatelPermissions.TerminalAccess,
        NetRatelPermissions.ClientManagement,
        NetRatelPermissions.RemoteSupport,
        NetRatelPermissions.RemoteSupportControl,
        NetRatelPermissions.ComputerUseView,
        NetRatelPermissions.ComputerUseControl,
        NetRatelPermissions.AuditRead,
        NetRatelPermissions.SecretBrowse,
        NetRatelPermissions.SecretUse,
        NetRatelPermissions.SecretReveal,
        NetRatelPermissions.SecretManage,
        NetRatelPermissions.SecretProviderAdministration,
        NetRatelPermissions.CredentialProfileManagement,
        NetRatelPermissions.RunAs,
        NetRatelPermissions.EventDeliveryManage,
        NetRatelPermissions.ArtifactPublication,
        NetRatelPermissions.TenantAdministration,
        NetRatelPermissions.UserRoleAdministration,
        NetRatelPermissions.McpDiscoveryRead,
        NetRatelPermissions.McpConnectivityRead,
        NetRatelPermissions.McpConnectivityTest,
        NetRatelPermissions.McpPolicyAdministration,
    ], id =>
    {
        var permission = NetRatelPermissionCatalog.ById[id];
        return new(permission.Id, permission.Label, permission.Description);
    });

    // Cluster topology is opt-in at instance scope. Existing unrestricted
    // tenant and server grants must not acquire it during catalog sync.
    public static IReadOnlyList<IntegrationPermissionDescriptor> InstanceDelegable { get; } =
        [.. Delegable, new(NetRatelPermissions.McpClusterRead,
            NetRatelPermissionCatalog.ById[NetRatelPermissions.McpClusterRead].Label,
            NetRatelPermissionCatalog.ById[NetRatelPermissions.McpClusterRead].Description)];

    public static IntegrationCredentialLimits Limits { get; } =
        new(IntegrationCredentialLimits.MaximumTenantScopes, MaximumPermissionsPerScope, MaximumTenantGrants,
            IntegrationCredentialLimits.MaximumAccountRequestBytes);

    internal static bool IsDelegable(string? permission) => InstanceDelegable.Any(entry => entry.Id == permission);
}
