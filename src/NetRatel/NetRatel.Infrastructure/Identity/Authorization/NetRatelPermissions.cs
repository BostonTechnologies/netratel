using System.Collections.Frozen;

namespace NetRatel.Infrastructure.Identity.Authorization;

/// <summary>Stable permission vocabulary for product authorization.</summary>
public static class NetRatelPermissions
{
    public const string TenantAdministration = "tenant.admin";
    public const string UserRoleAdministration = "identity.admin";
    public const string ClientManagement = "client.manage";
    public const string ClientRead = "client.read";
    public const string ClientCreate = "client.create";
    public const string ClientUpdate = "client.update";
    public const string ClientDelete = "client.delete";
    public const string TelemetryRead = "telemetry.read";
    public const string MetricHistoryRead = "metrics.history.read";
    public const string MonitoringRead = "monitoring.read";
    public const string MonitoringManage = "monitoring.manage";
    public const string MonitoringAcknowledge = "monitoring.ack";
    public const string MonitoringClear = "monitoring.clear";
    public const string MonitoringBypass = "monitoring.bypass";
    public const string MonitoringAllTargets = "monitoring.targets.all";
    public const string AlertRead = "monitoring.alert.read";
    public const string AlertHistoryRead = "monitoring.alert.history.read";
    public const string SensorRead = "sensor.read";
    public const string SensorHistoryRead = "sensor.history.read";
    public const string SensorManage = "sensor.manage";
    public const string SensorRun = "sensor.run";
    public const string SensorTargetPolicyManage = "sensor.target-policy.manage";
    public const string ScriptEdit = "script.edit";
    public const string ScriptExecute = "script.execute";
    public const string JobManagement = "job.manage";
    public const string JobRead = "job.read";
    public const string TerminalAccess = "terminal.access";
    public const string FileRead = "file.read";
    public const string FileWrite = "file.write";
    public const string FileDelete = "file.delete";
    public const string RemoteSupport = "remote-support.access";
    public const string RemoteSupportControl = "remote-support.control";
    public const string RemoteSupportPaste = "remote-support.paste";
    public const string RemoteSupportVoice = "remote-support.attended-voice";
    public const string ManagedMicrophone = "remote-support.managed-microphone";
    public const string ManagedRemoteAccess = "remote-support.windows-sign-in";
    public const string RemoteSupportManagedDesktop = "remote-support.managed-desktop";
    public const string RemoteSupportManagedDesktopControl = "remote-support.managed-desktop-control";
    public const string ComputerUseView = "computer-use.view";
    public const string ComputerUseControl = "computer-use.control";
    public const string SecretUse = "secret.use";
    public const string SecretBrowse = "secret.browse";
    public const string SecretReveal = "secret.reveal";
    public const string SecretManage = "secret.manage";
    public const string SecretProviderAdministration = "secret.provider.admin";
    public const string CredentialProfileManagement = "credential.profile.manage";
    public const string RunAs = "execution.run-as";
    public const string EventDeliveryManage = "event-delivery.manage";
    public const string AuditRead = "audit.read";
    public const string IntegrationManagement = "integration.manage";
    public const string ArtifactPublication = "artifact.publish";
    public const string McpPolicyAdministration = "mcp.policy.admin";
    public const string McpDiscoveryRead = "mcp.discovery.read";
    public const string McpClusterRead = "mcp.cluster.read";
    public const string McpConnectivityRead = "mcp.connectivity.read";
    public const string McpConnectivityTest = "mcp.connectivity.test";
    public const string FlowRead = "flow.read";
    public const string FlowEdit = "flow.edit";
    public const string FlowDelete = "flow.delete";
    public const string FlowPublish = "flow.publish";
    public const string FlowExecute = "flow.execute";

    public static IReadOnlySet<string> All { get; } = NetRatelPermissionCatalog.ById.Keys
        .ToFrozenSet(StringComparer.Ordinal);
}
