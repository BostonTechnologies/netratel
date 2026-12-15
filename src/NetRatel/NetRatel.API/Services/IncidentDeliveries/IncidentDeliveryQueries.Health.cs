using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Monitoring;
using NetRatel.Application.Flows;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.API.Services.IncidentDeliveries;

public sealed partial class IncidentDeliveryQueries
{
    private static readonly JsonSerializerOptions HealthJson = new(JsonSerializerDefaults.Web);

    public async Task<MonitoringIncidentRouteHealthDto?> RouteHealthAsync(int tenant, ClaimsPrincipal actor, CancellationToken ct)
    {
        var visibility = await GetVisibilityAsync(tenant, actor, ct).ConfigureAwait(false);
        if (!visibility.CanRead || !visibility.Monitoring || monitoring is null) return null;
        var (issues, _) = await MonitoringRoutesAsync(tenant, actor, monitoring, ct).ConfigureAwait(false);
        return new(issues.Count, issues.Take(50).ToArray());
    }

    public async Task<IncidentDeliveryHealthDto?> HealthAsync(int tenant, ClaimsPrincipal actor, CancellationToken ct)
    {
        var visibility = await GetVisibilityAsync(tenant, actor, ct).ConfigureAwait(false);
        if (!visibility.CanRead) return null;
        var counts = await CountAsync(tenant, actor, ct).ConfigureAwait(false);
        if (counts is null) return null;
        var rows = Rows(tenant, visibility, includePendingAndSuccessful: true);
        var pending = rows.Where(row => row.Status == FlowActionStatus.Pending || row.Status == FlowActionStatus.Dispatching || row.Status == FlowActionStatus.RetryWaiting);
        var uncertain = await rows.LongCountAsync(row => row.DeliveryUncertain && row.Status != FlowActionStatus.Succeeded &&
            row.Resolution != IncidentDeliveryResolution.Discarded && row.Resolution != IncidentDeliveryResolution.Cleared &&
            row.Resolution != IncidentDeliveryResolution.Recovered, ct).ConfigureAwait(false);
        var lastDelivery = await rows.Where(row => row.Status == FlowActionStatus.Succeeded || row.Resolution == IncidentDeliveryResolution.Recovered)
            .MaxAsync(row => row.CompletedAtUtc, ct).ConfigureAwait(false);
        var lastReceipt = visibility.Receipt ? await rows.MaxAsync(row => row.ReceiptAtUtc, ct).ConfigureAwait(false) : null;
        var (issues, verification) = visibility.Monitoring && monitoring is not null
            ? await MonitoringRoutesAsync(tenant, actor, monitoring, ct).ConfigureAwait(false)
            : (new List<MonitoringIncidentRouteIssueDto>(), (DateTimeOffset?)null);
        return new(counts.Outstanding, counts.AutomaticRetry, uncertain, await pending.LongCountAsync(ct).ConfigureAwait(false),
            await pending.MinAsync(row => (DateTimeOffset?)row.CreatedAtUtc, ct).ConfigureAwait(false), lastDelivery, lastReceipt, verification,
            issues.Count, issues.Take(50).ToArray());
    }

