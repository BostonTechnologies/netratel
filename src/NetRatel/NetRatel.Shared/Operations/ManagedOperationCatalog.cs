using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Netclaw;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Contracts.Scripts;
using NetRatel.Shared.Contracts.SoftwareInventory;

namespace NetRatel.Shared.Operations;

/// <summary>The closed application operations shared by CLI, HTTP MCP and stdio MCP.</summary>
public sealed record ManagedOperationDescriptor(string Tool, string Operation, string Permission,
    bool Mutation, bool AgentTarget, Type? DataType = null, string? IdProperty = null,
    bool Paged = false, bool ResourceKey = false, bool OffsetPaged = false,
    bool SequencePaged = false, bool ApprovalTarget = false, bool Searchable = false)
{
    public bool ControlPlane { get; init; }
    public bool DurableConfirmation { get; init; }
    public McpOperationAccessScope Scope => Permission switch
    {
        "monitoring.manage" when Operation == "metrics_settings" => McpOperationAccessScope.Observe,
        "client.manage" => Mutation ? McpOperationAccessScope.Execute : McpOperationAccessScope.Observe,
        "flow.execute" => McpOperationAccessScope.Execute,
        "sensor.run" => McpOperationAccessScope.Execute,
        "sensor.manage" or "sensor.target-policy.manage" => McpOperationAccessScope.Write,
        "job.manage" when DurableConfirmation => McpOperationAccessScope.Write,
        "job.manage" when Tool == "netratel_jobs" && Mutation => McpOperationAccessScope.Execute,
        "script.edit" when Mutation => McpOperationAccessScope.Write,
        "tenant.admin" when Tool == "netratel_jobs" && !Mutation => McpOperationAccessScope.Observe,
        "tenant.admin" or "artifact.publish" => McpOperationAccessScope.Admin,
        "integration.manage" when Mutation => McpOperationAccessScope.Write,
        "flow.delete" or "flow.edit" or "flow.publish" or "monitoring.manage" or "monitoring.ack" or
            "monitoring.clear" or "monitoring.bypass" => McpOperationAccessScope.Write,
        _ => McpOperationAccessScope.Observe
    };

    public IReadOnlyList<string> RequiredProperties =>
        [.. ControlPlane ? Array.Empty<string>() : ["tenantId"], .. AgentTarget ? new[] { "agentId" } : [],
            .. IdProperty is not null ? new[] { IdProperty } : [],
            .. ResourceKey ? new[] { "resourceKey" } : [],
            .. ApprovalTarget ? new[] { "callId" } : [],
            .. DataType is not null ? new[] { "data" } : []];

    public bool MonitoringQuery => Tool == "netratel_monitoring" && Operation is "series" or "events";

    public IReadOnlyList<string> AllowedProperties =>
        [.. RequiredProperties, .. DurableConfirmation ? new[] { "planToken", "idempotencyKey" } : [],
            .. Paged ? new[] { "limit", "cursor" } : [], .. Searchable ? new[] { "search" } : [],
            .. OffsetPaged ? new[] { "skip" } : [], .. SequencePaged ? new[] { "after" } : [],
            .. MonitoringQuery ? new[] { "view", "clientId", "severity", "text", "fromUtc", "toExclusiveUtc", "sort" } : []];

    public IReadOnlyList<string> AdditionalPermissions => (Tool, Operation) switch
    {
        ("netratel_ai", "create" or "archive") => ["telemetry.read"],
        ("netratel_ai", "send" or "respond" or "reconcile") => ["telemetry.read", "secret.use"],
        ("netratel_flows", "support_groups" or "incident_deliveries_resolve") => ["secret.use"],
        ("netratel_flows", "incident_templates" or "preview_incident_template" or "test_incident_connector" or "connector_readiness") => ["flow.execute", "secret.use"],
        ("netratel_flows", "set_support_group" or "set_incident_connector") => ["flow.read", "secret.use"],
        ("netratel_flows", "connector_impact") => ["flow.read"],
        ("netratel_monitoring", "flow_binding") => ["flow.read"],
        ("netratel_monitoring", "follow_active") => ["flow.read", "flow.execute"],
        ("netratel_secrets", "profiles") => ["secret.use", "execution.run-as"],
        ("netratel_sensors", "rebind_authority") => ["sensor.read", "sensor.run"],
        ("netratel_jobs", "definition_link_script") => ["script.execute"],
        _ => []
    };

    public bool RequiresOnlineClient => Tool == "netratel_services" && Operation is "refresh" or "control";
}

