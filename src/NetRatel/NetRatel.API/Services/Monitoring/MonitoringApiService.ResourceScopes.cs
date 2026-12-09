using System.Collections.Immutable;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.API.Services.Monitoring;

public sealed partial class MonitoringApiService
{
    private Task<bool> ReadsTenantMonitoringAsync(ClaimsPrincipal user, int tenant, CancellationToken ct) =>
        AllowedAsync(user, NetRatelPermissions.MonitoringRead, new(tenant, MonitoringResourceKind.Tenant), ct);

    private async Task<int[]> ScopedMonitoringTenantsAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var result = new HashSet<int>();
        foreach (var (permission, kind) in new[]
        {
            (NetRatelPermissions.AlertRead, AccessResourceKind.Client), (NetRatelPermissions.AlertRead, AccessResourceKind.Sensor),
            (NetRatelPermissions.AlertHistoryRead, AccessResourceKind.Client), (NetRatelPermissions.AlertHistoryRead, AccessResourceKind.Sensor),
            (NetRatelPermissions.MetricHistoryRead, AccessResourceKind.Client)
        })
        {
            var authorized = await access.GetAuthorizedTenantResourcesAsync(user, permission, kind, ct).ConfigureAwait(false);
            if (authorized is not null) result.UnionWith(authorized.Select(tenant => tenant.TenantId));
        }
        return result.Order().ToArray();
    }

    private async Task<MonitoringResourceFilter> AlertScopeAsync(ClaimsPrincipal user, int tenant, string permission, CancellationToken ct)
    {
        var clients = await access.GetAuthorizedResourceIdsAsync(user, permission, tenant, AccessResourceKind.Client, ct).ConfigureAwait(false);
        var sensors = await access.GetAuthorizedResourceIdsAsync(user, permission, tenant, AccessResourceKind.Sensor, ct).ConfigureAwait(false);
        var readableSensors = await access.GetAuthorizedResourceIdsAsync(user, NetRatelPermissions.SensorRead, tenant,
            AccessResourceKind.Sensor, ct).ConfigureAwait(false);
        return new(clients, sensors is null || readableSensors is null ? sensors ?? readableSensors : sensors.Intersect(readableSensors).ToArray());
    }

    private static bool NoAlertResources(MonitoringResourceFilter filter) => filter.Clients is { Length: 0 } && filter.Sensors is { Length: 0 };

    private async Task<bool> HasAlertScopeAsync(ClaimsPrincipal user, int tenant, string permission, CancellationToken ct) =>
        !NoAlertResources(await AlertScopeAsync(user, tenant, permission, ct).ConfigureAwait(false));

    private async Task<MonitoringResourceFilter> RequireAlertScopeAsync(ClaimsPrincipal user, MonitoringQueryDto query, string permission, CancellationToken ct)
    {
        var resources = await AlertScopeAsync(user, query.TenantId, permission, ct).ConfigureAwait(false);
        if (identityScopes is null || query.TenantId <= 0 || NoAlertResources(resources) ||
            query.ClientId is { } client && (client == Guid.Empty || resources.Clients is { } ids && !ids.Contains(client)))
            throw new MonitoringApiException(403, "monitoring_permission_required");
        await using var scope = identityScopes.CreateAsyncScope();
        if (!await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Tenants.AsNoTracking()
            .AnyAsync(tenant => tenant.Id == query.TenantId && tenant.DeletedAtUtc == null, ct).ConfigureAwait(false))
            throw new MonitoringApiException(403, "monitoring_permission_required");
        return resources;
    }

    private async Task<MonitoringSeriesPageDto> ReadScopedSeriesAsync(MonitoringQueryDto query, string? cursor, ClaimsPrincipal user, CancellationToken ct)
    {
        RequirePage(query.MaximumCount, cursor);
        var resources = await RequireAlertScopeAsync(user, query, NetRatelPermissions.AlertRead, ct).ConfigureAwait(false);
        await using var scope = identityScopes!.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<MonitoringStore>();
        var result = await store.ReadTenantSeriesAsync(query, cursor, ct, resources).ConfigureAwait(false);
        var safe = result.Items.Select(ScopedAlertProjection.Series).ToImmutableArray();
        return await ProjectSeriesPageAsync(query.TenantId, result with { Items = safe }, query.ClientId, ct).ConfigureAwait(false);
    }

    private async Task<MonitoringEventPageDto> ReadScopedEventsAsync(MonitoringQueryDto query, string? cursor, ClaimsPrincipal user, CancellationToken ct)
    {
        RequirePage(query.MaximumCount, cursor);
        var resources = await RequireAlertScopeAsync(user, query, NetRatelPermissions.AlertHistoryRead, ct).ConfigureAwait(false);
        await using var scope = identityScopes!.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<MonitoringStore>();
        var result = await store.ReadTenantEventsAsync(query, cursor, ct, resources).ConfigureAwait(false);
        var safe = result.Items.Select(ScopedAlertProjection.Event).ToImmutableArray();
        var identities = await ReadPageIdentitiesAsync(query.TenantId, safe.Select(item => item.Series.AgentId), ct).ConfigureAwait(false);
        return Bounded(result with { Items = safe, ClientIdentities = identities.Items, ClientIdentitiesTruncated = identities.Truncated });
    }
}

internal static class ScopedAlertProjection
{
    internal static MonitoringSeriesKey Key(MonitoringSeriesKey key) => key.Sensor is { } sensor
        ? key with { AgentId = Guid.Empty, Sensor = sensor with { Source = sensor.Source with { AgentId = null } } }
        : key;

    private static MonitoringRuleDto Rule(MonitoringRuleDto rule) => rule with
    {
        Targets = new(MonitoringTargetMode.Selected, [], []),
        Condition = new(rule.Condition.Kind, rule.Condition.Unit, null, null, null, null, []),
        BreachHold = TimeSpan.Zero, RecoveryHold = TimeSpan.Zero,
        PublishedFlowVersionId = null, ExecutionPrincipalId = null, ExecutionCredentialId = null, FollowActiveFlowId = null,
        Sensor = rule.Sensor is { } sensor ? sensor with
        {
            Origin = sensor.Origin with { Source = sensor.Origin.Source with { AgentId = null } },
            Condition = sensor.Condition with { PublishedFlowVersionId = null, Threshold = null }
        } : null
    };

    internal static MonitoringOccurrenceDto Occurrence(MonitoringOccurrenceDto occurrence) => occurrence with
    {
        PinnedRule = Rule(occurrence.PinnedRule),
        ClientIdentity = occurrence.PinnedRule.Sensor is null ? occurrence.ClientIdentity : null,
        AcknowledgedBy = null, FlowOutcome = null, Presentation = null,
        RaisedEvidence = occurrence.RaisedEvidence with { OfflineSummary = null }
    };

    internal static MonitoringSeriesState Series(MonitoringSeriesState state) => state with
    {
        Series = Key(state.Series), ApplicableBypassIds = [], OfflineAgentIds = [],
        LatestEvidence = state.LatestEvidence is { } evidence ? evidence with { OfflineSummary = null } : null,
        Occurrence = state.Occurrence is { } occurrence ? Occurrence(occurrence) : null
    };

    internal static MonitoringEventIntent Event(MonitoringEventIntent item) => item with
    {
        Series = Key(item.Series), PinnedRule = Rule(item.PinnedRule), OfflineAgentIds = [],
        ClientIdentity = item.PinnedRule.Sensor is null ? item.ClientIdentity : null,
        Evidence = item.Evidence with { OfflineSummary = null }, OperatorId = null, OperatorDisplayName = null, Reason = null, Presentation = null
    };
}
