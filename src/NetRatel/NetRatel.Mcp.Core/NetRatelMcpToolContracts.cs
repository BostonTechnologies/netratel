using System.Diagnostics;
using System.Text.Json.Nodes;
using NetRatel.Shared.Connectivity;
using NetRatel.Shared.Operations;

namespace NetRatel.Mcp.Core;

/// <summary>Stable transport-neutral envelope for every NetRatel MCP operation.</summary>
public record NetRatelToolError(
    string Code,
    bool Retryable,
    int? UpstreamStatus = null,
    IReadOnlyList<string>? AllowedOperations = null);

/// <summary>
/// Stable, secret-safe explanation of an unsuccessful MCP operation. The
/// legacy <see cref="NetRatelToolError"/> remains available for compatibility;
/// this shape is the actionable failure contract for new consumers.
/// </summary>
public record NetRatelToolFailure(
    string Code,
    string Layer,
    bool Retryable,
    IReadOnlyList<string> RequiredScopes,
    string RequiredOperation,
    JsonNode? Target,
    string SafeDetails,
    string Remediation)
{
    public NetRatel.Shared.Contracts.Monitoring.MonitoringValidationIssue? Validation { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NetRatel.Shared.Operations.McpDefinitionValidationIssue? DefinitionValidation { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Field { get; init; }

    internal static NetRatelToolFailure From(string status, NetRatelToolError? error, string? tool = null, string? operation = null)
    {
        var code = error?.Code ?? status;
        if (tool == "netratel_sensors" && SensorFailure(code) is { } sensor)
            return new(code, sensor.Layer, false, [], "not_available", null,
                "The sensor request was rejected.", sensor.Remediation);
        if (tool == "netratel_jobs" && ScheduleFailure(code) is { } schedule)
            return new(code, schedule.Layer, false, [], "not_available", null,
                "The schedule request was rejected.", schedule.Remediation) { Field = schedule.Field };
        var delegation = McpDelegationFailure.ForOperation(code, tool, operation);
        var review = IntegrationPairingFailure.IsKnownCode(code) ? IntegrationPairingFailure.ForCode(code, "review") : null;
        return new NetRatelToolFailure(
            code,
            review is not null ? "review" : delegation?.Layer ?? LayerFor(code),
            delegation?.Retryable ?? error?.Retryable ?? false,
            [],
            "not_available",
            null,
            review is not null ? "The reviewed access request did not complete. Inspect the safe review reason and retained receipt." : SafeDetailsFor(code),
            review?.Remediation ?? delegation?.Remediation ?? RemediationFor(code));
    }

    private static (string Layer, string Remediation)? SensorFailure(string code) => code switch
    {
        "sensor_delegated_identity_unavailable" or "sensor_oauth_authority_unavailable" or "sensor_stable_identity_required" =>
            ("identity", "Check the saved account and the current directory grant for this client, tenant and resource."),
        "sensor_delegated_schedule_policy_required" or "sensor_delegated_schedule_policy_changed" =>
            ("policy", "Inspect execution_authority. Review the tenant policy before confirming rebind_authority."),
        "sensor_tenant_permission_required" or "sensor_execution_secret_permission_required" =>
            ("application_permission", "Check current permissions on the caller, saved account and integration credential."),
        "sensor_delegated_credential_unavailable" =>
            ("credential", "Review credential status and resource. Rebind to a current credential if approved."),
        "sensor_target_policy_required" or "sensor_destination_prohibited" or "sensor_private_network_approval_required" =>
            ("target", "Use review_target for the exact destination and executor. Check the deployment's address restrictions."),
        "sensor_probe_change_requires_rebind" =>
            ("review", "Review the current probe and confirm rebind_authority before changing its executor or request."),
        "sensor_flow_authority_unavailable" =>
            ("policy", "Check the selected published version and its Flow execution account."),
        _ => null
    };

    private static (string Layer, string Field, string Remediation)? ScheduleFailure(string code) => code switch
    {
        "schedule_revision_changed" => ("revision", "expectedRevision", "Read the schedule with schedule_get and use its revision."),
        "schedule_execution_review_required" => ("review", "reauthorize", "Review the current job, source and targets, then explicitly reauthorize the schedule."),
        "schedule_oauth_authority_unavailable" => ("oauth_scope", "authority", "Reconnect the configuring OAuth client and verify its current roles, groups and scopes."),
        "schedule_credential_revoked" => ("credential", "authority", "Reauthorize with a current HTTP MCP integration credential."),
        "schedule_application_permission_denied" => ("application_permission", "authority", "Verify the configuring account's current tenant job and script permissions."),
        "schedule_policy_required" or "schedule_policy_changed" or "schedule_policy_unavailable" =>
            ("policy", "authority", "Review the tenant's recurring execution policy and reauthorize."),
        "schedule_review_unavailable" => ("review", "jobId", "Save the tenant job before authorizing its schedule."),
        "schedule_policy_scope_changed" => ("tenant", "tenantId", "Reauthorize in the job's current tenant."),
        "schedule_target_denied" => ("target", "targets", "Review the exact targets and their current execution grants."),
        "schedule_target_limits_required" => ("constraint", "maxJobTargetCount", "Approve a maximum job target count and fan-out limit."),
        "job_target_limit_exceeded" => ("constraint", "targets", "Use a target set within the policy's job and fan-out limits."),
        "schedule_step_unsupported" => ("input", "steps", "Use reviewed library-script steps with supported input and executor settings."),
        "schedule_shell_denied" => ("constraint", "allowedShells", "Choose an executor permitted by each selected policy."),
        "schedule_working_directory_denied" => ("constraint", "workingDirectories", "Choose an allowed absolute working directory."),
        "schedule_script_too_large" => ("constraint", "maxScriptBytes", "Review a script that fits the policy's UTF-8 byte limit."),
        "schedule_cadence_invalid" => ("input", "schedule.cronExpression", "Use a cadence at or above the minimum reported by schedule_preview."),
        "schedule_cron_invalid" => ("input", "schedule.cronExpression", "Supply a valid recurring cron expression and preview the result."),
        "schedule_zone_invalid" => ("input", "schedule.timeZoneId", "Choose a supported named time zone and preview the result."),
        "schedule_authority_invalid" => ("review", "reauthorize", "Review the current execution authority and explicitly reauthorize the schedule."),
        _ => null
    };

    private static string LayerFor(string code) => code switch
    {
        "flow_delete_transport_uncertain" => "transport",
        "flow-active-work" => "conflict",
        "flow-revision-conflict" => "revision",
        "oauth_scope_missing" => "oauth_scope",
        "oauth_role_missing" => "oauth_role",
        "tenant_not_authorized" => "tenant",
        "target_not_found" or "target_disabled" or "target_offline" or "target_profile_invalid" => "target",
        "target_profile_required" or "target_policy_missing" or "target_policy_denied" or "target_operation_not_authorized" or "target_classification_denied" or "target_policy_expired" => "policy",
        "path_not_authorized" or "shell_not_authorized" or "fanout_limit_exceeded" => "constraint",
        "confirmation_required" or "confirmation_plan_expired" or "confirmation_plan_stale" => "confirmation",
        "idempotency_conflict" => "idempotency",
        "delegated_identity_invalid" or "delegated_identity_required" => "delegation",
        "validation_error" or "unsupported_operation" or "search_query_too_broad" => "input",
        "search_visibility_limit_exceeded" => "policy",
        _ => "upstream"
    };

    private static string SafeDetailsFor(string code) => code switch
    {
        "flow_delete_transport_uncertain" => "The deletion response did not prove committed deletion of the reviewed target and revision.",
        "flow-active-work" => "Current unfinished runs or live delivery/continuation obligations prevent deletion; nothing was disabled or cancelled.",
        "flow-revision-conflict" => "The deletion intent uses a different revision from the current definition.",
        "search_query_too_broad" => "The client search exceeds the bounded candidate limit.",
        "search_visibility_limit_exceeded" => "Tenant visibility exceeds the bounded discovery limit.",
        "oauth_role_missing" => "The delegated operator lacks the required role.",
        "validation_error" => "The request did not meet the published bounded input contract.",
        "unsupported_operation" => "The selected operation is not published by this MCP tool.",
        "confirmation_required" => "The operation has not been dispatched; it requires explicit confirmation.",
        "oauth_scope_missing" => "The caller does not have the catalogued OAuth scope for this operation.",
        "tenant_not_authorized" => "The caller does not have visibility of the requested tenant.",
        "target_profile_invalid" => "The persisted target profile failed validation.",
        "target_profile_required" => "A potentially applicable policy depends on unknown target classification or tags.",
        "target_policy_missing" or "target_policy_denied" or "target_operation_not_authorized" or "target_classification_denied" or "target_policy_expired" => "The requested target operation did not satisfy the current operator policy.",
        _ => "The operation did not complete. No upstream response content is exposed."
    };

    private static string RemediationFor(string code) => code switch
    {
        "flow_delete_transport_uncertain" => "Preview the exact same tenant, flow UUID and pre-delete revision to reconcile state before retrying. Never substitute a newer revision or retry automatically.",
        "flow-active-work" => "Use authorized history to inspect unfinished work and wait for its current obligations to settle.",
        "flow-revision-conflict" => "Discover and explicitly review the current exact target again before forming a new deletion intent.",
        "search_query_too_broad" => "Narrow request.q with a client name or exact agent ID.",
        "search_visibility_limit_exceeded" => "Use exact target reads or ask a policy administrator to narrow discovery visibility.",
        "oauth_role_missing" => "Ask an administrator to review the operator role assignment.",
        "validation_error" or "unsupported_operation" => "Use netratel_capabilities to select a documented operation and request shape.",
        "confirmation_required" => "Review the preview, then repeat the exact operation with the required confirmation input.",
        "oauth_scope_missing" => "Request the required OAuth scope, then obtain a fresh authorization result.",
        "tenant_not_authorized" => "Ask a policy administrator to grant reviewed tenant visibility.",
        "target_profile_required" or "target_profile_invalid" => "Inspect the exact operation and matching policies in credential Details. A policy administrator can review policies and target profiles in Admin → MCP Policies.",
        "target_policy_missing" or "target_policy_denied" or "target_operation_not_authorized" or "target_classification_denied" or "target_policy_expired" => "Use netratel_access to inspect the target policy and ask a policy administrator for a reviewed change.",
        "delegated_identity_invalid" or "delegated_identity_required" => "Invoke through the authenticated MCP host to obtain a fresh signed delegation assertion.",
        "idempotency_conflict" => "Reuse the original request payload for this idempotency key or start a new preview.",
        _ => "Reconcile an uncertain mutation before retrying. For reads, retry only when marked retryable; otherwise inspect the safe failure details and correlation ID."
    };
}

public record NetRatelConfirmation(
    string ConfirmField,
    bool RequiredValue,
    string Operation,
    IReadOnlyList<string> AffectedIds);

public record NetRatelToolResponse(
    bool Success,
    string Status,
    string Summary,
    JsonNode? Data = null,
    IReadOnlyList<string>? AffectedIds = null,
    NetRatelToolError? Error = null,
    bool RequiresConfirmation = false,
    NetRatelConfirmation? Confirmation = null)
{
    /// <summary>Actionable failure metadata for unsuccessful responses.</summary>
    public NetRatelToolFailure? Failure => Success ? null : FailureContext ?? NetRatelToolFailure.From(Status, Error);

    /// <summary>
    /// Trace correlation when the host has an active activity. Stdio callers
    /// that have no activity receive the explicit non-sensitive sentinel.
    /// </summary>
    public string CorrelationId { get; init; } = Activity.Current?.TraceId.ToString() ?? "not_available";

    internal NetRatelToolFailure? FailureContext { get; init; }

    /// <summary>
    /// Adds catalog-derived operation context without changing the legacy
    /// primary constructor used by existing MCP consumers.
    /// </summary>
    public NetRatelToolResponse WithFailureContext(
        string tool,
        string operation,
        JsonNode? target = null,
        string? correlationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        if (Success)
        {
            return this;
        }

        var access = McpOperationAccessCatalog.Find(tool, operation);
        var failure = FailureContext ?? NetRatelToolFailure.From(Status, Error, tool, operation);
        return this with
        {
            CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? CorrelationId : correlationId,
            FailureContext = failure with
            {
                RequiredScopes = access is null ? failure.RequiredScopes : [McpOperationAccessScopeNames.Canonical(access.RequiredScope)],
                RequiredOperation = $"{tool}/{operation}",
                Target = target?.DeepClone()
            }
        };
    }
}
