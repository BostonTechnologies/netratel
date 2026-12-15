using NetRatel.API.Services.IncidentDeliveries;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;
using System.Text.Json;
using NetRatel.API.Endpoints.Monitoring;
using NetRatel.API.Endpoints.RatelDesk;
using NetRatel.API.Services;
using NetRatel.API.Services.Monitoring;
using NetRatel.API.Security.Authorization;
using NetRatel.Application.Agents;
using NetRatel.Application.Flows;
using NetRatel.Application.Events;
using NetRatel.Application.Operations;
using NetRatel.Application.RatelDesk;
using NetRatel.Application.Jobs;
using NetRatel.API.Services.Jobs;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Netclaw;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Netclaw;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Endpoints.Client;

/// <summary>Closed CLI/MCP adapters over the same permission-checked application handlers as the UI.</summary>
public static partial class ManagedOperationEndpoints
{
    public static IEndpointRouteBuilder MapManagedOperationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v2/mcp/operator/application/{tool}/{operation}", InvokeAsync)
            .RequireAuthorization(ManagedOperationAuthorization.PolicyName).WithTags("Managed Operations");
        return app;
    }

    internal static async Task<IResult> InvokeAsync(string tool, string operation, HttpContext http,
        ManagedOperationAdmission admission, CancellationToken cancellationToken)
    {
        var descriptor = ManagedOperationCatalog.Find(tool, operation);
        if (descriptor is null)
            return Invalid("Unknown managed operation.");
        var bytes = new byte[ManagedOperationCatalog.MaximumEnvelopeBytes + 1];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await http.Request.Body.ReadAsync(bytes.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
        }
        if (length == bytes.Length)
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "managed_request_too_large");
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 48 }); }
        catch (JsonException) { return Invalid("The body must contain valid JSON."); }
        using (document)
        {
            var envelope = document.RootElement;
            if (envelope.ValueKind != JsonValueKind.Object)
                return Invalid("The body must be an object containing request and optional confirm.");
            var names = envelope.EnumerateObject().Select(property => property.Name).ToArray();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || names.Except(["request", "confirm"], StringComparer.Ordinal).Any() ||
                !envelope.TryGetProperty("request", out var request))
                return Invalid("Supply request and optional confirm only.");
            if (envelope.TryGetProperty("confirm", out var confirmation) && confirmation.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Invalid("confirm must be a boolean.");
            var confirmed = confirmation.ValueKind == JsonValueKind.True;
            if (!ManagedOperationCatalog.TryValidate(descriptor, request, out var error))
                return Invalid(error!);
            var admitted = await admission.EvaluateAsync(descriptor, request, http, cancellationToken).ConfigureAwait(false);
            if (admitted.FailureCode is { } failure)
                return Denied(failure);
            if (descriptor.Tool == "netratel_cluster")
                return await ReadClusterAsync(descriptor, request, http, admission, admitted, cancellationToken);
            if (descriptor.Tool == ClientReleaseTool)
                return await ClientReleaseOperationAsync(descriptor, request, confirmed, http, admission, admitted, cancellationToken);
            if (descriptor.DurableConfirmation)
                return await ConfirmDefinitionMutationAsync(descriptor, request, confirmed, http, admission, admitted, cancellationToken).ConfigureAwait(false);
            if (descriptor.Tool == "netratel_flows" && descriptor.Operation == "delete" && !confirmed)
            {
                var previewOriginal = http.User;
                try
                {
                    http.User = admitted.User!;
                    return await FlowEndpoints.DeletePreviewAsync(request.GetProperty("tenantId").GetInt32(), Id(request, "flowId"),
                        Data<FlowDeleteRequest>(request), http, http.RequestServices.GetRequiredService<IEffectiveAccessService>(),
                        http.RequestServices.GetRequiredService<OrchestratorDbContext>(),
                        http.RequestServices.GetRequiredService<IFlowDefinitionService>(), cancellationToken).ConfigureAwait(false);
                }
                finally { http.User = previewOriginal; }
            }
            if (descriptor.Tool == "netratel_flows" && descriptor.Operation == "incident_deliveries_resolve" && !confirmed)
            {
                var previewOriginal = http.User;
                try
                {
                    http.User = admitted.User!;
                    var preview = await IncidentDeliveryReviewAsync(request, http, false, cancellationToken);
                    return preview is IValueHttpResult { Value: IReadOnlyList<IncidentDeliveryItemOutcome> items }
                        ? Results.Ok(new { requiresConfirm = true, items }) : preview;
                }
                finally { http.User = previewOriginal; }
            }
            if (descriptor.Mutation && !confirmed)
                return Results.Ok(new
                {
                    requiresConfirm = true, tool, operation,
                    tenantId = request.GetProperty("tenantId").GetInt32(),
                    agentId = descriptor.AgentTarget ? request.GetProperty("agentId").GetGuid() : (Guid?)null,
                    summary = "Current permissions and MCP policy admit this operation. Review its arguments and repeat with confirm=true to apply it. No business state was changed."
                });

            var original = http.User;
            try
            {
                await admission.RecordAcceptedAsync(admitted, cancellationToken).ConfigureAwait(false);
                http.User = admitted.User!;
                var result = await DispatchAsync(descriptor, request, http, cancellationToken, admitted).ConfigureAwait(false);
                result = await admission.FilterMetricsResponseAsync(descriptor, admitted, result, cancellationToken).ConfigureAwait(false);
                return await admission.FilterAiResponseAsync(descriptor, request, admitted, result, cancellationToken).ConfigureAwait(false);
            }
            catch (McpOperatorAdmissionRejectedException exception) { return Denied(exception.FailureCode); }
            finally { http.User = original; }
        }
    }

    internal static Task<IResult> DispatchAsync(ManagedOperationDescriptor descriptor, JsonElement request,
        HttpContext http, CancellationToken ct, ManagedOperationAdmissionResult? admitted = null)
    {
        if (descriptor.Tool == "netratel_scripts") return CanonicalScriptsAsync(descriptor, request, http, admitted, ct);
        if (descriptor.Tool == "netratel_jobs" && descriptor.Operation.StartsWith("definition_", StringComparison.Ordinal))
            return CanonicalJobsAsync(descriptor, request, http, ct);
        var tenant = request.GetProperty("tenantId").GetInt32();
        if (descriptor.Tool == "netratel_secrets")
            return VaultMetadataAsync(descriptor, tenant, request, http.RequestServices.GetRequiredService<NetRatel.Application.Secrets.ITenantSecretService>(), ct);
        var access = http.RequestServices.GetRequiredService<IEffectiveAccessService>();
        var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
        if (descriptor.Tool == "netratel_jobs" && IsJobRetentionOperation(descriptor.Operation))
            return JobRetentionAsync(descriptor.Operation, tenant, request, http, ct);
        if (descriptor.Tool == "netratel_jobs")
            return JobScheduleOperationAsync(descriptor, tenant, request, http, db, admitted, ct);
        if (descriptor.Tool is "netratel_execution_groups" or "netratel_job_targets")
            return JobTargetsAsync(descriptor, request, http, admitted, ct);
        if (descriptor.Tool == "netratel_software")
            return SoftwareInventoryEndpoints.ManagedAsync(descriptor, request, http, ct);
        if (descriptor.Tool == "netratel_clients")
            return descriptor.Operation switch
            {
                "metadata" => ClientMetadataEndpoints.ReadAsync(tenant, Id(request, "agentId"), http, access, db, ct),
                "set_metadata" => ClientMetadataEndpoints.UpdateAsync(tenant, Id(request, "agentId"), Data<UpdateClientMetadataRequest>(request),
                    http, access, db, http.RequestServices.GetRequiredService<TimeProvider>(), ct),
                _ => throw new InvalidOperationException("Unmapped managed client operation.")
            };
        if (descriptor.Tool == "netratel_services")
        {
            var agent = Id(request, "agentId");
            var agents = http.RequestServices.GetRequiredService<IAgentManagementService>();
            return descriptor.Operation switch
            {
                "inventory" => ClientServicesEndpoints.ReadAsync(tenant, agent, http, access, agents, http.RequestServices.GetRequiredService<ClientServicesCoordinator>(), ct),
                "refresh" => ClientServicesEndpoints.RefreshAsync(tenant, agent, http, access, agents, http.RequestServices.GetRequiredService<ClientServicesCoordinator>(), ct),
                "control" => ClientServicesEndpoints.ControlAsync(tenant, agent, Data<ClientServiceControlRequest>(request), http, access, agents,
                    http.RequestServices.GetRequiredService<ClientServiceControlService>(), ct),
                "operation" => ClientServicesEndpoints.OperationAsync(tenant, agent, Id(request, "operationId"), http, access, agents,
                    http.RequestServices.GetRequiredService<ClientServiceControlService>(), ct),
                _ => throw new InvalidOperationException("Unmapped managed service operation.")
            };
        }
        if (descriptor.Tool == "netratel_monitoring")
            return MonitoringAsync(descriptor.Operation, request, http, ct);
        if (descriptor.Tool == "netratel_sensors")
            return SensorOperationAsync(descriptor.Operation, tenant, request, http, admitted, ct);
        if (descriptor.Tool == "netratel_flows")
            return FlowsAsync(descriptor.Operation, request, http, access, db, ct);
        if (descriptor.Tool == "netratel_ai")
            return NetclawEndpoints.ExecuteAsync(() => InvestigationsAsync(descriptor.Operation, request, http, access, ct), ct);
        throw new InvalidOperationException("Unmapped managed operation tool.");
    }

    private static Task<IResult> MonitoringAsync(string operation, JsonElement request, HttpContext http, CancellationToken ct)
    {
        var tenant = request.GetProperty("tenantId").GetInt32();
        var limit = request.TryGetProperty("limit", out var size) ? size.GetInt32() : 50;
        var cursor = Text(request, "cursor");
        var user = http.User;
        if (operation is "metrics_catalog" or "metrics_query" or "metrics_status" or "metrics_settings" or "save_metrics_settings")
        {
            var metrics = http.RequestServices.GetRequiredService<MetricHistoryApiService>();
            return operation switch
            {
                "metrics_catalog" => MonitoringEndpoints.ExecuteAsync(() => metrics.CatalogueAsync(tenant, Id(request, "agentId"), limit, cursor, user, ct)),
                "metrics_query" => MonitoringEndpoints.ExecuteAsync(() => metrics.QueryAsync(tenant, Id(request, "agentId"), Data<MetricHistoryRange>(request), user, ct)),
                "save_metrics_settings" => MonitoringEndpoints.ExecuteAsync(() => metrics.SaveAsync(tenant, Data<MetricHistoryPolicyWrite>(request), user, ct)),
                _ => MonitoringEndpoints.ExecuteAsync(() => metrics.SettingsAsync(tenant, null, user, ct))
            };
        }
        var service = http.RequestServices.GetRequiredService<MonitoringApiService>();
        return operation switch
        {
            "permissions" => MonitoringEndpoints.ExecuteAsync(() => service.GetPermissionsAsync(tenant, user, ct)),
            "configuration" => MonitoringEndpoints.ExecuteAsync(() => service.GetConfigurationAsync(tenant, user, ct)),
            "summary" => MonitoringEndpoints.ExecuteAsync(() => service.GetSummaryAsync(tenant, user, ct)),
            "series" => MonitoringEndpoints.ExecuteAsync(() => service.GetSeriesAsync(MonitoringQueryJson.Read(request, false), cursor, user, ct)),
            "events" => MonitoringEndpoints.ExecuteAsync(() => service.GetEventsAsync(MonitoringQueryJson.Read(request, true), cursor, user, ct)),
            "clients" => MonitoringEndpoints.ExecuteAsync(() => service.GetClientsAsync(tenant, limit, cursor, user, ct, Text(request, "search"))),
            "client_series" => MonitoringEndpoints.ExecuteAsync(() => service.GetClientAsync(tenant, Id(request, "agentId"), user, ct)),
            "published_flows" => MonitoringEndpoints.ExecuteAsync(() => service.GetPublishedFlowsAsync(tenant, user, ct)),
            "preview_targets" => MonitoringEndpoints.ExecuteAsync(() => service.PreviewTargetsAsync(tenant, Data<MonitoringTargetPreviewRequest>(request), user, ct)),
            "save_rule" => MonitoringEndpoints.ExecuteAsync(() => service.SaveRuleAsync(tenant, Id(request, "ruleId"), Data<MonitoringRuleWriteDto>(request), user, ct)),
            "flow_binding" => MonitoringEndpoints.ExecuteAsync(() => service.GetFlowBindingAsync(tenant, Id(request, "ruleId"), user, ct)),
            "follow_active" => MonitoringEndpoints.ExecuteAsync(() => service.FollowActiveAsync(tenant, Id(request, "ruleId"), Data<MonitoringFollowActiveRequest>(request), user, ct)),
            "save_group" => MonitoringEndpoints.ExecuteAsync(() => service.SaveGroupAsync(tenant, Id(request, "groupId"), Data<MonitoringGroupWriteDto>(request), user, ct)),
            "save_silence" => MonitoringEndpoints.ExecuteAsync(() => service.SaveBypassAsync(tenant, Id(request, "bypassId"), Data<MonitoringBypassWriteDto>(request), user, ct)),
            "delete_rule" => MonitoringEndpoints.ExecuteAsync(() => service.DeleteAsync(tenant, Id(request, "ruleId"), MonitoringResourceKind.Rule, Data<MonitoringDeleteDto>(request), user, ct)),
            "delete_group" => MonitoringEndpoints.ExecuteAsync(() => service.DeleteAsync(tenant, Id(request, "groupId"), MonitoringResourceKind.Group, Data<MonitoringDeleteDto>(request), user, ct)),
            "delete_silence" => MonitoringEndpoints.ExecuteAsync(() => service.DeleteAsync(tenant, Id(request, "bypassId"), MonitoringResourceKind.Bypass, Data<MonitoringDeleteDto>(request), user, ct)),
            "acknowledge" or "clear" => MonitoringEndpoints.ExecuteAsync(() => service.ActAsync(tenant, Id(request, "agentId"), Id(request, "ruleId"), Text(request, "resourceKey")!,
                Data<MonitoringOperatorActionDto>(request), operation == "clear", user, ct)),
            "acknowledge_offline" or "clear_offline" => MonitoringEndpoints.ExecuteAsync(() => service.ActAsync(tenant, Guid.Empty,
                Id(request, "ruleId"), MonitoringOfflinePresentation.ResourceKey, Data<MonitoringOperatorActionDto>(request),
                operation == "clear_offline", user, ct)),
            _ => throw new InvalidOperationException("Unmapped managed monitoring operation.")
        };
    }

    private static async Task<IResult> FlowsAsync(string operation, JsonElement request, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct)
    {
        var tenant = request.GetProperty("tenantId").GetInt32();
        var flows = http.RequestServices.GetRequiredService<IFlowDefinitionService>();
        var schemaTwo = operation is "publish_v2" or "set_enabled_v2" or "clone_v2";
        if (schemaTwo || operation is "publish" or "set_enabled" or "clone")
        {
            var stored = await flows.GetAsync(tenant, Id(request, "flowId"), ct).ConfigureAwait(false);
            if (schemaTwo && stored is not null && stored.Draft.SchemaVersion != FlowGraphV2Limits.SchemaVersion)
                return Invalid("This operation requires a schema two draft.");
            if (!schemaTwo && stored?.Draft.SchemaVersion is > FlowLimits.SchemaVersion)
                return Invalid("The existing netratel_flows contract supports schema one. Use the schema-aware editor for this draft.");
        }
        return await (operation switch
        {
            "reports" => FlowEndpoints.ReportsAsync(tenant, http, access, db, ct),
            "report" => FlowEndpoints.ReportAsync(tenant, Id(request, "reportId"), http, access, db, ct),
            "report_revision" => FlowEndpoints.ReportRevisionAsync(tenant, Id(request, "reportId"), Data<IncidentReportRevisionQuery>(request).Revision, http, access, db, ct),
            "report_dependencies" => FlowEndpoints.ReportDependenciesAsync(tenant, Id(request, "reportId"), http, access, db, ct),
            "report_fields" => FlowEndpoints.ReportFieldsAsync(tenant, Data<IncidentReportFieldQuery>(request).SourceKind, http, access, db, ct),
            "validate_report" => FlowEndpoints.ValidateReportAsync(tenant, Data<IncidentReportPreview>(request), http, access, db, ct),
            "preview_report" => FlowEndpoints.PreviewReportAsync(tenant, Data<IncidentReportPreview>(request), http, access, db, ct),
            "save_report" => FlowEndpoints.SaveReportAsync(tenant, Data<SaveIncidentReport>(request), http, access, db, ct),
            "publish_report" => FlowEndpoints.PublishReportAsync(tenant, Id(request, "reportId"), Data<IncidentReportChange>(request), http, access, db, ct),
            "retire_report" => FlowEndpoints.RetireReportAsync(tenant, Id(request, "reportId"), Data<IncidentReportChange>(request), http, access, db, ct),
            "list" => FlowEndpoints.ListAsync(tenant, http, access, db, flows, ct),
            "get" => FlowEndpoints.GetAsync(tenant, Id(request, "flowId"), http, access, db, flows, ct),
            "template" => FlowEndpoints.TemplateAsync(tenant, http, access, db, ct),
            "connectors" => FlowEndpoints.ConnectorsAsync(tenant, http, access, db, http.RequestServices.GetRequiredService<IFlowConnectorCatalog>(), ct),
            "create" => FlowEndpoints.CreateAsync(tenant, Data<FlowCreateRequest>(request), http, access, db, flows, ct),
            "save_draft" => FlowEndpoints.SaveAsync(tenant, Id(request, "flowId"), Data<FlowSaveDraftRequest>(request), http, access, db, flows, ct),
            "clone" or "clone_v2" => FlowEndpoints.CloneAsync(tenant, Id(request, "flowId"), Data<FlowCloneRequest>(request), http, access, db, flows, ct),
            "delete" => FlowEndpoints.DeleteAsync(tenant, Id(request, "flowId"), Data<FlowDeleteRequest>(request), http, access, db, flows, ct),
            "set_enabled" or "set_enabled_v2" => FlowEndpoints.EnabledAsync(tenant, Id(request, "flowId"), Data<FlowEnabledRequest>(request), http, access, db, flows, ct),
            "publish" or "publish_v2" => FlowEndpoints.PublishAsync(tenant, Id(request, "flowId"),
                new(Data<FlowRevisionRequest>(request).ExpectedRevision), http, access, db, flows, ct),
            "validate" => FlowEndpoints.ValidateAsync(tenant, Data<FlowGraphDto>(request), http, access, db, ct),
            "dry_run" => FlowEndpoints.DryRunAsync(tenant, Data<FlowDryRunRequest>(request), http, access, db, ct),
            "set_support_group" => FlowEndpoints.SetSupportGroupAsync(tenant, Id(request, "flowId"), Data<FlowIncidentSupportGroupRequest>(request), http, access, db, flows, ct),
            "set_incident_connector" => FlowEndpoints.SetIncidentConnectorAsync(tenant, Id(request, "flowId"), Data<FlowIncidentConnectorRequest>(request), http, access, db, flows, ct),
            "validate_draft_routes" => FlowEndpoints.ValidateDraftRoutesAsync(tenant, Id(request, "flowId"), http, access, db, flows, ct),
            "preview_draft_routes" => FlowEndpoints.PreviewDraftRoutesAsync(tenant, Id(request, "flowId"), Data<FlowDraftRoutePreviewRequest>(request), http, access, db, flows, ct),
            "alert_template" => FlowEndpoints.AlertTemplateAsync(tenant, Data<FlowAlertTemplateRequest>(request), http, access, db, ct),
            "incident_templates" => FlowEndpoints.IncidentTemplatesAsync(tenant, Id(request, "connectorId"), null,
                request.TryGetProperty("skip", out var offset) ? offset.GetInt32() : 0, http, access, db, ct),
            "preview_incident_template" => FlowEndpoints.IncidentTemplatesAsync(tenant, Id(request, "connectorId"),
                Data<RatelDeskIncidentPreviewRequest>(request), 0, http, access, db, ct),
            "support_groups" => SearchSupportGroupsAsync(tenant, Id(request, "connectorId"), Data<RatelDeskSupportGroupQuery>(request), http, access, db, ct),
            "test_incident_connector" => FlowEndpoints.ProbeIncidentConnectorAsync(tenant, Id(request, "connectorId"), http, access, db, ct),
            "connector_readiness" => FlowEndpoints.IncidentConnectorReadinessAsync(tenant, Id(request, "connectorId"), http, access, db, ct),
            "connector_impact" => FlowEndpoints.IncidentConnectorImpactAsync(tenant, Id(request, "connectorId"), http, access, db,
                http.RequestServices.GetRequiredService<IncidentDeliveryQueries>(), ct),
            "verify_incident_connector" => RatelDeskConnectorEndpoints.VerifyAsync(tenant, Id(request, "connectorId"),
                Data<RatelDeskReadinessVerificationRequest>(request).ExpectedRevision, http, http.RequestServices.GetRequiredService<IRatelDeskConnectorService>(), ct),
            "incident_deliveries" => ListIncidentDeliveriesAsync(tenant, Data<IncidentDeliveryQuery>(request), http, access, db, ct),
            "incident_delivery_health" => FlowEndpoints.IncidentDeliveryHealthAsync(tenant, http, access, db,
                http.RequestServices.GetRequiredService<IncidentDeliveryQueries>(), ct),
            "incident_delivery" => ReadIncidentDeliveryAsync(tenant, Data<IncidentDeliveryId>(request), http, access, db, ct),
            "incident_deliveries_resolve" => IncidentDeliveryReviewAsync(request, http, true, ct),
            "versions" => FlowEndpoints.VersionsAsync(tenant, Id(request, "flowId"), http, access, db, flows, ct),
            "version" => FlowEndpoints.VersionByIdAsync(tenant, Id(request, "versionId"), http, access, db, flows, ct),
            "runs" => FlowEndpoints.RunsAsync(tenant, Id(request, "flowId"), http, access, db, flows, ct),
            "run" => FlowEndpoints.RunByIdAsync(tenant, Id(request, "runId"), http, access, db, flows, ct),
            _ => throw new InvalidOperationException("Unmapped managed flow operation.")
        }).ConfigureAwait(false);
    }

    private static Task<IResult> SearchSupportGroupsAsync(int tenant, Guid connectorId, RatelDeskSupportGroupQuery query,
        HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        FlowEndpoints.SupportGroupsAsync(tenant, connectorId, query.Revision, query.Q, query.Id, query.Take, http, access, db,
            http.RequestServices.GetRequiredService<RatelDeskSupportGroupService>(), ct);

    private static Task<IResult> ListIncidentDeliveriesAsync(int tenant, IncidentDeliveryQuery query,
        HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        FlowEndpoints.ListIncidentDeliveriesAsync(tenant, query.Filter, query.Search, query.ConnectorId, query.Page, query.PageSize, query.OldestFirst,
            http, access, db, http.RequestServices.GetRequiredService<IncidentDeliveryQueries>(), ct);

    private static Task<IResult> ReadIncidentDeliveryAsync(int tenant, IncidentDeliveryId id, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        FlowEndpoints.IncidentDeliveryDetailAsync(tenant, id.RunId, id.ActionId, http, access, db,
            http.RequestServices.GetRequiredService<IncidentDeliveryQueries>(), ct);

    private static Task<IResult> IncidentDeliveryReviewAsync(JsonElement request, HttpContext http, bool confirm, CancellationToken ct) =>
        FlowEndpoints.ReviewIncidentDeliveriesAsync(request.GetProperty("tenantId").GetInt32(),
            Data<IncidentDeliveryResolutionRequest>(request), confirm, http, http.RequestServices.GetRequiredService<IEffectiveAccessService>(),
            http.RequestServices.GetRequiredService<OrchestratorDbContext>(), http.RequestServices.GetRequiredService<IncidentDeliveryRecovery>(), ct);

    private static Task<IResult> InvestigationsAsync(string operation, JsonElement request, HttpContext http,
        IEffectiveAccessService access, CancellationToken ct)
    {
        var tenant = request.GetProperty("tenantId").GetInt32();
        var store = http.RequestServices.GetRequiredService<InvestigationStore>();
        if (operation == "clients")
            return NetclawEndpoints.ClientsAsync(tenant, http, access, store, ct);
        if (operation == "list")
            return NetclawEndpoints.ListAsync(tenant, request.TryGetProperty("skip", out var skip) ? skip.GetInt32() : 0, http, access, store, ct);
        var profiles = http.RequestServices.GetRequiredService<NetclawProfileService>();
        var worker = http.RequestServices.GetRequiredService<NetclawInvestigationWorker>();
        var authority = http.RequestServices.GetRequiredService<NetclawAuthority>();
        var audit = http.RequestServices.GetRequiredService<IEventRecorder>();
        long after = 0;
        if (request.TryGetProperty("after", out var sequence)) ManagedOperationCatalog.TryReadSequence(sequence, out after);
        return operation switch
        {
            "connection" => NetclawEndpoints.ConnectionAsync(tenant, http, access, profiles, ct),
            "pair" => NetclawEndpoints.PairAsync(tenant, Data<NetclawPairRequest>(request), http, access, profiles, audit, ct),
            "test_connection" => NetclawEndpoints.TestAsync(tenant, http, access, profiles, ct),
            "set_enabled" => NetclawEndpoints.EnabledAsync(tenant, Data<NetclawEnabledRequest>(request), http, access, profiles, audit, ct),
            "get" => NetclawEndpoints.GetAsync(tenant, Id(request, "investigationId"), after, http, access, store, worker, ct),
            "create" => NetclawEndpoints.CreateAsync(tenant, Data<InvestigationCreateRequest>(request), http, access, store, ct),
            "send" => NetclawEndpoints.SendAsync(tenant, Id(request, "investigationId"), Data<InvestigationMessageRequest>(request), http, authority, store, ct),
            "respond" => NetclawEndpoints.ApprovalAsync(tenant, Id(request, "investigationId"), Text(request, "callId")!, Data<InvestigationApprovalRequest>(request), http, authority, store, worker, ct),
            "reconcile" => NetclawEndpoints.ReconcileAsync(tenant, Id(request, "investigationId"), http, authority, store, worker, ct),
            "archive" => NetclawEndpoints.ArchiveAsync(tenant, Id(request, "investigationId"), Data<InvestigationArchiveRequest>(request), http, access, store, worker, ct),
            _ => throw new InvalidOperationException("Unmapped managed AI operation.")
        };
    }

    private static T Data<T>(JsonElement request) => request.GetProperty("data").Deserialize<T>(ManagedOperationCatalog.JsonOptions)!;
    private static Guid Id(JsonElement request, string name) => request.GetProperty(name).GetGuid();
    private static string? Text(JsonElement request, string name) => request.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static IResult Invalid(string message) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "invalid_managed_request", detail: message);
    private static IResult Denied(string code) => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: code,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}
