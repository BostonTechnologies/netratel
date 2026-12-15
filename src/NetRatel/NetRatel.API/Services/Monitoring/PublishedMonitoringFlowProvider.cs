using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Flows;
using NetRatel.Application.Monitoring;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.API.Services.Monitoring;

/// <summary>Resolves immutable published versions; no synthetic choices or publication by this adapter.</summary>
public sealed class PublishedMonitoringFlowProvider(IFlowDefinitionService flows, IServiceScopeFactory? scopes = null) : IMonitoringPublishedFlowProvider
{
    public async Task<bool> IsPublishedAsync(int tenantId, Guid versionId, CancellationToken cancellationToken)
    {
        if (tenantId <= 0 || versionId == Guid.Empty) return false;
        var version = await flows.GetVersionAsync(tenantId, versionId, cancellationToken).ConfigureAwait(false);
        if (version is null || version.TenantId != tenantId || version.Id != versionId || !HasValidImmutableGraph(version)) return false;
        var definition = await flows.GetMetadataAsync(tenantId, version.FlowId, cancellationToken).ConfigureAwait(false);
        return definition is { DeletedAtUtc: null };
    }

    public async Task<ImmutableArray<MonitoringPublishedFlowDto>> ListPublishedAsync(int tenantId, int maximumCount, CancellationToken cancellationToken)
    {
        if (tenantId <= 0 || maximumCount is < 1 or > MonitoringLimits.MaximumRowsPerRead) throw new ArgumentException("invalid_published_flow_query");
        var definitions = await flows.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (definitions.Count > FlowLimits.MaximumFlowsPerTenant || definitions.Any(item => item.TenantId != tenantId))
            throw new InvalidOperationException("published_flow_capacity_exceeded");
        var choices = ImmutableArray.CreateBuilder<MonitoringPublishedFlowDto>();
        foreach (var definition in definitions.Where(item => item.Enabled && item.PublishedVersionId is not null).OrderBy(item => item.Name).ThenBy(item => item.Id))
        {
            var version = await flows.GetVersionAsync(tenantId, definition.PublishedVersionId!.Value, cancellationToken).ConfigureAwait(false);
            if (version is null || version.Id != definition.PublishedVersionId || version.TenantId != tenantId ||
                version.FlowId != definition.Id || !HasValidImmutableGraph(version)) continue;
            if (choices.Count == maximumCount) throw new InvalidOperationException("published_flow_capacity_exceeded");
            choices.Add(Describe(version, definition.Name));
        }
        return choices.ToImmutable();
    }

    public async Task<Guid?> ResolveActiveAsync(int tenantId, Guid flowId, CancellationToken cancellationToken)
    {
        if (tenantId <= 0 || flowId == Guid.Empty) return null;
        var definition = await flows.GetMetadataAsync(tenantId, flowId, cancellationToken).ConfigureAwait(false);
        if (definition is not { Enabled: true, DeletedAtUtc: null, PublishedVersionId: { } id }) return null;
        var version = await flows.GetVersionAsync(tenantId, id, cancellationToken).ConfigureAwait(false);
        return version is not null && version.FlowId == flowId && version.Id == id && version.TenantId == tenantId &&
            HasValidImmutableGraph(version) ? id : null;
    }

    public Task<bool> CanExecuteAsync(int tenantId, Guid flowVersionId, string principalId, string? credentialId,
        CancellationToken cancellationToken) => CanExecuteAsync(tenantId, flowVersionId, principalId, credentialId, false, cancellationToken);

    public async Task<bool> CanExecuteAsync(int tenantId, Guid flowVersionId, string principalId, string? credentialId, bool sensor,
        CancellationToken cancellationToken)
    {
        if (scopes is null) return false;
        var version = await flows.GetVersionAsync(tenantId, flowVersionId, cancellationToken).ConfigureAwait(false);
        if (version is null || version.TenantId != tenantId || version.Id != flowVersionId || !HasValidImmutableGraph(version)) return false;
        if (await flows.GetMetadataAsync(tenantId, version.FlowId, cancellationToken).ConfigureAwait(false) is not { Enabled: true, DeletedAtUtc: null })
            return false;
        await using var scope = scopes.CreateAsyncScope();
        return await MonitoringFlowRouteAuthorization.CanExecutePublishedAsync(scope.ServiceProvider, version,
            new(principalId, credentialId), cancellationToken, sensor).ConfigureAwait(false);
    }

