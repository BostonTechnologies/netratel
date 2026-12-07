using System.Text.Json;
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
                connector.Id != action.ConnectorId || connector.Revision != action.ConnectorRevision || connector.Kind != action.Kind)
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