    private async Task<(List<MonitoringIncidentRouteIssueDto> Issues, DateTimeOffset? Verification)> MonitoringRoutesAsync(int tenant,
        ClaimsPrincipal actor, IMonitoringResourceAuthorizer authorizer, CancellationToken ct)
    {
        var rules = await db.MonitoringRules.AsNoTracking().Where(row => row.TenantId == tenant).OrderBy(row => row.RuleId)
            .Take(MonitoringLimits.MaximumRulesPerTenant).Select(row => row.DefinitionJson).ToArrayAsync(ct).ConfigureAwait(false);
        var flows = await db.FlowDefinitions.AsNoTracking().Where(row => row.TenantId == tenant && row.Enabled && row.DeletedAtUtc == null)
            .Select(row => new { row.Id, row.Name, row.PublishedVersionId, row.PublishedVersionNumber }).Take(FlowLimits.MaximumFlowsPerTenant).ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        var configured = new List<(MonitoringRuleDto Rule, Guid? Version)>();
        foreach (var raw in rules)
        {
            var rule = JsonSerializer.Deserialize<MonitoringRuleDto>(raw, HealthJson);
            if (rule is not { Enabled: true } || rule.TenantId != tenant || rule.PublishedFlowVersionId is null && rule.FollowActiveFlowId is null ||
                !await authorizer.AuthorizeAsync(actor, NetRatelPermissions.MonitoringRead, new(tenant, MonitoringResourceKind.Rule, rule.RuleId), ct).ConfigureAwait(false)) continue;
            var effective = rule.FollowActiveFlowId is { } flow ? flows.GetValueOrDefault(flow)?.PublishedVersionId : rule.PublishedFlowVersionId;
            configured.Add((rule, effective));
        }
        var versionIds = configured.Select(item => item.Version).OfType<Guid>().Distinct().ToArray();
        var versions = await db.FlowVersions.AsNoTracking().Where(row => row.TenantId == tenant && versionIds.Contains(row.Id))
            .Select(row => new { row.Id, row.FlowId, row.VersionNumber, row.GraphJson }).ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        var issues = new List<MonitoringIncidentRouteIssueDto>();
        var current = new Dictionary<Guid, CurrentConnector>();
        var permitted = new Dictionary<FlowExecutionAuthorityDto, bool>();
        foreach (var (rule, versionId) in configured)
        {
            var version = versionId is { } id ? versions.GetValueOrDefault(id) : null;
            if (version is null || !flows.ContainsKey(version.FlowId) || rule.FollowActiveFlowId is { } following && following != version.FlowId)
            {
                issues.Add(new(rule.RuleId, rule.Name, rule.FollowActiveFlowId ?? version?.FlowId, versionId, version?.VersionNumber, null, "published_flow_unavailable"));
                continue;
            }
            var graph = JsonSerializer.Deserialize<FlowGraphDto>(version.GraphJson, HealthJson);
            if (graph is null) continue;
            var active = flows.GetValueOrDefault(version.FlowId);
            if (!NetRatel.Infrastructure.Flows.MonitoringFlowRouteAuthorization.SupportsAlertSource(graph, sensor: false))
            {
                issues.Add(new(rule.RuleId, rule.Name, version.FlowId, versionId, version.VersionNumber, null, "incident_template_source_incompatible")
                    { FlowName = active?.Name, ActiveVersionId = active?.PublishedVersionId, ActiveVersionNumber = active?.PublishedVersionNumber });
                continue;
            }
            foreach (var (_, action) in FlowAlertRoutes.ReachableActions(graph, sensor: false)
                .Where(route => route.Action.Kind == FlowActionKind.RatelDeskIncident))
            {
                var connectorId = action.ConnectorId ?? Guid.Empty;
                var authority = new FlowExecutionAuthorityDto(rule.ExecutionPrincipalId ?? "", rule.ExecutionCredentialId);
                if (!permitted.TryGetValue(authority, out var allowed))
                    permitted[authority] = allowed = flowAuthority is not null && connectorAuthority is not null && FlowContractValidation.ValidAuthority(authority) &&
                        await flowAuthority.AuthorizeAsync(tenant, authority, ct).ConfigureAwait(false) &&
                        await connectorAuthority.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, tenant, ct).ConfigureAwait(false);
                if (!current.TryGetValue(connectorId, out var observed))
                    current[connectorId] = observed = await ReadConnectorAsync(tenant, connectorId, ct).ConfigureAwait(false);
                var code = !allowed ? "connector-current-authority-denied" : action.ConnectorRevision is { } revision && observed.Revision != revision
                    ? "connector-revision-unavailable" : observed.Code;
                if (code == "receiver-ready") continue;
                issues.Add(new(rule.RuleId, rule.Name, version.FlowId, versionId, version.VersionNumber, connectorId, code)
                {
                    FlowName = active?.Name,
                    ActiveVersionId = active?.PublishedVersionId, ActiveVersionNumber = active?.PublishedVersionNumber,
                    ConnectorName = observed.Name, PinnedConnectorRevision = action.ConnectorRevision,
                    CurrentConnectorRevision = observed.Revision, ConnectorReadiness = observed.Code
                });
                break;
            }
        }
        return (issues, current.Values.Select(connector => connector.VerifiedAtUtc).Max());
    }
}
