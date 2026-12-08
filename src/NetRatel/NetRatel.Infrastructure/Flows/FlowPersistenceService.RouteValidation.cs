using AutomationTrace.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Flows;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;

namespace NetRatel.Infrastructure.Flows;

public sealed partial class FlowPersistenceService
{
    public Task<FlowValidationResultDto> ValidateRoutesAsync(int tenantId, Guid flowId, FlowDraftRouteValidationRequest request,
        FlowExecutionAuthorityDto authority, CancellationToken ct = default) => WithDb<FlowValidationResultDto>(async (db, services) =>
    {
        var row = await db.FlowDefinitions.AsNoTracking()
            .SingleOrDefaultAsync(flow => flow.TenantId == tenantId && flow.Id == flowId && flow.DeletedAtUtc == null, ct);
        if (row is null) return new(false, [new("flow-unavailable")]);
        if (row.Revision != request.ExpectedRevision)
            return new(false, [DraftRevisionConflict(request.ExpectedRevision, row.Revision)]);
        var graph = request.Graph;
        var schemaTwo = graph.SchemaVersion == FlowGraphV2Limits.SchemaVersion;
        var validation = schemaTwo ? FlowGraphV2Validator.ValidateComplete(graph) : FlowGraphValidator.ValidateComplete(graph);
        if (!validation.Valid) return validation;
        if (!FlowContractValidation.ValidAuthority(authority)) return new(false, [new("flow-authority")]);
        if (schemaTwo && await ValidateSchemaTwoAuthorityAsync(services, tenantId, graph, authority, ct) is { } authorityFailure)
            return new(false, [new(authorityFailure.Code!)]);
        if (await ResolveFlowPromptsAsync(tenantId, graph, false, ct) is null)
            return new(false, [new("ai-prompt-unavailable")]);

        var routes = await PrepareConnectorRoutesAsync(services, tenantId, graph, authority, ct);
        if (routes.Issue is { } issue) return new(false, [issue]);
        return await CanActivateForMonitoringAsync(db, services, row, routes.Graph!, authority, ct)
            ? validation : new(false, [new("monitoring-dependent-route-unavailable")]);
    });

    private static FlowValidationIssueDto DraftRevisionConflict(long expected, long current) =>
        new("flow-revision-conflict") { ExpectedRevision = expected, CurrentRevision = current };

    private static async Task<FlowPublishResult?> ValidateSchemaTwoAuthorityAsync(IServiceProvider services,
        int tenantId, FlowGraphDto graph, FlowExecutionAuthorityDto authority, CancellationToken ct)
    {
        var verifier = services.GetRequiredService<IFlowExecutionAuthorityVerifier>();
        if (!await verifier.AuthorizeAsync(tenantId, authority, ct))
            return new(FlowWriteDisposition.ConnectorDenied, Code: "execution-authority-revoked");
        var trigger = graph.Nodes.Single(node => FlowNodeCatalogue.IsTrigger(node.Kind));
        // Native Request events currently have trusted Job backing only.
        if (trigger.ExecutionTrigger is { Scope: FlowExecutionScope.SelectedDefinitions } subscription &&
            !subscription.Sources.Contains(FlowExecutionSourceKind.Script) &&
            subscription.DefinitionReferences?.Any(reference => reference.SourceKind == FlowExecutionSourceKind.Script) == true)
            return new(FlowWriteDisposition.Invalid, Code: "execution-trigger-source-unavailable");
        var access = services.GetRequiredService<IEffectiveAccessService>();
        var principal = FlowAuthorityPrincipal.Create(authority);
        foreach (var permission in (trigger.ExecutionTrigger?.Sources ?? []).Select(source => source == FlowExecutionSourceKind.Script
            ? NetRatelPermissions.ScriptExecute : NetRatelPermissions.JobManagement).Distinct())
            if (!await access.AuthorizeAsync(principal, permission, tenantId, ct))
                return new(FlowWriteDisposition.ConnectorDenied, Code: "execution-source-read-denied");
        return null;
    }

