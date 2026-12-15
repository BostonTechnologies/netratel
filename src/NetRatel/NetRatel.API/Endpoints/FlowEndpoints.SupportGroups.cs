using Microsoft.AspNetCore.Mvc;
using NetRatel.Application.Flows;
using NetRatel.Application.RatelDesk;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.API.Endpoints;

public static partial class FlowEndpoints
{
    internal static async Task<IResult> SetIncidentConnectorAsync(int tenantId, Guid flowId, FlowIncidentConnectorRequest request,
        HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, IFlowDefinitionService flows, CancellationToken ct)
    {
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowEdit, http, access, db, ct);
        if (denied is not null) return denied;
        if (!await access.AuthorizeAsync(http.User, NetRatelPermissions.FlowRead, tenantId, ct) ||
            !await access.AuthorizeAsync(http.User, NetRatelPermissions.SecretUse, tenantId, ct) || Authority(http) is not { } authority)
            return Results.Forbid();
        if (request.ExpectedRevision <= 0 || request.ExpectedConnectorRevision <= 0 || request.ActionId == Guid.Empty || request.ConnectorId == Guid.Empty)
            return Results.BadRequest(new { code = "incident-connector-request-invalid" });
        var flow = await flows.GetAsync(tenantId, flowId, ct);
        if (flow is null) return Results.NotFound();
        if (flow.Revision != request.ExpectedRevision)
            return Failure(FlowWriteDisposition.Conflict, "flow-revision-conflict", http,
                new("flow-revision-conflict") { ExpectedRevision = request.ExpectedRevision, CurrentRevision = flow.Revision });
        denied = await PromptAccessAsync(tenantId, UsesPrompts(flow.Draft) || ContainsPromptBodies(flow.Draft), http, access, ct);
        if (denied is not null) return denied;
        var target = FlowGraphValidator.ActionTargets(flow.Draft).SingleOrDefault(action => action.Id == request.ActionId);
        if (target is not { Kind: FlowActionKind.RatelDeskIncident }) return Results.NotFound();