public static class ManagedOperationCatalog
{
    public const int MaximumRequestBytes = 196608;
    public const int MaximumEnvelopeBytes = MaximumRequestBytes + 64;
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter() },
        MaxDepth = 48
    };

    public static IReadOnlyList<ManagedOperationDescriptor> Operations { get; } =
    [
        new("netratel_cluster", "overview", "mcp.cluster.read", false, false) { ControlPlane = true },
        new("netratel_cluster", "nodes", "mcp.cluster.read", false, false, typeof(ClusterPage)) { ControlPlane = true },
        new("netratel_cluster", "node", "mcp.cluster.read", false, false, typeof(ClusterNodeQuery)) { ControlPlane = true },
        new("netratel_cluster", "akka", "mcp.cluster.read", false, false, typeof(ClusterPage)) { ControlPlane = true },
        new("netratel_cluster", "database", "mcp.cluster.read", false, false, typeof(ClusterPage)) { ControlPlane = true },
        new("netratel_cluster", "workloads", "mcp.cluster.read", false, false, typeof(ClusterPage)) { ControlPlane = true },
        new("netratel_cluster", "inventory", "mcp.cluster.read", false, false, typeof(ClusterPage)) { ControlPlane = true },
        new("netratel_cluster", "metrics_query", "mcp.cluster.read", false, false, typeof(ClusterMetricQuery)) { ControlPlane = true },
        new("netratel_cluster", "events", "mcp.cluster.read", false, false, typeof(ClusterEventQuery)) { ControlPlane = true },
        new("netratel_cluster", "stream_window", "mcp.cluster.read", false, false, typeof(ClusterWindowQuery)) { ControlPlane = true },
        new("netratel_client_releases", "list", "artifact.publish", false, false, typeof(ClientReleasePageQuery)) { ControlPlane = true },
        new("netratel_client_releases", "get", "artifact.publish", false, false, typeof(ClientReleaseVersionQuery)) { ControlPlane = true },
        new("netratel_client_releases", "upstream_releases", "artifact.publish", false, false, typeof(ClientReleaseUpstreamQuery)) { ControlPlane = true },
        new("netratel_client_releases", "inventory", "artifact.publish", false, false, typeof(ClientReleasePageQuery)) { ControlPlane = true },
        new("netratel_client_releases", "storage_summary", "artifact.publish", false, false) { ControlPlane = true },
        new("netratel_client_releases", "import_status", "artifact.publish", false, false, typeof(ClientReleaseImportQuery)) { ControlPlane = true },
        new("netratel_client_releases", "verify", "artifact.publish", false, false, typeof(ClientReleaseImportQuery)) { ControlPlane = true },
        new("netratel_client_releases", "download", "artifact.publish", false, false, typeof(ClientReleaseArtifactQuery)) { ControlPlane = true },
        new("netratel_client_releases", "dependencies", "artifact.publish", false, false, typeof(ClientReleaseVersionQuery)) { ControlPlane = true },
        new("netratel_client_releases", "preview_delete", "artifact.publish", false, false, typeof(ClientReleaseVersionQuery)) { ControlPlane = true },
        new("netratel_client_releases", "deletion_status", "artifact.publish", false, false) { ControlPlane = true },
        new("netratel_client_releases", "retention_preview", "artifact.publish", false, false, typeof(ClientReleasePageQuery)) { ControlPlane = true },
        new("netratel_client_releases", "import", "artifact.publish", true, false, typeof(ClientReleaseImportIntent)) { ControlPlane = true, DurableConfirmation = true },
        new("netratel_client_releases", "approve", "artifact.publish", true, false, typeof(ClientReleaseApproveIntent)) { ControlPlane = true, DurableConfirmation = true },
        new("netratel_client_releases", "enable", "artifact.publish", true, false, typeof(ClientReleaseRuntimeIntent)) { ControlPlane = true, DurableConfirmation = true },
        new("netratel_client_releases", "disable", "artifact.publish", true, false, typeof(ClientReleaseRuntimeIntent)) { ControlPlane = true, DurableConfirmation = true },
        new("netratel_client_releases", "confirm_delete", "artifact.publish", true, false, typeof(ClientReleaseDeleteIntent)) { ControlPlane = true, DurableConfirmation = true },
        new("netratel_client_releases", "retention_apply", "artifact.publish", true, false, typeof(ClientReleaseRetentionIntent)) { ControlPlane = true, DurableConfirmation = true },
        new("netratel_secrets", "connections", "secret.browse", false, false),
        new("netratel_secrets", "browse", "secret.browse", false, false, typeof(SecretBrowseQuery), "connectionId"),
        new("netratel_secrets", "entry", "secret.browse", false, false, typeof(SecretEntryMetadataQuery), "connectionId"),
        new("netratel_secrets", "profiles", "secret.browse", false, false),
        new("netratel_execution_groups", "list", "tenant.admin", false, false, typeof(JobTargetDirectoryRequest)),
        new("netratel_execution_groups", "get", "tenant.admin", false, false, IdProperty: "groupId"),
        new("netratel_execution_groups", "create", "tenant.admin", true, false, typeof(ExecutionGroupWriteDto)),
        new("netratel_execution_groups", "update", "tenant.admin", true, false, typeof(ExecutionGroupWriteDto), "groupId"),
        new("netratel_execution_groups", "delete", "tenant.admin", true, false, typeof(ExecutionGroupDeleteRequest), "groupId"),
        new("netratel_execution_groups", "membership", "tenant.admin", true, false, typeof(ExecutionGroupMembershipWriteDto), "groupId"),
        new("netratel_job_targets", "properties", "job.manage", false, false),
        new("netratel_job_targets", "groups", "job.manage", false, false, typeof(JobTargetDirectoryRequest)),
        new("netratel_job_targets", "group", "job.manage", false, false, IdProperty: "groupId"),
        new("netratel_job_targets", "nodes", "job.manage", false, false, typeof(JobTargetDirectoryRequest)),
        new("netratel_job_targets", "identities", "job.manage", false, false, typeof(JobTargetIdentitiesRequest)),
        new("netratel_job_targets", "preview", "job.manage", false, false, typeof(JobNodePreviewRequest)),
        new("netratel_job_targets", "resolve_preview", "job.manage", false, false, typeof(JobTargetPreviewRequest)),
        new("netratel_job_targets", "validate", "job.manage", false, false, typeof(JobNodePreviewRequest)),
        new("netratel_jobs", "job_retention_settings", "tenant.admin", false, false),
        new("netratel_jobs", "job_retention_status", "tenant.admin", false, false),
        new("netratel_jobs", "job_retention_preview", "tenant.admin", false, false, typeof(JobRetentionPreviewRequest)),
        new("netratel_jobs", "save_job_retention_settings", "tenant.admin", true, false, typeof(SaveJobRetentionPolicy)),
        new("netratel_jobs", "schedule_preview", "job.manage", false, false, typeof(JobScheduleDto)),
        new("netratel_jobs", "schedule_get", "job.manage", false, false, typeof(JobScheduleHistoryRequest)),
        new("netratel_jobs", "schedule_occurrences", "job.manage", false, false, typeof(JobScheduleHistoryRequest)),
        new("netratel_jobs", "schedule_update", "job.manage", true, false, typeof(ManagedJobScheduleUpdateRequest)),
        new("netratel_jobs", "schedule_activate", "job.manage", true, false, typeof(ManagedJobScheduleActivationRequest)),
        new("netratel_jobs", "definition_list", "job.read", false, false, typeof(JobDefinitionQuery)),
        new("netratel_jobs", "definition_list_accessible", "job.manage", false, false, typeof(JobDefinitionQuery)) { ControlPlane = true },
        new("netratel_jobs", "definition_get", "job.manage", false, false, typeof(JobDefinitionReadRequest)),
        new("netratel_jobs", "definition_details", "job.manage", false, false, typeof(JobDefinitionReadRequest)),
        new("netratel_jobs", "definition_create", "job.manage", true, false, typeof(CreateInertJobDefinitionRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_update_description", "job.manage", true, false, typeof(UpdateJobDefinitionDescriptionRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_update", "job.manage", true, false, typeof(ChangeJobDefinitionMetadataRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_duplicate", "job.manage", true, false, typeof(DuplicateJobDefinitionRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_target_set", "job.manage", true, false, typeof(SetJobDefinitionTargetRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_retire", "job.manage", true, false, typeof(RetireJobDefinitionRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_link_script", "job.manage", true, false, typeof(LinkJobLibraryScriptRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_step_update", "job.manage", true, false, typeof(ChangeJobDefinitionStepRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_step_delete", "job.manage", true, false, typeof(RemoveJobDefinitionStepRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_parameter_add", "job.manage", true, false, typeof(AddJobDefinitionParameterRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_parameter_update", "job.manage", true, false, typeof(ChangeJobDefinitionParameterRequest)) { DurableConfirmation = true },
        new("netratel_jobs", "definition_parameter_delete", "job.manage", true, false, typeof(RemoveJobDefinitionParameterRequest)) { DurableConfirmation = true },
        new("netratel_scripts", "shared_list", "script.edit", false, false, typeof(ScriptLibraryListRequest)) { ControlPlane = true },
        new("netratel_scripts", "shared_get", "script.edit", false, false, typeof(ScriptLibraryReadRequest)) { ControlPlane = true },
        new("netratel_scripts", "shared_validate", "script.edit", false, false, typeof(ValidateScriptSourceRequest)) { ControlPlane = true },
        new("netratel_scripts", "tenant_list", "script.edit", false, false, typeof(ScriptLibraryListRequest)),
        new("netratel_scripts", "tenant_get", "script.edit", false, false, typeof(ScriptLibraryReadRequest)),
        new("netratel_scripts", "tenant_validate", "script.edit", false, false, typeof(ValidateScriptSourceRequest)),
        new("netratel_scripts", "shared_create", "script.edit", true, false, typeof(CreateLibrarySourceRequest)) { ControlPlane = true, DurableConfirmation = true },
        new("netratel_scripts", "shared_update", "script.edit", true, false, typeof(UpdateLibrarySourceRequest)) { ControlPlane = true, DurableConfirmation = true },
        new("netratel_scripts", "shared_delete", "script.edit", true, false, typeof(DeleteLibrarySourceRequest)) { ControlPlane = true, DurableConfirmation = true },
        new("netratel_scripts", "tenant_create", "script.edit", true, false, typeof(CreateLibrarySourceRequest)) { DurableConfirmation = true },
        new("netratel_scripts", "tenant_update", "script.edit", true, false, typeof(UpdateLibrarySourceRequest)) { DurableConfirmation = true },
        new("netratel_scripts", "tenant_delete", "script.edit", true, false, typeof(DeleteLibrarySourceRequest)) { DurableConfirmation = true },
        new("netratel_scripts", "copy_to_tenant", "script.edit", true, false, typeof(CopyLibrarySourceRequest)) { DurableConfirmation = true },
        new("netratel_software", "policy", "telemetry.read", false, false),
        new("netratel_software", "set_policy", "tenant.admin", true, false, typeof(SoftwareInventoryPolicy)),
        new("netratel_software", "status", "telemetry.read", false, true),
        new("netratel_software", "scan_status", "telemetry.read", false, true, IdProperty: "collectionId"),
        new("netratel_software", "snapshot", "telemetry.read", false, true, typeof(SoftwareInventoryQuery)),
        new("netratel_software", "refresh", "client.manage", true, true, typeof(SoftwareRefreshRequest)),
        new("netratel_software", "changes", "telemetry.read", false, true, typeof(SoftwareInventoryQuery)),
        new("netratel_software", "estate_changes", "telemetry.read", false, false, typeof(SoftwareInventoryQuery)),
        new("netratel_software", "installations", "telemetry.read", false, false, typeof(SoftwareInventoryQuery)),
        new("netratel_software", "aggregate", "telemetry.read", false, false, typeof(SoftwareInventoryQuery)),
        new("netratel_clients", "metadata", "telemetry.read", false, true),
        new("netratel_clients", "set_metadata", "client.manage", true, true, typeof(UpdateClientMetadataRequest)),
        new("netratel_services", "inventory", "telemetry.read", false, true),
        new("netratel_services", "refresh", "telemetry.read", true, true),
        new("netratel_services", "control", "client.manage", true, true, typeof(ClientServiceControlRequest)),
        new("netratel_services", "operation", "client.manage", false, true, IdProperty: "operationId"),
        new("netratel_monitoring", "permissions", "monitoring.read", false, false),
        new("netratel_sensors", "permissions", "sensor.read", false, false),
        new("netratel_sensors", "list", "sensor.read", false, false, typeof(SensorListQuery)),
        new("netratel_sensors", "get", "sensor.read", false, false, IdProperty: "sensorId"),
        new("netratel_sensors", "summary", "sensor.read", false, false),
        new("netratel_sensors", "clients", "sensor.read", false, false, Searchable: true),
        new("netratel_sensors", "published_flows", "sensor.manage", false, false),
        new("netratel_sensors", "history", "sensor.read", false, false, typeof(SensorRangeQuery), "sensorId"),
        new("netratel_sensors", "alerts", "sensor.read", false, false, IdProperty: "sensorId"),
        new("netratel_sensors", "availability", "sensor.read", false, false, typeof(SensorRangeQuery), "sensorId"),
        new("netratel_sensors", "review_target", "sensor.manage", false, false, typeof(SensorTargetReviewRequest)),
        new("netratel_sensors", "create", "sensor.manage", true, false, typeof(SensorSettings)),
        new("netratel_sensors", "update", "sensor.manage", true, false, typeof(SensorWrite), "sensorId"),
        new("netratel_sensors", "execution_authority", "sensor.manage", false, false, IdProperty: "sensorId"),
        new("netratel_sensors", "rebind_authority", "sensor.manage", true, false, typeof(SensorRebindRequest), "sensorId"),
        new("netratel_sensors", "test", "sensor.run", true, false, typeof(SensorSettings)),
        new("netratel_sensors", "run", "sensor.run", true, false, typeof(SensorRevision), "sensorId"),
        new("netratel_sensors", "pause", "sensor.manage", true, false, typeof(SensorRevision), "sensorId"),
        new("netratel_sensors", "resume", "sensor.manage", true, false, typeof(SensorRevision), "sensorId"),
        new("netratel_sensors", "clone", "sensor.manage", true, false, typeof(SensorRevision), "sensorId"),
        new("netratel_sensors", "delete", "sensor.manage", true, false, typeof(SensorRevision), "sensorId"),
        new("netratel_sensors", "target_policies", "sensor.target-policy.manage", false, false, OffsetPaged: true),
        new("netratel_sensors", "save_target_policy", "sensor.target-policy.manage", true, false, typeof(SensorTargetPolicyWrite), "policyId"),
        new("netratel_sensors", "delete_target_policy", "sensor.target-policy.manage", true, false, typeof(SensorRevision), "policyId"),
        new("netratel_monitoring", "configuration", "monitoring.read", false, false),
        new("netratel_monitoring", "summary", "monitoring.read", false, false),
        new("netratel_monitoring", "series", "monitoring.read", false, false, Paged: true),
        new("netratel_monitoring", "events", "monitoring.read", false, false, Paged: true),
        new("netratel_monitoring", "clients", "monitoring.read", false, false, Paged: true, Searchable: true),
        new("netratel_monitoring", "client_series", "monitoring.read", false, true),
        new("netratel_monitoring", "metrics_catalog", "monitoring.read", false, true, Paged: true),
        new("netratel_monitoring", "metrics_query", "monitoring.read", false, true, typeof(MetricHistoryRange)),
        new("netratel_monitoring", "metrics_status", "monitoring.read", false, false),
        new("netratel_monitoring", "metrics_settings", "monitoring.manage", false, false),
        new("netratel_monitoring", "save_metrics_settings", "monitoring.manage", true, false, typeof(MetricHistoryPolicyWrite)),
        new("netratel_monitoring", "published_flows", "monitoring.read", false, false),
        new("netratel_monitoring", "preview_targets", "monitoring.manage", false, false, typeof(MonitoringTargetPreviewRequest)),
        new("netratel_monitoring", "save_rule", "monitoring.manage", true, false, typeof(MonitoringRuleWriteDto), "ruleId"),
        new("netratel_monitoring", "flow_binding", "monitoring.read", false, false, IdProperty: "ruleId"),
        new("netratel_monitoring", "follow_active", "monitoring.manage", true, false, typeof(MonitoringFollowActiveRequest), "ruleId"),
        new("netratel_monitoring", "save_group", "monitoring.manage", true, false, typeof(MonitoringGroupWriteDto), "groupId"),
        new("netratel_monitoring", "delete_rule", "monitoring.manage", true, false, typeof(MonitoringDeleteDto), "ruleId"),
        new("netratel_monitoring", "delete_group", "monitoring.manage", true, false, typeof(MonitoringDeleteDto), "groupId"),
        new("netratel_monitoring", "save_silence", "monitoring.bypass", true, false, typeof(MonitoringBypassWriteDto), "bypassId"),
        new("netratel_monitoring", "delete_silence", "monitoring.bypass", true, false, typeof(MonitoringDeleteDto), "bypassId"),
        new("netratel_monitoring", "acknowledge", "monitoring.ack", true, true, typeof(MonitoringOperatorActionDto), "ruleId", ResourceKey: true),
        new("netratel_monitoring", "clear", "monitoring.clear", true, true, typeof(MonitoringOperatorActionDto), "ruleId", ResourceKey: true),
        new("netratel_monitoring", "acknowledge_offline", "monitoring.ack", true, false, typeof(MonitoringOperatorActionDto), "ruleId"),
        new("netratel_monitoring", "clear_offline", "monitoring.clear", true, false, typeof(MonitoringOperatorActionDto), "ruleId"),
        new("netratel_flows", "reports", "flow.read", false, false),
        new("netratel_flows", "report", "flow.read", false, false, IdProperty: "reportId"),
        new("netratel_flows", "report_revision", "flow.read", false, false, typeof(IncidentReportRevisionQuery), "reportId"),
        new("netratel_flows", "report_dependencies", "flow.read", false, false, IdProperty: "reportId"),
        new("netratel_flows", "report_fields", "flow.read", false, false, typeof(IncidentReportFieldQuery)),
        new("netratel_flows", "validate_report", "flow.read", false, false, typeof(IncidentReportPreview)),
        new("netratel_flows", "preview_report", "flow.read", false, false, typeof(IncidentReportPreview)),
        new("netratel_flows", "save_report", "flow.edit", true, false, typeof(SaveIncidentReport)),
        new("netratel_flows", "publish_report", "flow.publish", true, false, typeof(IncidentReportChange), "reportId"),
        new("netratel_flows", "retire_report", "flow.publish", true, false, typeof(IncidentReportChange), "reportId"),
        new("netratel_flows", "list", "flow.read", false, false),
        new("netratel_flows", "get", "flow.read", false, false, IdProperty: "flowId"),
        new("netratel_flows", "template", "flow.read", false, false),
        new("netratel_flows", "connectors", "flow.read", false, false),
        new("netratel_flows", "alert_template", "flow.read", false, false, typeof(FlowAlertTemplateRequest)),
        new("netratel_flows", "incident_templates", "flow.read", false, false, IdProperty: "connectorId", OffsetPaged: true),
        new("netratel_flows", "preview_incident_template", "flow.read", false, false, typeof(RatelDeskIncidentPreviewRequest), "connectorId"),
        new("netratel_flows", "support_groups", "flow.read", false, false, typeof(RatelDeskSupportGroupQuery), "connectorId"),
        new("netratel_flows", "test_incident_connector", "flow.read", false, false, IdProperty: "connectorId"),
        new("netratel_flows", "connector_readiness", "flow.read", false, false, IdProperty: "connectorId"),
        new("netratel_flows", "connector_impact", "integration.manage", false, false, IdProperty: "connectorId"),
        new("netratel_flows", "verify_incident_connector", "integration.manage", true, false, typeof(RatelDeskReadinessVerificationRequest), "connectorId"),
        new("netratel_flows", "incident_deliveries", "flow.read", false, false, typeof(IncidentDeliveryQuery)),
        new("netratel_flows", "incident_delivery_health", "flow.read", false, false),
        new("netratel_flows", "incident_delivery", "flow.read", false, false, typeof(IncidentDeliveryId)),
        new("netratel_flows", "incident_deliveries_resolve", "flow.execute", true, false, typeof(IncidentDeliveryResolutionRequest)),
        new("netratel_flows", "set_support_group", "flow.edit", true, false, typeof(FlowIncidentSupportGroupRequest), "flowId"),
        new("netratel_flows", "set_incident_connector", "flow.edit", true, false, typeof(FlowIncidentConnectorRequest), "flowId"),
        new("netratel_flows", "validate_draft_routes", "flow.read", false, false, IdProperty: "flowId"),
        new("netratel_flows", "preview_draft_routes", "flow.read", false, false, typeof(FlowDraftRoutePreviewRequest), "flowId"),
        new("netratel_flows", "publish_v2", "flow.publish", true, false, typeof(FlowRevisionRequest), "flowId"),
        new("netratel_flows", "clone_v2", "flow.edit", true, false, typeof(FlowCloneRequest), "flowId"),
        new("netratel_flows", "set_enabled_v2", "flow.edit", true, false, typeof(FlowEnabledRequest), "flowId"),
        new("netratel_flows", "validate", "flow.read", false, false, typeof(FlowGraphDto)),
        new("netratel_flows", "dry_run", "flow.read", false, false, typeof(FlowDryRunRequest)),
        new("netratel_flows", "create", "flow.edit", true, false, typeof(FlowCreateRequest)),
        new("netratel_flows", "save_draft", "flow.edit", true, false, typeof(FlowSaveDraftRequest), "flowId"),
        new("netratel_flows", "clone", "flow.edit", true, false, typeof(FlowCloneRequest), "flowId"),
        new("netratel_flows", "set_enabled", "flow.edit", true, false, typeof(FlowEnabledRequest), "flowId"),
        new("netratel_flows", "delete", "flow.delete", true, false, typeof(FlowDeleteRequest), "flowId"),
        new("netratel_flows", "publish", "flow.publish", true, false, typeof(FlowRevisionRequest), "flowId"),
        new("netratel_flows", "versions", "flow.read", false, false, IdProperty: "flowId"),
        new("netratel_flows", "version", "flow.read", false, false, IdProperty: "versionId"),
        new("netratel_flows", "runs", "flow.read", false, false, IdProperty: "flowId"),
        new("netratel_flows", "run", "flow.read", false, false, IdProperty: "runId"),
        new("netratel_ai", "connection", "telemetry.read", false, false),
        new("netratel_ai", "pair", "tenant.admin", true, false, typeof(NetclawPairRequest)),
        new("netratel_ai", "test_connection", "tenant.admin", true, false),
        new("netratel_ai", "set_enabled", "tenant.admin", true, false, typeof(NetclawEnabledRequest)),
        new("netratel_ai", "clients", "telemetry.read", false, false),
        new("netratel_ai", "list", "telemetry.read", false, false, OffsetPaged: true),
        new("netratel_ai", "get", "telemetry.read", false, false, IdProperty: "investigationId", SequencePaged: true),
        new("netratel_ai", "create", "client.manage", true, false, typeof(InvestigationCreateRequest)),
        new("netratel_ai", "send", "client.manage", true, false, typeof(InvestigationMessageRequest), "investigationId"),
        new("netratel_ai", "respond", "client.manage", true, false, typeof(InvestigationApprovalRequest), "investigationId", ApprovalTarget: true),
        new("netratel_ai", "reconcile", "client.manage", true, false, IdProperty: "investigationId"),
        new("netratel_ai", "archive", "client.manage", true, false, typeof(InvestigationArchiveRequest), "investigationId")
    ];

    public static ManagedOperationDescriptor? Find(string tool, string operation) =>
        Operations.SingleOrDefault(item => item.Tool == tool && item.Operation == operation);

    public static bool TryValidate(ManagedOperationDescriptor descriptor, JsonElement request, out string? error)
    {
        error = null;
        if (request.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(request.GetRawText()) > MaximumRequestBytes)
            return Invalid("request must be a bounded object.", out error);
        var names = request.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            names.Except(descriptor.AllowedProperties, StringComparer.Ordinal).Any() ||
            descriptor.RequiredProperties.Except(names, StringComparer.Ordinal).Any())
            return Invalid("Supply only the properties in the selected operation schema, including every required property.", out error);
        if (!descriptor.ControlPlane && (request.GetProperty("tenantId").ValueKind != JsonValueKind.Number ||
            !request.GetProperty("tenantId").TryGetInt32(out var tenantId) || tenantId <= 0))
            return Invalid("tenantId must be a positive integer.", out error);
        if (descriptor.DurableConfirmation)
            foreach (var name in new[] { "planToken", "idempotencyKey" })
                if (request.TryGetProperty(name, out var token) && (token.ValueKind != JsonValueKind.String ||
                    token.GetString() is not { Length: >= 32 and <= 128 } opaque || !opaque.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))
                    return Invalid("Supply the opaque confirmation values returned by the matching preview.", out error);
        foreach (var name in descriptor.RequiredProperties.Where(name => name == "agentId" || name == descriptor.IdProperty))
            if (request.GetProperty(name).ValueKind != JsonValueKind.String ||
                !request.GetProperty(name).TryGetGuid(out var id) || id == Guid.Empty)
                return Invalid($"{name} must be a nonempty UUID from this tenant.", out error);
        if (request.TryGetProperty("limit", out var limit) &&
            (limit.ValueKind != JsonValueKind.Number || !limit.TryGetInt32(out var count) || count is < 1 or > 100))
            return Invalid("limit must be between 1 and 100.", out error);
        if (request.TryGetProperty("skip", out var skip) &&
            (skip.ValueKind != JsonValueKind.Number || !skip.TryGetInt32(out var offset) || offset is < 0 or > 100_000))
            return Invalid("skip must be between 0 and 100000.", out error);
        if (request.TryGetProperty("after", out var after) && !TryReadSequence(after, out _))
            return Invalid("after must be a nonnegative Int64 sequence, optionally encoded as a decimal string.", out error);
        if (request.TryGetProperty("callId", out var callId) &&
            (callId.ValueKind != JsonValueKind.String || callId.GetString() is not { Length: > 0 and <= 256 } call || call.Any(char.IsControl)))
            return Invalid("callId must be the bounded exact identifier from pendingApprovals.", out error);
        if (request.TryGetProperty("search", out var search) &&
            (search.ValueKind != JsonValueKind.String || search.GetString() is not { Length: <= 256 } searchText || searchText.Any(char.IsControl)))
            return Invalid("search must contain at most 256 characters without control characters.", out error);
        foreach (var name in new[] { "cursor", "resourceKey" })
            if (request.TryGetProperty(name, out var value) &&
                (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text || text.Length > (name == "cursor" && descriptor.MonitoringQuery ? MonitoringQueryLimits.MaximumCursorLength : 2048) || text.Any(char.IsControl)))
                return Invalid($"{name} must be bounded text without control characters.", out error);
        if (descriptor.MonitoringQuery)
        {
            try { _ = MonitoringQueryJson.Read(request, descriptor.Operation == "events"); }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException)
            { return Invalid("Supply valid monitoring view/client/severity/text/date/sort filters and keep them unchanged while paging.", out error); }
        }
        if (descriptor.ResourceKey && string.IsNullOrWhiteSpace(request.GetProperty("resourceKey").GetString()))
            return Invalid("resourceKey must identify the exact monitored resource.", out error);
        if (descriptor.DataType is { } dataType)
        {
            try
            {
                var body = request.GetProperty("data").Deserialize(dataType, JsonOptions);
                if (body is null)
                    return Invalid("data must contain the typed request body.", out error);
                if (body is IncidentDeliveryQuery delivery)
                {
                    if (delivery.Page is < 0 or > IncidentDeliveryLimits.MaximumPage)
                        return Invalid(IncidentDeliveryLimits.PageGuidance, out error);
                    if (delivery.PageSize is not (null or 20 or 50 or 100))
                        return Invalid(IncidentDeliveryLimits.PageSizeGuidance, out error);
                }
                if (body is IClusterQuery query && !query.IsValid())
                    return Invalid("Invalid cluster filter, time range, metric, page or observation window.", out error);
                if (body is FlowAlertTemplateRequest starter && starter.TemplateId is not
                    (FlowOverhaulTemplates.UnifiedAlertIncident or FlowOverhaulTemplates.SensorIncident or FlowOverhaulTemplates.InfrastructureIncident))
                    return Invalid("Select unified-alert-incident, sensor-incident or infrastructure-incident.", out error);
                if (body is RatelDeskIncidentPreviewRequest preview &&
                    (preview.Presentation is null || !FlowGraphValidator.ValidIncidentPresentation(preview.Presentation) ||
                     preview.Presentation.Mode is not ("template" or "standard") ||
                     preview.SourceKind is not ("monitoring" or "sensor" or "job" or "request" or "script") ||
                     preview.Scenario is not null && !(preview.SourceKind switch
                     {
                         "monitoring" => preview.Scenario is "disk" or "cpu" or "service" or "availability",
                         "sensor" => preview.Scenario is "HTTP" or "TCP" or "DNS" or "ICMP" or "TLS",
                         _ => false
                     })))
                    return Invalid("Use an exact catalogue presentation and a supported synthetic source and scenario.", out error);
                if (body is FlowDeleteRequest { ExpectedRevision: <= 0 })
                    return Invalid("expectedRevision must be positive.", out error);
                var flowGraph = body switch
                {
                    FlowGraphDto graph => graph,
                    FlowDryRunRequest dryRun => dryRun.Graph,
                    FlowSaveDraftRequest save => save.Graph,
                    _ => null
                };
                if (flowGraph is not null && flowGraph.SchemaVersion != FlowLimits.SchemaVersion &&
                    !(flowGraph.SchemaVersion == FlowGraphV2Limits.SchemaVersion && descriptor.Operation is "validate" or "save_draft"))
                    return Invalid("This operation does not support the supplied Flow graph schema.", out error);
                if (body is RatelDeskReadinessVerificationRequest { ExpectedRevision: <= 0 })
                    return Invalid("expectedRevision must be positive.", out error);
            }
            catch (JsonException)
            {
                return Invalid("data does not match the operation's typed request schema.", out error);
            }
        }
        return true;
    }

    private static bool Invalid(string message, out string? error) { error = message; return false; }

    public static bool TryReadSequence(JsonElement value, out long sequence)
    {
        sequence = 0;
        return (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out sequence) ||
            value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out sequence)) && sequence >= 0;
    }
}