    private static async Task<(FlowGraphDto? Graph, FlowWriteDisposition Disposition, FlowValidationIssueDto? Issue)>
        PrepareConnectorRoutesAsync(IServiceProvider services, int tenantId, FlowGraphDto graph,
            FlowExecutionAuthorityDto authority, CancellationToken ct)
    {
        var sources = graph.Nodes.FirstOrDefault(node => node.Kind == FlowNodeKind.ExecutionEvent)?.ExecutionTrigger?.Sources;
        var ordinary = services.GetRequiredService<IFlowConnectorCatalog>();
        var execution = services.GetService<IFlowExecutionConnectorCatalog>();
        var pinned = new Dictionary<Guid, FlowActionTargetDto>();
        foreach (var action in FlowGraphValidator.ActionTargets(graph))
        {
            var node = graph.Nodes.Single(node => node.Id == action.Id || node.Actions?.Any(item => item.Id == action.Id) == true);
            var connectorId = action.ConnectorId!.Value;
            var connector = sources is null
                ? await ordinary.GetAsync(tenantId, connectorId, authority, ct)
                : execution is null ? null : await execution.GetForExecutionAsync(tenantId, connectorId, authority, sources, ct);
            if (connector is null || connector.TenantId != tenantId || connector.Id != connectorId ||
                connector.Kind != action.Kind || connector.Revision <= 0)
                return (null, FlowWriteDisposition.ConnectorDenied, new("connector-authority", node.Id));
            if (!connector.Enabled)
                return (null, FlowWriteDisposition.ConnectorDenied, new(connector.UnavailableReason ?? "connector-disabled", node.Id));
            if (action.ConnectorRevision is { } selected && selected != connector.Revision)
                return (null, FlowWriteDisposition.Conflict, new("connector-revision-conflict", node.Id)
                    { ExpectedRevision = selected, CurrentRevision = connector.Revision });
            if (!connector.CanExecute)
                return (null, FlowWriteDisposition.ConnectorDenied, new(connector.UnavailableReason ?? "connector-unavailable", node.Id));
            var presentationSources = sources?.Select(source => source.ToString().ToLowerInvariant()).ToArray()
                ?? (action.IncidentPresentation?.TemplateId == AutomationTraceContract.SensorReportTemplate ? ["sensor"] : ["monitoring"]);
            if (await ValidateIncidentPresentationAsync(services, tenantId, action, presentationSources, ct) is { } presentationError)
                return (null, presentationError == "template-revision-conflict" ? FlowWriteDisposition.Conflict : FlowWriteDisposition.Invalid,
                    new(presentationError, node.Id));
            var (group, error) = await ValidateSupportGroupAsync(services, tenantId, action, connector.Revision, authority, ct);
            if (error is not null)
                return (null, FlowWriteDisposition.ConnectorDenied, new(error, node.Id));
            pinned.Add(action.Id, action with { ConnectorRevision = connector.Revision, Name = connector.Name, SupportGroup = group });
        }

        var nodes = graph.Nodes.Select(node => node.Kind switch
        {
            FlowNodeKind.CreateIncident or FlowNodeKind.InvestigateWithAi => node with
            { ConnectorRevision = pinned[node.Id].ConnectorRevision, SupportGroup = pinned[node.Id].SupportGroup },
            FlowNodeKind.ActionGroup => node with { Actions = node.Actions!.Select(action => pinned[action.Id]).ToArray() },
            _ => node
        }).ToArray();
        return (graph with { Nodes = nodes }, FlowWriteDisposition.Stored, null);
    }

    private static async Task LockIncidentRoutesAsync(OrchestratorDbContext db, int tenantId, FlowGraphDto graph, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        var connectorIds = FlowGraphValidator.ActionTargets(graph)
            .Where(action => action.Kind == FlowActionKind.RatelDeskIncident)
            .Select(action => action.ConnectorId!.Value).Distinct().ToArray();
        if (connectorIds.Length == 0) return;
        // Fence local connector edits and readiness commits until this publication commits.
        await db.RatelDeskConnectors.FromSqlInterpolated($"""
            SELECT * FROM "RatelDeskConnectors" WHERE "TenantId" = {tenantId} AND "Id" = ANY({connectorIds})
            ORDER BY "Id" FOR SHARE
            """).AsNoTracking().ToListAsync(ct);
    }
}
