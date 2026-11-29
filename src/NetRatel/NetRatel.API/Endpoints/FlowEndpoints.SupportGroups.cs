using Microsoft.AspNetCore.Mvc;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.API.Endpoints;

public static partial class FlowEndpoints
{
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

    private static FlowDryRunResultDto WithIncidentDestinations(FlowGraphDto graph, FlowDryRunResultDto result)
    {
        if (!result.Valid || result.Skipped) return result;
        var visited = result.VisitedNodeIds.ToHashSet();
        var routes = FlowGraphValidator.ActionTargets(graph with { Nodes = graph.Nodes.Where(node => visited.Contains(node.Id)).ToArray() })
            .Where(action => action.SupportGroup is not null && action.ConnectorId is not null)
            .Select(action => new FlowIncidentDestination(action.Id, action.ConnectorId!.Value, action.ConnectorRevision, action.SupportGroup!)).ToArray();
        return routes.Length == 0 ? result : result with { IncidentDestinations = routes };
    }

    private static async Task<IReadOnlyList<FlowValidationIssueDto>> ValidateSupportGroupsAsync(
        int tenantId, FlowGraphDto graph, HttpContext http, CancellationToken ct)
    {
        var selected = FlowGraphValidator.ActionTargets(graph).Where(action => action.SupportGroup is not null);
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