    public async Task<bool> CanFollowActiveAsync(int tenantId, Guid pinnedVersionId, Guid activeVersionId, string principalId,
        string? credentialId, CancellationToken cancellationToken)
    {
        if (scopes is null || !await CanExecuteAsync(tenantId, activeVersionId, principalId, credentialId, cancellationToken))
            return false;
        if (pinnedVersionId == activeVersionId) return true;
        var pinned = await flows.GetVersionAsync(tenantId, pinnedVersionId, cancellationToken);
        var active = await flows.GetVersionAsync(tenantId, activeVersionId, cancellationToken);
        if (pinned is null || active is null || pinned.FlowId != active.FlowId || !HasValidImmutableGraph(pinned))
            return false;
        await using var scope = scopes.CreateAsyncScope();
        return await MonitoringFlowRouteAuthorization.SameIncidentOrganizationsAsync(scope.ServiceProvider, tenantId,
            pinned.Graph, active.Graph, new(principalId, credentialId), cancellationToken);
    }

    public async Task<bool> IsSourceCompatibleAsync(int tenantId, Guid versionId, bool sensor, CancellationToken cancellationToken)
    {
        var version = await flows.GetVersionAsync(tenantId, versionId, cancellationToken);
        return version is not null && version.TenantId == tenantId && version.Id == versionId &&
            HasValidImmutableGraph(version) && MonitoringFlowRouteAuthorization.SupportsAlertSource(version.Graph, sensor);
    }

    public async Task<MonitoringPublishedFlowDto?> ReadVersionAsync(int tenantId, Guid versionId, CancellationToken cancellationToken)
    {
        if (tenantId <= 0 || versionId == Guid.Empty) return null;
        var version = await flows.GetVersionAsync(tenantId, versionId, cancellationToken).ConfigureAwait(false);
        if (version is null || version.TenantId != tenantId || version.Id != versionId || !HasValidImmutableGraph(version)) return null;
        var definition = await flows.GetMetadataAsync(tenantId, version.FlowId, cancellationToken).ConfigureAwait(false);
        if (definition is null || definition.TenantId != tenantId || definition.Id != version.FlowId) return null;
        return Describe(version, definition.Name) with
        {
            ActiveVersion = definition.PublishedVersionId == version.Id || !definition.Enabled || definition.DeletedAtUtc is not null
                ? null : definition.PublishedVersionNumber,
            Disabled = !definition.Enabled || definition.DeletedAtUtc is not null
        };
    }

    private static MonitoringPublishedFlowDto Describe(FlowVersionDto version, string name) =>
        new(version.Id, name, version.VersionNumber)
        {
            FlowId = version.FlowId,
            FiltersSensors = FlowAlertRoutes.FiltersSource(version.Graph, sensor: true),
            FiltersInfrastructure = FlowAlertRoutes.FiltersSource(version.Graph, sensor: false),
            SensorIssue = FlowAlertRoutes.SourceIssue(version.Graph, sensor: true),
            InfrastructureIssue = FlowAlertRoutes.SourceIssue(version.Graph, sensor: false)
        };

    public static bool HasValidImmutableGraph(FlowVersionDto version) => version.Id != Guid.Empty && version.FlowId != Guid.Empty &&
        version.VersionNumber > 0 &&
        (version.Graph.SchemaVersion == FlowLimits.SchemaVersion ? FlowGraphValidator.ValidatePublished(version.Graph).Valid :
            version.Graph.SchemaVersion == FlowGraphV2Limits.SchemaVersion && FlowGraphV2Validator.ValidatePublished(version.Graph).Valid &&
            version.Graph.Nodes.Any(node => node.Kind == FlowNodeKind.AlertRaised)) &&
        version.ConfigurationHash == FlowGraphSerialization.Hash(version.Graph);
}
