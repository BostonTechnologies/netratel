using System.Text.Json;
using AutomationTrace.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Flows;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.Flows;

public static class MonitoringFlowRouteAuthorization
{
    public static async Task<bool> CanExecutePublishedAsync(IServiceProvider services, FlowVersionDto version,
        FlowExecutionAuthorityDto authority, CancellationToken ct)
    {
        if (UsesPublishedAuthority(version.Graph))
        {
            var db = services.GetRequiredService<OrchestratorDbContext>();
            var pinned = await db.FlowVersions.AsNoTracking().Where(row => row.TenantId == version.TenantId && row.Id == version.Id)
                .Select(row => row.ExecutionAuthorityJson).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (pinned is null || JsonSerializer.Deserialize<FlowExecutionAuthorityDto>(pinned, FlowPersistenceService.Json) != authority)
                return false;
        }
        return await CanExecuteAsync(services, version.TenantId, version.Graph, authority, ct).ConfigureAwait(false);
    }

    internal static bool UsesPublishedAuthority(FlowGraphDto graph) => graph.Nodes.Any(node =>
        node.Kind is FlowNodeKind.RunLibraryScript or FlowNodeKind.RunJob or FlowNodeKind.RerunOriginalExecution);

    public static bool SupportsAlertSource(FlowGraphDto graph, bool sensor) =>
        FlowGraphValidator.ActionTargets(graph).All(action => action.IncidentPresentation is not
            { SchemaVersion: AutomationTraceContract.AlertContextVersion } report ||
            report.TemplateId == (sensor ? AutomationTraceContract.SensorReportTemplate : AutomationTraceContract.MonitoringReportTemplate));

    public static async Task<bool> SameIncidentOrganizationsAsync(IServiceProvider services, int tenantId,
        FlowGraphDto previous, FlowGraphDto proposed, FlowExecutionAuthorityDto authority, CancellationToken ct)
    {
        static HashSet<Guid> Connectors(FlowGraphDto graph) => FlowGraphValidator.ActionTargets(graph)
            .Where(action => action.Kind == FlowActionKind.RatelDeskIncident).Select(action => action.ConnectorId!.Value).ToHashSet();

        var before = Connectors(previous);
        var after = Connectors(proposed);
        if (before.SetEquals(after)) return true;
        var catalog = services.GetRequiredService<IFlowConnectorCatalog>();
        var destinations = new Dictionary<Guid, (string Origin, string Organization)>();
        foreach (var id in before.Concat(after).Distinct())
        {
            var connector = await catalog.GetAsync(tenantId, id, authority, ct);
            if (connector is not { Receiver: { } receiver } || connector.TenantId != tenantId || connector.Id != id)
                return false;
            destinations.Add(id, (receiver.Origin, receiver.OrganizationId));
        }
        return before.Select(id => destinations[id]).ToHashSet().SetEquals(after.Select(id => destinations[id]));
    }

    internal static async Task<bool> CanExecuteAsync(IServiceProvider services, int tenantId, FlowGraphDto graph,
        FlowExecutionAuthorityDto authority, CancellationToken ct)
    {
        if (!graph.Nodes.Any(node => node.Kind == FlowNodeKind.AlertRaised) ||
            !FlowContractValidation.ValidAuthority(authority) ||
            !await services.GetRequiredService<IFlowExecutionAuthorityVerifier>().AuthorizeAsync(tenantId, authority, ct).ConfigureAwait(false))
            return false;

        var catalog = services.GetRequiredService<IFlowConnectorCatalog>();
        foreach (var action in FlowGraphValidator.ActionTargets(graph))
        {
            var connector = await catalog.GetAsync(tenantId, action.ConnectorId!.Value, authority, ct).ConfigureAwait(false);
            if (connector is not { Enabled: true, CanExecute: true } || connector.TenantId != tenantId ||
                connector.Id != action.ConnectorId || connector.Kind != action.Kind ||
                action.ConnectorRevision is { } revision && connector.Revision != revision)
                return false;
            if (action.SupportGroup is { } group)
            {
                var route = await services.GetRequiredService<RatelDeskSupportGroupService>()
                    .SearchAsync(tenantId, connector.Id, connector.Revision, authority, null, group.Id, 1, ct).ConfigureAwait(false);
                if (route.Status != RatelDeskSupportGroupStatus.Available || route.Groups.Count != 1) return false;
            }
        }
        return true;
    }
}
