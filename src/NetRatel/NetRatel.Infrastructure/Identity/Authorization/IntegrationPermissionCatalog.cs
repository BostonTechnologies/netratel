using NetRatel.Shared.Connectivity;

namespace NetRatel.Infrastructure.Identity.Authorization;

public sealed record IntegrationPermissionDescriptor(string Id, string Label, string Description);

/// <summary>Human-readable permission descriptions shared by the delegation API and Web editor.</summary>
public static class IntegrationPermissionCatalog
{
    public static int MaximumPermissionsPerScope => Delegable.Count;
    public static int MaximumTenantGrants => IntegrationCredentialLimits.MaximumTenantScopes * MaximumPermissionsPerScope;

    public static IReadOnlyList<IntegrationPermissionDescriptor> Delegable { get; } =
    [
        new(NetRatelPermissions.FlowRead, "Read flows", "View tenant flow drafts, published versions and run history."),
        new(NetRatelPermissions.FlowDelete, "Delete flows", "Disable and logically delete tenant flows, retaining history under the existing retention policy. Separate from editing."),
        new(NetRatelPermissions.FlowEdit, "Edit flows", "Create, clone and change inert tenant flow drafts."),
        new(NetRatelPermissions.FlowPublish, "Publish flows", "Publish immutable tenant flow definition versions."),
        new(NetRatelPermissions.FlowExecute, "Execute flows", "Bind and execute approved published tenant flows."),
        new(NetRatelPermissions.TelemetryRead, "Read telemetry", "View status and performance information."),
        new(NetRatelPermissions.MonitoringRead, "Read monitoring", "View rules and alert episodes within the granted tenant."),
        new(NetRatelPermissions.MonitoringManage, "Manage monitoring", "Create or change rules and static target groups within the granted tenant."),
        new(NetRatelPermissions.MonitoringAcknowledge, "Acknowledge alerts", "Acknowledge an active monitoring occurrence."),
        new(NetRatelPermissions.MonitoringClear, "Clear alerts", "Close an active occurrence with an audited reason and require a new breach window."),
        new(NetRatelPermissions.MonitoringBypass, "Silence monitoring", "Create or revoke an audited scoped monitoring silence."),
        new(NetRatelPermissions.MonitoringAllTargets, "Monitor all tenant clients", "Select every eligible tenant client, including future registrations."),
        new(NetRatelPermissions.SensorRead, "Read sensors", "View synthetic sensor definitions, state and retained history within the granted tenant."),
        new(NetRatelPermissions.SensorManage, "Manage sensors", "Create, edit, pause and delete sensors under the tenant target policy."),
        new(NetRatelPermissions.SensorRun, "Run sensors", "Schedule or test typed probes against explicitly approved tenant targets."),
        new(NetRatelPermissions.SensorTargetPolicyManage, "Approve sensor targets", "Create and revoke exact tenant sensor target and credential approvals."),
        new(NetRatelPermissions.FileRead, "Read files", "Browse and download permitted files."),
        new(NetRatelPermissions.FileWrite, "Write files", "Upload or change permitted files."),
        new(NetRatelPermissions.FileDelete, "Delete files", "Remove permitted files."),
        new(NetRatelPermissions.ScriptEdit, "Edit scripts", "Create or change scripts."),
        new(NetRatelPermissions.ScriptExecute, "Run scripts", "Execute permitted scripts on authorized targets."),
        new(NetRatelPermissions.JobManagement, "Manage jobs", "Create and manage scheduled work."),
        new(NetRatelPermissions.TerminalAccess, "Use terminal", "Open a terminal on authorized clients."),
        new(NetRatelPermissions.ClientManagement, "Manage clients", "Change client enrollment and settings."),
        new(NetRatelPermissions.RemoteSupport, "Use remote support", "Start authorized remote support sessions."),
        new(NetRatelPermissions.RemoteSupportControl, "Control a remote desktop", "Request locally approved keyboard and mouse control in an attended session."),
        new(NetRatelPermissions.ComputerUseView, "Observe computer use", "Inspect exact interactive windows through the opted-in computer-use provider; also requires remote support access."),
        new(NetRatelPermissions.ComputerUseControl, "Control computer use", "Perform reviewed, bounded actions in an owned computer-use session; also requires remote support access."),
        new(NetRatelPermissions.AuditRead, "Read audit history", "View recorded activity."),
        new(NetRatelPermissions.SecretBrowse, "Browse secret metadata", "List provider and secret names, field names and versions in the granted tenant."),
        new(NetRatelPermissions.SecretUse, "Use secrets", "Use configured secrets without revealing their values."),
        new(NetRatelPermissions.SecretReveal, "Reveal secrets", "Read secret values where authorized."),
        new(NetRatelPermissions.SecretManage, "Manage secrets", "Create, update and delete secrets in the granted scope."),
        new(NetRatelPermissions.SecretProviderAdministration, "Administer secret providers", "Save or rotate tenant provider connections, test them and select the default."),
        new(NetRatelPermissions.CredentialProfileManagement, "Manage credential profiles", "Set approved client targets and OS accounts for saved credentials."),
        new(NetRatelPermissions.RunAs, "Run as a saved account", "Use an admitted credential profile when a job or terminal can launch with that OS identity."),
        new(NetRatelPermissions.EventDeliveryManage, "Manage event delivery", "Retry or disable delivery of visible events with an instance grant."),
        new(NetRatelPermissions.ArtifactPublication, "Publish artifacts", "Publish client artifacts."),
        new(NetRatelPermissions.TenantAdministration, "Administer tenant", "Change tenant-level settings and authority."),
        new(NetRatelPermissions.UserRoleAdministration, "Manage identities", "Change user and role assignments."),
        new(NetRatelPermissions.McpDiscoveryRead, "Discover MCP capabilities", "List the MCP operations permitted by this credential."),
        new(NetRatelPermissions.McpConnectivityRead, "Inspect MCP connectivity", "Inspect redacted server-owned connectivity configuration and prepare a probe preview without sending it."),
        new(NetRatelPermissions.McpConnectivityTest, "Test MCP connectivity", "Confirm one bounded probe to the server-owned destination; also requires connectivity inspection and the reviewed control-plane policy."),
        new(NetRatelPermissions.McpPolicyAdministration, "Manage MCP policy", "Change MCP operation policy.")
    ];

    public static IntegrationCredentialLimits Limits { get; } =
        new(IntegrationCredentialLimits.MaximumTenantScopes, MaximumPermissionsPerScope, MaximumTenantGrants,
            IntegrationCredentialLimits.MaximumAccountRequestBytes);
}