        var sources = flow.Draft.Nodes.FirstOrDefault(node => node.Kind == FlowNodeKind.ExecutionEvent)?.ExecutionTrigger?.Sources;
        var services = http.RequestServices;
        var connector = sources is not null
            ? await services.GetRequiredService<IFlowExecutionConnectorCatalog>().GetForExecutionAsync(tenantId, request.ConnectorId, authority, sources, ct)
            : await services.GetRequiredService<IFlowConnectorCatalog>().GetAsync(tenantId, request.ConnectorId, authority, ct);
        if (connector is not { Enabled: true, CanExecute: true, Kind: FlowActionKind.RatelDeskIncident } || connector.TenantId != tenantId || connector.Id != request.ConnectorId)
            return Failure(FlowWriteDisposition.ConnectorDenied, connector?.UnavailableReason ?? "connector-authority", http);
        if (connector.Revision != request.ExpectedConnectorRevision)
            return Failure(FlowWriteDisposition.Conflict, "connector-revision-conflict", http,
                new("connector-revision-conflict") { ExpectedRevision = request.ExpectedConnectorRevision, CurrentRevision = connector.Revision });
        var sameConnector = target.ConnectorId == connector.Id;
        var reviewedRevision = target.ConnectorRevision ?? flow.LegacyIncidentBindings
            ?.FirstOrDefault(binding => binding.ActionId == target.Id && binding.ConnectorId == connector.Id)?.Revision;
        if (sameConnector && (reviewedRevision is null || reviewedRevision == connector.Revision))
            return await SaveAsync(tenantId, flowId, new(request.ExpectedRevision, flow.Name, flow.Draft), http, access, db, flows, ct);
        var replacement = target with { ConnectorId = connector.Id, ConnectorRevision = connector.Revision, Name = connector.Name,
            SupportGroup = sameConnector ? target.SupportGroup : null, IncidentPresentation = sameConnector ? target.IncidentPresentation : null };
        var graph = flow.Draft with { Nodes = flow.Draft.Nodes.Select(node => node.Kind switch
        {
            FlowNodeKind.CreateIncident when node.Id == target.Id => node with
            { ConnectorId = replacement.ConnectorId, ConnectorRevision = replacement.ConnectorRevision, SupportGroup = replacement.SupportGroup, IncidentPresentation = replacement.IncidentPresentation },
            FlowNodeKind.ActionGroup when node.Actions?.Any(action => action.Id == target.Id) == true => node with
            { Actions = node.Actions.Select(action => action.Id == target.Id ? replacement : action).ToArray() },
            _ => node
        }).ToArray() };
        return await SaveAsync(tenantId, flowId, new(request.ExpectedRevision, flow.Name, graph), http, access, db, flows, ct);
    }

    internal static async Task<IResult> SetSupportGroupAsync(int tenantId, Guid flowId, FlowIncidentSupportGroupRequest request,
        HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, IFlowDefinitionService flows, CancellationToken ct)
    {
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowEdit, http, access, db, ct);
        if (denied is not null) return denied;
        if (!await access.AuthorizeAsync(http.User, NetRatelPermissions.FlowRead, tenantId, ct) ||
            !await access.AuthorizeAsync(http.User, NetRatelPermissions.SecretUse, tenantId, ct)) return Results.Forbid();
        if (request.ExpectedRevision <= 0 || request.ActionId == Guid.Empty ||
            request.SupportGroupId is { } supplied && !RatelDeskSupportGroup.ValidId(supplied))
            return Results.BadRequest(new { code = "incident-support-group-request-invalid" });
        var flow = await flows.GetAsync(tenantId, flowId, ct);
        if (flow is null) return Results.NotFound();
        if (flow.Revision != request.ExpectedRevision) return Results.Conflict(new { code = "flow-revision-conflict" });
        denied = await PromptAccessAsync(tenantId, UsesPrompts(flow.Draft) || ContainsPromptBodies(flow.Draft), http, access, ct);
        if (denied is not null) return denied;
        var target = FlowGraphValidator.ActionTargets(flow.Draft).SingleOrDefault(action => action.Id == request.ActionId);
        if (target is not { Kind: FlowActionKind.RatelDeskIncident, ConnectorId: { } connector }) return Results.NotFound();
        RatelDeskSupportGroup? group = null;
        if (request.SupportGroupId is { } id)
        {
            if (Authority(http) is not { } authority) return Results.Forbid();
            var result = await http.RequestServices.GetRequiredService<RatelDeskSupportGroupService>()
                .SearchAsync(tenantId, connector, target.ConnectorRevision, authority, null, id, 1, ct);
            if (result.Status != RatelDeskSupportGroupStatus.Available || result.Groups is not [var approved])
                return Failure(FlowWriteDisposition.ConnectorDenied,
                    result.Status == RatelDeskSupportGroupStatus.Available ? "queue-not-authorized" : result.Code);
            group = approved;
        }
        var graph = flow.Draft with { Nodes = flow.Draft.Nodes.Select(node => node.Kind switch
        {
            FlowNodeKind.CreateIncident when node.Id == target.Id => node with { SupportGroup = group },
            FlowNodeKind.ActionGroup when node.Actions?.Any(action => action.Id == target.Id) == true => node with
            { Actions = node.Actions.Select(action => action.Id == target.Id ? action with { SupportGroup = group } : action).ToArray() },
            _ => node
        }).ToArray() };
        return await SaveAsync(tenantId, flowId, new(request.ExpectedRevision, flow.Name, graph), http, access, db, flows, ct);
    }

    internal static async Task<IResult> ValidateDraftRoutesAsync(int tenantId, Guid flowId, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, IFlowDefinitionService flows, CancellationToken ct)
    {
        var found = await GetAsync(tenantId, flowId, http, access, db, flows, ct);
        return found is IValueHttpResult { Value: FlowDefinitionDto flow }
            ? await ValidateRoutesAsync(tenantId, flowId, new(flow.Revision, flow.Draft), http, access, flows, ct) : found;
    }

    internal static async Task<IResult> ValidateEditedDraftRoutesAsync(int tenantId, Guid flowId, FlowDraftRouteValidationRequest request,
        HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, IFlowDefinitionService flows, CancellationToken ct)
    {
        var found = await GetAsync(tenantId, flowId, http, access, db, flows, ct);
        return found is IValueHttpResult { Value: FlowDefinitionDto }
            ? await ValidateRoutesAsync(tenantId, flowId, request, http, access, flows, ct) : found;
    }

    private static async Task<IResult> ValidateRoutesAsync(int tenantId, Guid flowId, FlowDraftRouteValidationRequest request,
        HttpContext http, IEffectiveAccessService access, IFlowDefinitionService flows, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (request.Graph is null || request.ExpectedRevision <= 0)
            return Results.BadRequest(new { code = "invalid-route-validation-request" });
        var denied = await PromptAccessAsync(tenantId, UsesPrompts(request.Graph), http, access, ct);
        if (denied is not null) return denied;
        if (Authority(http) is not { } authority) return Results.Forbid();
        var result = await flows.ValidateRoutesAsync(tenantId, flowId, request, authority, ct);
        return Results.Ok(result.Valid ? result : result with { CorrelationId = CorrelationId(http) });
    }

    internal static async Task<IResult> PreviewDraftRoutesAsync(int tenantId, Guid flowId, FlowDraftRoutePreviewRequest request,
        HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, IFlowDefinitionService flows, CancellationToken ct)
    {
        var found = await GetAsync(tenantId, flowId, http, access, db, flows, ct);
        if (found is not IValueHttpResult { Value: FlowDefinitionDto flow }) return found;
        if ((request.Input is null) == (request.Alert is null)) return Results.BadRequest(new { code = "one-preview-input-required" });
        if (flow.Draft.SchemaVersion == FlowGraphV2Limits.SchemaVersion)
            return await ExecutionDryRunAsync(tenantId, new(flow.Draft, request.Input, request.Alert), http, access, db, ct);
        return request.Alert is { } alert
            ? await DryRunAsync(tenantId, new(flow.Draft, alert), http, access, db, ct)
            : Results.BadRequest(new { code = "alert-preview-input-required" });
    }

    internal static async Task<IResult> SupportGroupsAsync(int tenantId, Guid connectorId,
        long? revision, string? q, string? id, int? take, HttpContext http, IEffectiveAccessService access,
        OrchestratorDbContext db, [FromServices] RatelDeskSupportGroupService groups, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct);
        if (denied is not null) return denied;
        if (Authority(http) is not { } authority) return Results.Forbid();
        var result = await groups.SearchAsync(tenantId, connectorId, revision, authority, q, id, take ?? 25, ct);
        return result.Status == RatelDeskSupportGroupStatus.InvalidQuery ? Results.BadRequest(result) : Results.Ok(result);
    }

    internal static async Task<IResult> ProbeIncidentConnectorAsync(int tenantId, Guid connectorId, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct);
        if (denied is not null) return denied;
        if (Authority(http) is not { } authority) return Results.Forbid();
        var authorization = http.RequestServices.GetRequiredService<IRatelDeskConnectorAuthorization>();
        if (!await authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, tenantId, ct))
            return Results.Forbid();
        var connector = await http.RequestServices.GetRequiredService<IRatelDeskConnectorStore>().GetAsync(tenantId, connectorId, ct);
        if (connector is null) return Results.NotFound();
        if (!connector.Configuration.Enabled)
            return Results.Ok(new RatelDeskConnectionTestResult(RatelDeskConnectionTestStatus.Unavailable, "connector-disabled", false));
        var result = await http.RequestServices.GetRequiredService<RatelDeskConnectorReceiver>().ProbeAsync(connector, ct);
        return await authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, tenantId, ct)
            ? Results.Ok(result) : Results.Forbid();
    }

    internal static async Task<IResult> IncidentConnectorReadinessAsync(int tenantId, Guid connectorId, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct);
        if (denied is not null) return denied;
        if (Authority(http) is not { } authority || !await http.RequestServices.GetRequiredService<IRatelDeskConnectorAuthorization>()
                .CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, tenantId, ct)) return Results.Forbid();
        var connector = await http.RequestServices.GetRequiredService<IRatelDeskConnectorStore>().GetAsync(tenantId, connectorId, ct);
        if (connector is null) return Results.NotFound();
        var current = await http.RequestServices.GetRequiredService<IRatelDeskConnectorReadiness>().CurrentAsync(connector, ct);
        return Results.Ok(new RatelDeskReadinessStatusDto(connector.Id, connector.Revision, connector.Configuration.Enabled, current.Available,
            current.Code, connector.LastReadinessSuccessAtUtc ?? connector.Readiness?.TargetValidatedAtUtc, connector.NextReadinessCheckAtUtc));
    }

    private static FlowDryRunResultDto WithIncidentDestinations(FlowGraphDto graph, FlowDryRunResultDto result)
    {
        if (!result.Valid || result.Skipped) return result;
        var visited = result.VisitedNodeIds.ToHashSet();
        var routes = FlowGraphValidator.ActionTargets(graph with { Nodes = graph.Nodes.Where(node => visited.Contains(node.Id)).ToArray() })
            .Where(action => action.Kind == FlowActionKind.RatelDeskIncident && action.ConnectorId is not null)
            .Select(action => new FlowIncidentDestination(action.Id, action.ConnectorId!.Value, action.ConnectorRevision, action.SupportGroup)
                { IncidentPresentation = action.IncidentPresentation }).ToArray();
        return routes.Length == 0 ? result : result with { IncidentDestinations = routes };
    }

    private static async Task<IReadOnlyList<FlowValidationIssueDto>> ValidateSupportGroupsAsync(
        int tenantId, FlowGraphDto graph, HttpContext http, CancellationToken ct, bool? sensor = null)
    {
        var targets = sensor is { } source
            ? FlowAlertRoutes.ReachableActions(graph, source).Select(route => route.Action)
            : FlowGraphValidator.ActionTargets(graph);
        var selected = targets.Where(action => action.SupportGroup is not null);
        var issues = new List<FlowValidationIssueDto>();
        var authority = Authority(http);
        foreach (var binding in selected.GroupBy(action => (action.ConnectorId, action.ConnectorRevision, action.SupportGroup!.Id)))
        {
            RatelDeskSupportGroupResult result = authority is null ? new(RatelDeskSupportGroupStatus.Denied, "connector-current-authority-denied", []) :
                await http.RequestServices.GetRequiredService<RatelDeskSupportGroupService>().SearchAsync(
                    tenantId, binding.Key.ConnectorId!.Value, binding.Key.ConnectorRevision, authority, null, binding.Key.Id, 1, ct);
            if (result.Status != RatelDeskSupportGroupStatus.Available || result.Groups.Count != 1)
                issues.AddRange(binding.Select(action => new FlowValidationIssueDto(
                    result.Status == RatelDeskSupportGroupStatus.Available ? "queue-not-authorized" : result.Code, action.Id)));
        }
        return issues;
    }
}
