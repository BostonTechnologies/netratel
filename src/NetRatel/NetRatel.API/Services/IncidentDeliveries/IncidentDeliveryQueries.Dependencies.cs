using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Monitoring;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.API.Services.IncidentDeliveries;

public sealed partial class IncidentDeliveryQueries
{
    public async Task<IncidentConnectorImpactDto?> ConnectorImpactAsync(int tenant, Guid connectorId, ClaimsPrincipal actor, CancellationToken ct)
    {
        if (!await access.AuthorizeAsync(actor, NetRatelPermissions.IntegrationManagement, tenant, ct).ConfigureAwait(false) ||
            !await access.AuthorizeAsync(actor, NetRatelPermissions.FlowRead, tenant, ct).ConfigureAwait(false)) return null;
        var connector = await connectors.GetAsync(tenant, connectorId, ct).ConfigureAwait(false);
        if (connector is null) return null;
        var visibility = await GetVisibilityAsync(tenant, actor, ct).ConfigureAwait(false);
        var active = await db.FlowDefinitions.AsNoTracking().Where(row => row.TenantId == tenant && row.Enabled &&
            row.DeletedAtUtc == null && row.PublishedVersionId != null).Take(FlowLimits.MaximumFlowsPerTenant)
            .ToDictionaryAsync(row => row.Id, row => row.PublishedVersionId!.Value, ct).ConfigureAwait(false);

        var rules = new List<IncidentConnectorSourceDependencyDto>();
        if (visibility.Monitoring && monitoring is not null)
        {
            var definitions = await db.MonitoringRules.AsNoTracking().Where(row => row.TenantId == tenant)
                .Take(MonitoringLimits.MaximumRulesPerTenant).Select(row => row.DefinitionJson).ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var definition in definitions)
            {
                var rule = JsonSerializer.Deserialize<MonitoringRuleDto>(definition, HealthJson);
                if (rule is not { Enabled: true } || rule.TenantId != tenant || !await monitoring.AuthorizeAsync(actor,
                    NetRatelPermissions.MonitoringRead, new(tenant, MonitoringResourceKind.Rule, rule.RuleId), ct).ConfigureAwait(false)) continue;
                var version = rule.FollowActiveFlowId is { } flow ? active.GetValueOrDefault(flow) : rule.PublishedFlowVersionId;
                if (version is { } id && id != Guid.Empty) rules.Add(new(rule.RuleId, null, rule.Name, id));
            }
        }
        var sensors = new List<IncidentConnectorSourceDependencyDto>();
        if (await access.AuthorizeAsync(actor, NetRatelPermissions.SensorRead, tenant, ct).ConfigureAwait(false))
        {
            var saved = await db.Sensors.AsNoTracking().Where(row => row.TenantId == tenant && row.Enabled && row.RetiredAtUtc == null)
                .Take(SensorLimits.MaximumSensorsPerTenant).Select(row => new { row.SensorId, row.Name, row.SettingsJson }).ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var sensor in saved)
                if (JsonSerializer.Deserialize(sensor.SettingsJson, SensorJsonContext.Default.SensorSettings) is { } settings)
                    sensors.AddRange(settings.Conditions.Where(condition => condition.PublishedFlowVersionId is not null)
                        .Select(condition => new IncidentConnectorSourceDependencyDto(sensor.SensorId, condition.ConditionId, sensor.Name, condition.PublishedFlowVersionId!.Value)));
        }
        var versionIds = active.Values.Concat(rules.Select(rule => rule.VersionId)).Concat(sensors.Select(sensor => sensor.VersionId)).Distinct().ToArray();
        var versions = await db.FlowVersions.AsNoTracking().Where(row => row.TenantId == tenant && versionIds.Contains(row.Id))
            .Select(row => new { row.Id, row.FlowId, row.VersionNumber, row.GraphJson }).OrderBy(row => row.FlowId).ThenBy(row => row.VersionNumber)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var affected = new List<IncidentConnectorFlowDependencyDto>();
        var monitoringVersions = new HashSet<Guid>();
        var sensorVersions = new HashSet<Guid>();
        foreach (var version in versions)
        {
            var graph = JsonSerializer.Deserialize<FlowGraphDto>(version.GraphJson, HealthJson);
            if (graph is null) continue;
            var actions = FlowGraphValidator.ActionTargets(graph).Where(target => target.Kind == FlowActionKind.RatelDeskIncident && target.ConnectorId == connectorId)
                .Select(target => target.Id).ToArray();
            if (actions.Length == 0) continue;
            if (FlowAlertRoutes.ReachableActions(graph, sensor: false).Any(route => actions.Contains(route.Action.Id)))
                monitoringVersions.Add(version.Id);
            if (FlowAlertRoutes.ReachableActions(graph, sensor: true).Any(route => actions.Contains(route.Action.Id)))
                sensorVersions.Add(version.Id);
            var groups = graph.Nodes.Where(node => node.Kind == FlowNodeKind.ActionGroup && node.Actions?.Any(target => actions.Contains(target.Id)) == true)
                .Select(node => node.Id).ToArray();
            affected.Add(new(version.FlowId, version.Id, version.VersionNumber, active.GetValueOrDefault(version.FlowId) == version.Id,
                graph.Nodes.Any(node => node.Kind == FlowNodeKind.ExecutionEvent), actions, groups));
        }
        var deliveries = Rows(tenant, visibility, includePendingAndSuccessful: true).Where(row => row.ConnectorId == connectorId);
        return new(connectorId, connector.Revision, affected, rules.Where(rule => monitoringVersions.Contains(rule.VersionId)).ToArray(),
            sensors.Where(sensor => sensorVersions.Contains(sensor.VersionId)).ToArray(), visibility.CanRead ? await deliveries.LongCountAsync(row =>
                row.Status == FlowActionStatus.Pending || row.Status == FlowActionStatus.Dispatching || row.Status == FlowActionStatus.RetryWaiting, ct).ConfigureAwait(false) : null,
            visibility.CanRead ? await Filter(deliveries, IncidentDeliveryFilter.Uncertain).LongCountAsync(ct).ConfigureAwait(false) : null);
    }
}
