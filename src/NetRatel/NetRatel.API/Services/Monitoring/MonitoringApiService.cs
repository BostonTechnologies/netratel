using System.Collections.Immutable;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Persistence;
using NetRatel.API.Services.AgentDirectory;
using NetRatel.API.Gateway;
using NetRatel.Application.Agents;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Presence;
using NetRatel.Application.Services;
using NetRatel.Application.Telemetry;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.Services;

namespace NetRatel.API.Services.Monitoring;

/// <summary>Authorizes exact tenant/resource pairs before any monitoring read or audited write.</summary>
public sealed partial class MonitoringApiService(IMonitoringResourceAuthorizer authorization, IEffectiveAccessService access,
    IMonitoringTenantCatalog tenants, IMonitoringConfigurationStore configurations, IMonitoringRuntime runtime,
    IMonitoringClientDirectory directory, IAgentManagementService agents, IMonitoringPublishedFlowProvider flows,
    IClientServicesRouter services, IClientTelemetryRouter telemetry, IAgentTelemetryGatewaySessionRegistry sessions,
    MonitoringWatchPolicyReconciler watches, TimeProvider timeProvider, ILogger<MonitoringApiService> logger, IServiceScopeFactory? identityScopes = null)
{
    public const int MaximumHttpBytes = 4 * 1024 * 1024;

    public async Task<ImmutableArray<MonitoringTenantDto>> GetTenantsAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var scope = await access.GetAuthorizedTenantIdsAsync(user, NetRatelPermissions.MonitoringRead, cancellationToken).ConfigureAwait(false);
        var scopedTenants = scope is null ? [] : await ScopedMonitoringTenantsAsync(user, cancellationToken).ConfigureAwait(false);
        if (scope is not null) scope = scope.Union(scopedTenants).ToArray();
        if (scope is { Length: > 256 }) throw new MonitoringApiException(413, "monitoring_tenant_capacity_exceeded");
        var result = await tenants.GetAsync(scope, 256, cancellationToken).ConfigureAwait(false);
        var visible = ImmutableArray.CreateBuilder<MonitoringTenantDto>();
        foreach (var tenant in result)
            if (scopedTenants.Contains(tenant.TenantId) ||
                await AllowedAsync(user, NetRatelPermissions.MonitoringRead, new(tenant.TenantId, MonitoringResourceKind.Tenant), cancellationToken).ConfigureAwait(false)) visible.Add(tenant);
        return visible.ToImmutable();
    }

    public async Task<MonitoringPermissionsDto> GetPermissionsAsync(int tenantId, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var resource = new MonitoringResource(tenantId, MonitoringResourceKind.Tenant);
        var read = await AllowedAsync(user, NetRatelPermissions.MonitoringRead, resource, cancellationToken).ConfigureAwait(false);
        var manage = await AllowedAsync(user, NetRatelPermissions.MonitoringManage, resource, cancellationToken).ConfigureAwait(false);
        var ack = await AllowedAsync(user, NetRatelPermissions.MonitoringAcknowledge, resource, cancellationToken).ConfigureAwait(false);
        var clear = await AllowedAsync(user, NetRatelPermissions.MonitoringClear, resource, cancellationToken).ConfigureAwait(false);
        var bypass = await AllowedAsync(user, NetRatelPermissions.MonitoringBypass, resource, cancellationToken).ConfigureAwait(false);
        var all = await AllowedAsync(user, NetRatelPermissions.MonitoringAllTargets, resource, cancellationToken).ConfigureAwait(false);
        var alerts = read || await HasAlertScopeAsync(user, tenantId, NetRatelPermissions.AlertRead, cancellationToken).ConfigureAwait(false);
        var history = read || await HasAlertScopeAsync(user, tenantId, NetRatelPermissions.AlertHistoryRead, cancellationToken).ConfigureAwait(false);
        var metrics = read || await access.GetAuthorizedResourceIdsAsync(user, NetRatelPermissions.MetricHistoryRead, tenantId,
            AccessResourceKind.Client, cancellationToken).ConfigureAwait(false) is not { Length: 0 };
        if (!(alerts || history || metrics || manage || ack || clear || bypass || all)) throw new MonitoringApiException(403, "monitoring_permission_required");
        return new(tenantId, read, manage, ack, clear, bypass, all)
        {
            CanReadAlerts = alerts, CanReadAlertHistory = history, CanReadMetrics = metrics
        };
    }

    public async Task<MonitoringConfigurationDto> GetConfigurationAsync(int tenantId, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        await RequireAsync(user, NetRatelPermissions.MonitoringRead, new(tenantId, MonitoringResourceKind.Tenant), cancellationToken).ConfigureAwait(false);
        return Bounded(ToDto(await GetConfigurationAsync(tenantId, cancellationToken).ConfigureAwait(false)));
    }

    public async Task<MonitoringSeriesPageDto> GetSeriesAsync(int tenantId, int maximumCount, string? cursor, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!await ReadsTenantMonitoringAsync(user, tenantId, cancellationToken).ConfigureAwait(false))
            return await ReadScopedSeriesAsync(new(tenantId, MaximumCount: maximumCount), cursor, user, cancellationToken).ConfigureAwait(false);
        RequirePage(maximumCount, cursor);
        var query = await FilterSourcesAsync(new(tenantId, MaximumCount: maximumCount), user, cancellationToken).ConfigureAwait(false);
        var result = query.Source is null ? await runtime.ReadTenantAsync(tenantId, maximumCount, cursor, cancellationToken).ConfigureAwait(false) :
            await runtime.ReadTenantAsync(query, cursor, cancellationToken).ConfigureAwait(false);
        if (result.Items.Any(item => item.Series.TenantId != tenantId)) throw new InvalidOperationException("Monitoring series returned a different tenant.");
        return await ProjectSeriesPageAsync(tenantId, result, null, user, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MonitoringEventPageDto> GetEventsAsync(int tenantId, int maximumCount, string? cursor, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!await ReadsTenantMonitoringAsync(user, tenantId, cancellationToken).ConfigureAwait(false))
            return await ReadScopedEventsAsync(new(tenantId, MaximumCount: maximumCount), cursor, user, cancellationToken).ConfigureAwait(false);
        RequirePage(maximumCount, cursor);
        var query = await FilterSourcesAsync(new(tenantId, MaximumCount: maximumCount), user, cancellationToken).ConfigureAwait(false);
        var result = query.Source is null ? await runtime.ReadTenantEventsAsync(tenantId, maximumCount, cursor, cancellationToken).ConfigureAwait(false) :
            await runtime.ReadTenantEventsAsync(query, cursor, cancellationToken).ConfigureAwait(false);
        if (result.Items.Any(item => item.Series.TenantId != tenantId)) throw new InvalidOperationException("Monitoring events returned a different tenant.");
        var identities = await ReadPageIdentitiesAsync(tenantId, result.Items.Select(item => item.Series.AgentId), cancellationToken).ConfigureAwait(false);
        return Bounded(result with { ClientIdentities = identities.Items, ClientIdentitiesTruncated = identities.Truncated });
    }

    public async Task<MonitoringSeriesPageDto> GetSeriesAsync(MonitoringQueryDto requested, string? cursor, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var query = requested.Normalize();
        if (query.Source is null && query.View == MonitoringView.All && query.ClientId is null && query.Severity is null && query.Text is null && query.FromUtc is null && query.ToExclusiveUtc is null)
            return await GetSeriesAsync(query.TenantId, query.MaximumCount, cursor, user, cancellationToken).ConfigureAwait(false);
        if (!await ReadsTenantMonitoringAsync(user, query.TenantId, cancellationToken).ConfigureAwait(false))
            return await ReadScopedSeriesAsync(query, cursor, user, cancellationToken).ConfigureAwait(false);
        query = await FilterSourcesAsync(query, user, cancellationToken).ConfigureAwait(false);
        RequirePage(query.MaximumCount, cursor);
        if (query.ClientId is { } client)
            await RequireAsync(user, NetRatelPermissions.MonitoringRead, new(query.TenantId, MonitoringResourceKind.Agent, client, client), cancellationToken).ConfigureAwait(false);
        var result = await runtime.ReadTenantAsync(query, cursor, cancellationToken).ConfigureAwait(false);
        if (result.Items.Any(item => item.Series.TenantId != query.TenantId)) throw new InvalidOperationException("Monitoring series returned a different tenant.");
        return await ProjectSeriesPageAsync(query.TenantId, result, query.ClientId, user, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MonitoringEventPageDto> GetEventsAsync(MonitoringQueryDto requested, string? cursor, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var query = requested.Normalize(history: true);
        if (query.Source is null && query.ClientId is null && query.Severity is null && query.Text is null && query.FromUtc is null && query.ToExclusiveUtc is null)
            return await GetEventsAsync(query.TenantId, query.MaximumCount, cursor, user, cancellationToken).ConfigureAwait(false);
        if (!await ReadsTenantMonitoringAsync(user, query.TenantId, cancellationToken).ConfigureAwait(false))
            return await ReadScopedEventsAsync(query, cursor, user, cancellationToken).ConfigureAwait(false);
        query = await FilterSourcesAsync(query, user, cancellationToken).ConfigureAwait(false);
        RequirePage(query.MaximumCount, cursor);
        if (query.ClientId is { } client)
            await RequireAsync(user, NetRatelPermissions.MonitoringRead, new(query.TenantId, MonitoringResourceKind.Agent, client, client), cancellationToken).ConfigureAwait(false);
        var result = await runtime.ReadTenantEventsAsync(query, cursor, cancellationToken).ConfigureAwait(false);
        if (result.Items.Any(item => item.Series.TenantId != query.TenantId)) throw new InvalidOperationException("Monitoring events returned a different tenant.");
        var identities = await ReadPageIdentitiesAsync(query.TenantId, result.Items.Select(item => item.Series.AgentId), cancellationToken).ConfigureAwait(false);
        return Bounded(result with { ClientIdentities = identities.Items, ClientIdentitiesTruncated = identities.Truncated });
    }

    public async Task<MonitoringSummaryDto> GetSummaryAsync(int tenantId, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!await ReadsTenantMonitoringAsync(user, tenantId, cancellationToken).ConfigureAwait(false))
        {
            var filter = await RequireAlertScopeAsync(user, new(tenantId), NetRatelPermissions.AlertRead, cancellationToken).ConfigureAwait(false);
            await using var scoped = identityScopes!.CreateAsyncScope();
            return await scoped.ServiceProvider.GetRequiredService<MonitoringStore>().ReadScopedSummaryAsync(tenantId, filter, cancellationToken).ConfigureAwait(false);
        }
        if (identityScopes is not null && !await access.AuthorizeAsync(user, NetRatelPermissions.SensorRead, tenantId, cancellationToken).ConfigureAwait(false))
        {
            await using var scope = identityScopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<MonitoringStore>() is { } monitoring)
                return await monitoring.ReadTenantSummaryAsync(tenantId, includeSensors: false, cancellationToken).ConfigureAwait(false);
        }
        var result = await runtime.ReadTenantSummaryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (result.TenantId != tenantId) throw new InvalidOperationException("Monitoring summary returned a different tenant.");
        return result;
    }

    private async Task<MonitoringQueryDto> FilterSourcesAsync(MonitoringQueryDto query, ClaimsPrincipal user, CancellationToken ct)
    {
        if (query.Source == MonitoringSource.Infrastructure ||
            await access.AuthorizeAsync(user, NetRatelPermissions.SensorRead, query.TenantId, ct).ConfigureAwait(false)) return query;
        if (query.Source == MonitoringSource.Sensors) throw new MonitoringApiException(403, "sensor_read_required");
        return query with { Source = MonitoringSource.Infrastructure };
    }

    public async Task<ImmutableArray<MonitoringSeriesState>> GetClientAsync(int tenantId, Guid agentId, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!await ReadsTenantMonitoringAsync(user, tenantId, cancellationToken).ConfigureAwait(false))
            return (await ReadScopedSeriesAsync(new(tenantId, ClientId: agentId, MaximumCount: MonitoringLimits.MaximumRowsPerRead),
                null, user, cancellationToken).ConfigureAwait(false)).Items;
        await RequireAsync(user, NetRatelPermissions.MonitoringRead, new(tenantId, MonitoringResourceKind.Agent, agentId, agentId), cancellationToken).ConfigureAwait(false);
        await RequireAgentAsync(tenantId, agentId, cancellationToken).ConfigureAwait(false);
        var result = await runtime.GetClientAsync(new(tenantId, agentId), cancellationToken).ConfigureAwait(false);
        if (result.Any(item => item.Series.TenantId != tenantId || item.Series.AgentId != agentId &&
            (!MonitoringOfflinePresentation.IsSeries(item.Series) || item.OfflineAgentIds.IsDefault || !item.OfflineAgentIds.Contains(agentId))))
            throw new InvalidOperationException("Monitoring series returned a different client.");
        return Bounded(result);
    }

    public async Task<ImmutableArray<MonitoringPublishedFlowDto>> GetPublishedFlowsAsync(int tenantId, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        await RequireReadOrManageAsync(user, tenantId, cancellationToken).ConfigureAwait(false);
        if (!await access.AuthorizeAsync(user, NetRatelPermissions.FlowRead, tenantId, cancellationToken).ConfigureAwait(false) ||
            !await access.AuthorizeAsync(user, NetRatelPermissions.FlowExecute, tenantId, cancellationToken).ConfigureAwait(false)) return [];
        var published = await flows.ListPublishedAsync(tenantId, MonitoringLimits.MaximumRowsPerRead, cancellationToken).ConfigureAwait(false);
        return Bounded(published.Where(flow => flow.InfrastructureIssue is null && !flow.FiltersInfrastructure).ToImmutableArray());
    }

    public async Task<MonitoringClientPageDto> GetClientsAsync(int tenantId, int maximumCount, string? cursor, ClaimsPrincipal user,
        CancellationToken cancellationToken, string? search = null, bool forMetrics = false)
    {
        var authorized = await ClientPickerScopeAsync(tenantId, user, forMetrics, cancellationToken).ConfigureAwait(false);
        RequirePage(maximumCount, cursor);
        if (search?.Length > 256) throw new MonitoringApiException(400, "invalid_monitoring_search");
        Guid? previous = null;
        if (cursor is not null)
        {
            if (!Guid.TryParseExact(cursor, "N", out var parsed)) throw new MonitoringApiException(400, "invalid_monitoring_cursor");
            previous = parsed;
        }
        Guid[] selected;
        int total;
        if (identityScopes is not null)
        {
            await using var scope = identityScopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var query = AgentDirectorySearch.MatchingAgents(db, search, [tenantId]).Where(agent => agent.IsEnabled &&
                agent.Status == AgentStatus.Active && agent.RevokedAtUtc == null && agent.DeletedAtUtc == null && agent.SupersededAtUtc == null);
            if (authorized is not null) query = query.Where(agent => authorized.Contains(agent.Id));
            total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
            if (previous is { } last) query = query.Where(agent => agent.Id.CompareTo(last) > 0);
            selected = await query.OrderBy(agent => agent.Id).Select(agent => agent.Id).Take(maximumCount + 1).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var eligible = await directory.GetEligibleAgentsAsync(tenantId, cancellationToken).ConfigureAwait(false);
            var ids = (authorized is null ? eligible : eligible.Where(authorized.Contains)).Order().ToArray();
            total = ids.Length;
            selected = ids.Where(id => previous is null || id.CompareTo(previous.Value) > 0).Take(maximumCount + 1).ToArray();
        }
        var hasNext = selected.Length > maximumCount;
        selected = selected.Take(maximumCount).ToArray();
        var identities = (await ReadIdentitiesAsync(tenantId, selected, cancellationToken).ConfigureAwait(false)).ToDictionary(item => item.AgentId);
        var result = ImmutableArray.CreateBuilder<MonitoringClientDto>();
        foreach (var id in selected)
        {
            var evidence = await GetServiceSupportAsync(new(tenantId, id), cancellationToken).ConfigureAwait(false);
            var identity = identities[id];
            result.Add(new(id, identity.DisplayName, evidence.Platform, evidence.Support, evidence.Code, identity));
        }
        return new(result.ToImmutable(), hasNext && selected.Length > 0 ? selected[^1].ToString("N") : null, total);
    }

    public async Task<ImmutableArray<MonitoringClientIdentityDto>> GetClientIdentitiesAsync(int tenantId, ImmutableArray<Guid> ids,
        ClaimsPrincipal user, CancellationToken cancellationToken, bool forMetrics = false)
    {
        var authorized = await ClientPickerScopeAsync(tenantId, user, forMetrics, cancellationToken).ConfigureAwait(false);
        if (ids.IsDefault || ids.Length > MonitoringLimits.MaximumTargetClients || ids.Contains(Guid.Empty))
            throw new MonitoringApiException(400, "invalid_monitoring_identity_scope");
        if (authorized is not null) ids = ids.Where(authorized.Contains).ToImmutableArray();
        if ((forMetrics || authorized is not null) && identityScopes is not null)
        {
            await using var scope = identityScopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            ids = (await AgentDirectorySearch.Current(db.Agents.AsNoTracking()).Where(agent => agent.TenantId == tenantId && ids.Contains(agent.Id))
                .Select(agent => agent.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false)).ToImmutableArray();
        }
        return Bounded(await ReadIdentitiesAsync(tenantId, ids, cancellationToken).ConfigureAwait(false));
    }

    private async Task<Guid[]?> ClientPickerScopeAsync(int tenantId, ClaimsPrincipal user, bool forMetrics, CancellationToken ct)
    {
        if (!forMetrics)
        {
            if (await ReadsTenantMonitoringAsync(user, tenantId, ct).ConfigureAwait(false) ||
                await AllowedAsync(user, NetRatelPermissions.MonitoringManage, new(tenantId, MonitoringResourceKind.Tenant), ct).ConfigureAwait(false))
                return null;
            var active = await AlertScopeAsync(user, tenantId, NetRatelPermissions.AlertRead, ct).ConfigureAwait(false);
            var history = await AlertScopeAsync(user, tenantId, NetRatelPermissions.AlertHistoryRead, ct).ConfigureAwait(false);
            if (NoAlertResources(active) && NoAlertResources(history)) throw new MonitoringApiException(403, "monitoring_permission_required");
            return active.Clients is null || history.Clients is null ? null : active.Clients.Union(history.Clients).ToArray();
        }
        if (await AllowedAsync(user, NetRatelPermissions.MonitoringRead, new(tenantId, MonitoringResourceKind.Tenant), ct)
            .ConfigureAwait(false)) return null;
        var ids = await access.GetAuthorizedResourceIdsAsync(user, NetRatelPermissions.MetricHistoryRead, tenantId, AccessResourceKind.Client, ct)
            .ConfigureAwait(false);
        if (ids is { Length: 0 }) throw new MonitoringApiException(403, "metrics_read_required");
        return ids;
    }

    private async Task<MonitoringSeriesPageDto> ProjectSeriesPageAsync(int tenantId, MonitoringSeriesPageDto result, Guid? selectedClient,
        ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var normal = result.Items.Select(item => item.Series.AgentId).Where(id => id != Guid.Empty);
        var members = result.Items.SelectMany(item => item.OfflineAgentIds.IsDefault ? [] : item.OfflineAgentIds);
        var identities = await ReadPageIdentitiesAsync(tenantId, normal.Concat(selectedClient is { } selectedClientId ? new[] { selectedClientId } : []).Concat(members), cancellationToken).ConfigureAwait(false);
        var actions = await OccurrenceCapabilitiesAsync(tenantId, result.Items, user, cancellationToken).ConfigureAwait(false);
        return Bounded(result with
        {
            ClientIdentities = identities.Items, ClientIdentitiesTruncated = identities.Truncated, OccurrenceCapabilities = actions
        });
    }

    private async Task<(ImmutableArray<MonitoringClientIdentityDto> Items, bool Truncated)> ReadPageIdentitiesAsync(int tenantId,
        IEnumerable<Guid> requested, CancellationToken cancellationToken)
    {
        var ids = requested.Where(id => id != Guid.Empty).Distinct().Take(MonitoringLimits.MaximumTargetClients + 1).ToArray();
        var identities = await ReadIdentitiesAsync(tenantId, ids.Take(MonitoringLimits.MaximumTargetClients), cancellationToken).ConfigureAwait(false);
        var result = ImmutableArray.CreateBuilder<MonitoringClientIdentityDto>();
        var bytes = 2;
        foreach (var identity in identities)
        {
            var size = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(identity).Length + 1;
            if (bytes + size > MonitoringQueryLimits.MaximumPageIdentityBytes) break;
            result.Add(identity); bytes += size;
        }
        return (result.ToImmutable(), result.Count < ids.Length);
    }

    private async Task<ImmutableArray<MonitoringClientIdentityDto>> ReadIdentitiesAsync(int tenantId, IEnumerable<Guid> requested,
        CancellationToken cancellationToken)
    {
        var ids = requested.Distinct().ToArray();
        if (identityScopes is not null)
        {
            await using var scope = identityScopes.CreateAsyncScope();
            return await MonitoringIdentityProjection.ReadAsync(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(),
                tenantId, ids, cancellationToken).ConfigureAwait(false);
        }
        // Non-persistent adapters keep their existing interface; production uses the batched directory projection above.
        var result = ImmutableArray.CreateBuilder<MonitoringClientIdentityDto>();
        foreach (var id in ids)
        {
            var agent = await agents.GetAsync(tenantId, id, cancellationToken).ConfigureAwait(false);
            result.Add(MonitoringIdentityPresentation.Create(id, agent?.DisplayName, null, agent?.DeletedAtUtc is not null));
        }
        return result.ToImmutable();
    }

    public async Task<MonitoringTargetPreviewDto> PreviewTargetsAsync(int tenantId, MonitoringTargetPreviewRequest request, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        await RequireAsync(user, NetRatelPermissions.MonitoringManage, new(tenantId, MonitoringResourceKind.Tenant), cancellationToken).ConfigureAwait(false);
        var configuration = await GetConfigurationAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var ids = await ResolveTargetsAsync(tenantId, request.Targets, configuration, user, NetRatelPermissions.MonitoringManage, cancellationToken).ConfigureAwait(false);
        if (request.Condition is not null)
            ValidateAuthoringRule(new(tenantId, Guid.NewGuid(), 1, 1, "Preview", true, MonitoringSeverity.Warning,
                request.Targets, request.Condition, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)), preview: true);
        var identities = await ReadIdentitiesAsync(tenantId, ids, cancellationToken).ConfigureAwait(false);
        var identityMap = identities.ToDictionary(item => item.AgentId);
        if (request.FreshnessBudget is { } freshness && (freshness < MonitoringLimits.MinimumFreshness || freshness > MonitoringLimits.MaximumFreshness))
            throw new MonitoringApiException(400, "invalid_monitoring_freshness");
        var resourcesRemaining = 160;
        var details = ImmutableArray.CreateBuilder<MonitoringTargetPreviewEntryDto>();
        foreach (var id in ids.Take(100))
        {
            var identity = identityMap[id];
            var support = request.Condition?.Kind == MonitoringMetricKind.ServiceExpectedState
                ? await GetServiceSupportAsync(new(tenantId, id), cancellationToken).ConfigureAwait(false)
                : await GetMetricSupportAsync(new(tenantId, id), request.Condition, cancellationToken).ConfigureAwait(false);
            if (request.Condition?.ServicePlatform is { } selected && support.Platform is { } actual && selected != actual)
                support = (MonitoringTargetSupport.Unsupported, "platform-mismatch", support.At, actual);
            ImmutableArray<MonitoringDiskPreviewDto> disks = default;
            var inventoryTruncated = false;
            if (request.Condition?.Kind is MonitoringMetricKind.DiskFreePercent or MonitoringMetricKind.DiskFreeSpace)
            {
                var state = await telemetry.GetSnapshotAsync(new(tenantId, id), cancellationToken).ConfigureAwait(false);
                if (state.Client != new ClientKey(tenantId, id)) throw new InvalidOperationException("Telemetry projection returned a different client.");
                if (state.Latest is { } snapshot)
                {
                    var now = timeProvider.GetUtcNow();
                    var budget = request.FreshnessBudget ?? TimeSpan.FromMinutes(2);
                    var selectedDisks = snapshot.Disks.OrderBy(disk => !MonitoringDiskPolicy.Select(disk.Scope, disk.Metadata, request.Condition).Eligible)
                        .ThenBy(disk => disk.Scope, StringComparer.Ordinal).Take(Math.Min(16, resourcesRemaining)).ToArray();
                    disks = selectedDisks.Select(disk =>
                    {
                        var selection = MonitoringDiskPolicy.Select(disk.Scope, disk.Metadata, request.Condition);
                        var fresh = snapshot.IsAuthoritative && disk.CollectionId is { } collectionId && collectionId != Guid.Empty &&
                            disk.CollectionQuality == NetRatel.Application.Telemetry.TelemetryDiskCollectionQuality.Complete &&
                            disk.CollectedAtUtc is { } collected && collected <= now && now - collected <= budget;
                        return new MonitoringDiskPreviewDto(disk.Scope, selection.Eligible, selection.Reason, disk.Metadata is not null,
                            fresh, disk.CollectedAtUtc, disk.Metadata);
                    }).ToImmutableArray();
                    resourcesRemaining -= selectedDisks.Length;
                    inventoryTruncated = snapshot.DiskInventoryTruncated || snapshot.Disks.Count > selectedDisks.Length;
                }
            }
            details.Add(new(id, identity.DisplayName, support.Support, support.Code, support.At, identity, disks, inventoryTruncated));
        }
        return Bounded(new MonitoringTargetPreviewDto(ids, configuration.Revision, details.ToImmutable(), ids.Length, ids.Length > details.Count, identities));
    }

    private void ValidateAuthoringRule(MonitoringRuleDto rule, bool preview = false)
    {
        try { MonitoringContractValidator.RequireRule(rule, preview); }
        catch (MonitoringValidationException exception)
        {
            logger.LogWarning("Monitoring validation rejected: Code={ValidationCode} Field={ValidationField} TenantId={TenantId} CorrelationId={CorrelationId}",
                exception.Issue.Code, exception.Issue.Field, rule.TenantId, System.Diagnostics.Activity.Current?.TraceId.ToString() ?? "not_available");
            throw;
        }
    }

    public async Task<MonitoringConfigurationDto> SaveRuleAsync(int tenantId, Guid ruleId, MonitoringRuleWriteDto request, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        await RequireAsync(user, NetRatelPermissions.MonitoringManage, new(tenantId, MonitoringResourceKind.Rule, ruleId), cancellationToken).ConfigureAwait(false);
        var operatorId = RequireOperator(user, request.Reason);
        var current = await GetConfigurationAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (request.Rule is null || request.Rule.Condition is null || request.Rule.Targets is null || request.Rule.TenantId != tenantId || request.Rule.RuleId != ruleId)
            throw new MonitoringApiException(400, "monitoring_rule_route_mismatch");
        var existing = current.Rules.SingleOrDefault(rule => rule.RuleId == ruleId);
        var requested = request.Rule;
        if (existing?.FollowActiveFlowId is { } retainedFlow && requested.FollowActiveFlowId is null && !request.ChangeFlowBinding)
        {
            if (requested.PublishedFlowVersionId is not null) throw new MonitoringApiException(409, "explicit_flow_binding_change_required");
            requested = requested with { FollowActiveFlowId = retainedFlow };
        }
        if (requested.FollowActiveFlowId is not null && requested.PublishedFlowVersionId is not null)
            throw new MonitoringApiException(400, "ambiguous_flow_binding");
        if (request.ExpectedActiveFlowVersionId is not null && (requested.FollowActiveFlowId is null || request.ExpectedActiveFlowVersionId == Guid.Empty))
            throw new MonitoringApiException(400, "invalid_active_flow_version");
        var hasFlow = requested.FollowActiveFlowId is not null || requested.PublishedFlowVersionId is not null;
        var retainedAuthority = existing?.ExecutionPrincipalId is not null && !request.UseCurrentExecutionAuthority;
        var rule = requested with
        {
            Condition = request.Rule.Condition with
            {
                ExpectedServiceStates = request.Rule.Condition.ExpectedServiceStates.IsDefault ? [] : request.Rule.Condition.ExpectedServiceStates,
                DiskPolicy = MonitoringDiskPolicy.Normalize(request.Rule.Condition.DiskPolicy)
            },
            ExecutionPrincipalId = !hasFlow ? null : retainedAuthority ? existing!.ExecutionPrincipalId : user.FindFirstValue("netratel_principal_id"),
            ExecutionCredentialId = !hasFlow ? null : retainedAuthority ? existing!.ExecutionCredentialId : user.FindFirstValue("netratel_integration_credential_id")
        };
        ValidateAuthoringRule(rule);
        if (request.ResetPolicy is { } reset && !Enum.IsDefined(reset)) throw new MonitoringApiException(400, "invalid_monitoring_reset_policy");
        if (rule.Revision != (existing is null ? 1UL : checked(existing.Revision + 1))) throw new MonitoringApiException(409, "monitoring_rule_revision_conflict");
        var changed = existing is not null && MonitoringContractValidator.EvaluationFingerprint(existing) != MonitoringContractValidator.EvaluationFingerprint(rule);
        if ((changed && request.ResetPolicy != MonitoringConditionResetPolicy.SuspendOccurrenceAndRequireNewWindow) ||
            rule.EvaluationRevision != (changed ? checked(existing!.EvaluationRevision + 1) : existing?.EvaluationRevision ?? 1))
            throw new MonitoringApiException(400, "monitoring_reset_policy_required");
        var minimumFreshness = rule.Condition.Kind switch
        {
            MonitoringMetricKind.CpuUsagePercent => TimeSpan.FromSeconds(10),
            MonitoringMetricKind.ServiceExpectedState => TimeSpan.FromSeconds(ClientServicesLimits.DefaultWatchIntervalSeconds + 5),
            _ => TimeSpan.FromSeconds(65)
        };
        if (rule.FreshnessBudget < minimumFreshness) throw new MonitoringApiException(400, "monitoring_freshness_below_collection_cadence");
        await ResolveTargetsAsync(tenantId, rule.Targets, current, user, NetRatelPermissions.MonitoringManage, cancellationToken).ConfigureAwait(false);
        var bindingChanged = existing?.FollowActiveFlowId != rule.FollowActiveFlowId || existing?.PublishedFlowVersionId != rule.PublishedFlowVersionId;
        Guid? reviewedActiveVersion = null;
        if (hasFlow && (bindingChanged || request.UseCurrentExecutionAuthority || request.ExpectedActiveFlowVersionId is not null || existing is { Enabled: false } && rule.Enabled))
        {
            await RequireFlowSelectionAuthorityAsync(user, tenantId, cancellationToken).ConfigureAwait(false);
            var version = rule.FollowActiveFlowId is { } flowId
                ? await flows.ResolveActiveAsync(tenantId, flowId, cancellationToken).ConfigureAwait(false) : rule.PublishedFlowVersionId;
            if (request.ExpectedActiveFlowVersionId is { } expected && version != expected)
                throw new MonitoringApiException(409, "active_flow_version_conflict");
            if (version is null || !await flows.IsPublishedAsync(tenantId, version.Value, cancellationToken).ConfigureAwait(false))
                throw new MonitoringApiException(400, "published_flow_unavailable");
            if (await flows.ReadVersionAsync(tenantId, version.Value, cancellationToken).ConfigureAwait(false) is { Disabled: true })
                throw new MonitoringApiException(422, "published_flow_disabled");
            if (!await flows.IsSourceCompatibleAsync(tenantId, version.Value, sensor: false, cancellationToken).ConfigureAwait(false))
                throw new MonitoringApiException(422, "incident_template_source_incompatible");
            if (existing?.PublishedFlowVersionId is { } pinned && rule.FollowActiveFlowId is not null &&
                (rule.ExecutionPrincipalId is null || !await flows.CanFollowActiveAsync(tenantId, pinned, version.Value,
                    rule.ExecutionPrincipalId, rule.ExecutionCredentialId, cancellationToken).ConfigureAwait(false)))
                throw new MonitoringApiException(422, "monitoring_route_migration_unavailable");
            if ((retainedAuthority || request.UseCurrentExecutionAuthority || rule.FollowActiveFlowId is not null) &&
                !await flows.CanExecuteAsync(tenantId, version.Value, rule.ExecutionPrincipalId!, rule.ExecutionCredentialId, cancellationToken).ConfigureAwait(false))
                throw new MonitoringApiException(403, "monitoring_execution_authority_unavailable");
            if (rule.FollowActiveFlowId is not null) reviewedActiveVersion = version;
        }
        var candidate = current with { Rules = current.Rules.Where(item => item.RuleId != ruleId).Append(rule).ToImmutableArray() };
        await ValidateCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
        MonitoringConfigurationWriteResult saved;
        try
        {
            saved = await configurations.SaveRuleAsync(new(rule, request.ExpectedConfigurationRevision, operatorId, request.Reason, request.ResetPolicy, OperatorDisplayName(user))
                { ExpectedActiveFlowVersionId = reviewedActiveVersion }, cancellationToken).ConfigureAwait(false);
        }
        catch (MonitoringActiveFlowConflictException) { throw new MonitoringApiException(409, "active_flow_version_conflict"); }
        return await FinishConfigurationWriteAsync(saved, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MonitoringFlowBindingDto> GetFlowBindingAsync(int tenantId, Guid ruleId, ClaimsPrincipal user, CancellationToken ct)
    {
        await RequireAsync(user, NetRatelPermissions.MonitoringRead, new(tenantId, MonitoringResourceKind.Rule, ruleId), ct).ConfigureAwait(false);
        if (!await access.AuthorizeAsync(user, NetRatelPermissions.FlowRead, tenantId, ct).ConfigureAwait(false))
            throw new MonitoringApiException(403, "flow_selection_permission_required");
        var configuration = await GetConfigurationAsync(tenantId, ct).ConfigureAwait(false);
        var rule = configuration.Rules.SingleOrDefault(item => item.RuleId == ruleId) ?? throw new MonitoringApiException(404, "monitoring_rule_not_found");
        var pinned = rule.PublishedFlowVersionId is { } pin ? await flows.ReadVersionAsync(tenantId, pin, ct).ConfigureAwait(false) : null;
        var flowId = rule.FollowActiveFlowId ?? pinned?.FlowId;
        var activeId = flowId is { } flow ? await flows.ResolveActiveAsync(tenantId, flow, ct).ConfigureAwait(false) : null;
        var active = activeId is { } version ? await flows.ReadVersionAsync(tenantId, version, ct).ConfigureAwait(false) : null;
        var policy = rule.FollowActiveFlowId is not null ? MonitoringFlowBindingPolicy.FollowActive : rule.PublishedFlowVersionId is not null
            ? MonitoringFlowBindingPolicy.Pinned : MonitoringFlowBindingPolicy.DisplayOnly;
        var effective = policy == MonitoringFlowBindingPolicy.FollowActive ? active : pinned;
        var authorityReady = await CanExecuteRouteAsync(tenantId, effective, rule, ct).ConfigureAwait(false);
        var canFollow = policy == MonitoringFlowBindingPolicy.Pinned && pinned is not null && active is not null &&
            rule.ExecutionPrincipalId is { } owner &&
            await flows.IsSourceCompatibleAsync(tenantId, active.PublishedFlowVersionId, sensor: false, ct) &&
            await flows.CanFollowActiveAsync(tenantId, pinned.PublishedFlowVersionId, active.PublishedFlowVersionId, owner, rule.ExecutionCredentialId, ct);
        var code = policy == MonitoringFlowBindingPolicy.DisplayOnly ? "display_only" :
            effective is null ? "published_flow_unavailable" : authorityReady ? "monitoring_route_ready" : "monitoring_route_blocked";
        return new(ruleId, rule.Revision, configuration.Revision, policy, flowId, effective, active,
            rule.ExecutionPrincipalId, rule.ExecutionCredentialId, code, canFollow);
    }

    public async Task<MonitoringConfigurationDto> FollowActiveAsync(int tenantId, Guid ruleId, MonitoringFollowActiveRequest request,
        ClaimsPrincipal user, CancellationToken ct)
    {
        await RequireAsync(user, NetRatelPermissions.MonitoringManage, new(tenantId, MonitoringResourceKind.Rule, ruleId), ct).ConfigureAwait(false);
        await RequireFlowSelectionAuthorityAsync(user, tenantId, ct).ConfigureAwait(false);
        _ = RequireOperator(user, request.Reason);
        if (request.ExpectedPinnedVersionId == Guid.Empty || request.ExpectedActiveVersionId == Guid.Empty || request.ExpectedRuleRevision is 0 or ulong.MaxValue)
            throw new MonitoringApiException(400, "invalid_monitoring_flow_migration");
        var configuration = await GetConfigurationAsync(tenantId, ct).ConfigureAwait(false);
        var rule = configuration.Rules.SingleOrDefault(item => item.RuleId == ruleId) ?? throw new MonitoringApiException(404, "monitoring_rule_not_found");
        var source = await flows.ReadVersionAsync(tenantId, request.ExpectedPinnedVersionId, ct).ConfigureAwait(false);
        if (source is null) throw new MonitoringApiException(409, "published_flow_unavailable");
        if (rule.Revision == request.ExpectedRuleRevision + 1 && rule.FollowActiveFlowId == source.FlowId)
            return Bounded(ToDto(configuration));
        if (configuration.Revision != request.ExpectedConfigurationRevision || rule.Revision != request.ExpectedRuleRevision ||
            rule.PublishedFlowVersionId != request.ExpectedPinnedVersionId || rule.FollowActiveFlowId is not null)
            throw new MonitoringApiException(409, "monitoring_rule_revision_conflict");
        return await SaveRuleAsync(tenantId, ruleId,
            new(rule with { Revision = rule.Revision + 1, PublishedFlowVersionId = null, FollowActiveFlowId = source.FlowId },
                configuration.Revision, request.Reason)
            { ChangeFlowBinding = true, ExpectedActiveFlowVersionId = request.ExpectedActiveVersionId }, user, ct).ConfigureAwait(false);
    }

    private Task<bool> CanExecuteRouteAsync(int tenantId, MonitoringPublishedFlowDto? version, MonitoringRuleDto rule, CancellationToken ct) =>
        version is null || rule.ExecutionPrincipalId is null ? Task.FromResult(false) :
        flows.CanExecuteAsync(tenantId, version.PublishedFlowVersionId, rule.ExecutionPrincipalId, rule.ExecutionCredentialId, ct);

    public async Task<MonitoringConfigurationDto> SaveGroupAsync(int tenantId, Guid groupId, MonitoringGroupWriteDto request, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        await RequireAsync(user, NetRatelPermissions.MonitoringManage, new(tenantId, MonitoringResourceKind.Group, groupId), cancellationToken).ConfigureAwait(false);
        var operatorId = RequireOperator(user, request.Reason);
        var group = request.Group;
        if (group is null || group.TenantId != tenantId || group.GroupId != groupId || group.Name is null || group.Name.Length > MonitoringLimits.MaximumNameLength ||
            group.AgentIds.IsDefaultOrEmpty || group.AgentIds.Length > MonitoringLimits.MaximumTargetClients || group.AgentIds.Distinct().Count() != group.AgentIds.Length)
            throw new MonitoringApiException(400, "invalid_monitoring_group");
        MonitoringContractValidator.RequireReason(operatorId, group.Name);
        var current = await GetConfigurationAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var existing = current.Groups.SingleOrDefault(item => item.GroupId == groupId);
        if (group.Revision != (existing is null ? 1UL : checked(existing.Revision + 1))) throw new MonitoringApiException(409, "monitoring_group_revision_conflict");
        await ResolveTargetsAsync(tenantId, new(MonitoringTargetMode.Selected, group.AgentIds, []), current, user, NetRatelPermissions.MonitoringManage, cancellationToken).ConfigureAwait(false);
        var candidate = current with { Groups = current.Groups.Where(item => item.GroupId != groupId).Append(group).ToImmutableArray() };
        await ValidateCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
        var result = await configurations.SaveGroupAsync(new(group, request.ExpectedConfigurationRevision, operatorId, request.Reason, OperatorDisplayName(user)), cancellationToken).ConfigureAwait(false);
        return await FinishConfigurationWriteAsync(result, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MonitoringConfigurationDto> SaveBypassAsync(int tenantId, Guid bypassId, MonitoringBypassWriteDto request, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        await RequireAsync(user, NetRatelPermissions.MonitoringBypass, new(tenantId, MonitoringResourceKind.Bypass, bypassId), cancellationToken).ConfigureAwait(false);
        var operatorId = RequireOperator(user, request.Reason);
        var current = await GetConfigurationAsync(tenantId, cancellationToken).ConfigureAwait(false);
        await RequireBypassScopeAsync(current, request.RuleId, request.AgentId, request.GroupId, user, cancellationToken).ConfigureAwait(false);
        var bypass = new MonitoringBypassDto(bypassId, tenantId, request.RuleId, request.AgentId, request.ResourceKey, operatorId,
            request.Reason, timeProvider.GetUtcNow(), request.ExpiresAtUtc, request.GroupId);
        if (!MonitoringContractValidator.TryValidateBypass(bypass, out _)) throw new MonitoringApiException(400, "invalid_monitoring_bypass");
        var result = await configurations.SaveBypassAsync(new(bypass, request.ExpectedConfigurationRevision, OperatorDisplayName(user)), cancellationToken).ConfigureAwait(false);
        return await FinishConfigurationWriteAsync(result, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MonitoringConfigurationDto> DeleteAsync(int tenantId, Guid entityId, MonitoringResourceKind kind, MonitoringDeleteDto request, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var permission = kind == MonitoringResourceKind.Bypass ? NetRatelPermissions.MonitoringBypass : NetRatelPermissions.MonitoringManage;
        await RequireAsync(user, permission, new(tenantId, kind, entityId), cancellationToken).ConfigureAwait(false);
        var operatorId = RequireOperator(user, request.Reason);
        var current = await GetConfigurationAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (kind == MonitoringResourceKind.Bypass)
        {
            var bypass = current.Bypasses.SingleOrDefault(item => item.BypassId == entityId) ?? throw new MonitoringApiException(404, "monitoring_resource_not_found");
            await RequireBypassScopeAsync(current, bypass.RuleId, bypass.AgentId, bypass.GroupId, user, cancellationToken).ConfigureAwait(false);
        }
        else if ((kind == MonitoringResourceKind.Rule && current.Rules.All(item => item.RuleId != entityId)) ||
                 (kind == MonitoringResourceKind.Group && current.Groups.All(item => item.GroupId != entityId)))
            throw new MonitoringApiException(404, "monitoring_resource_not_found");
        var command = new MonitoringConfigurationDeleteRequest(tenantId, entityId, request.ExpectedConfigurationRevision, operatorId, request.Reason, OperatorDisplayName(user));
        var result = kind switch
        {
            MonitoringResourceKind.Rule => await configurations.DeleteRuleAsync(command, cancellationToken).ConfigureAwait(false),
            MonitoringResourceKind.Group => await configurations.DeleteGroupAsync(command, cancellationToken).ConfigureAwait(false),
            MonitoringResourceKind.Bypass => await configurations.DeleteBypassAsync(command, cancellationToken).ConfigureAwait(false),
            _ => throw new MonitoringApiException(400, "invalid_monitoring_resource")
        };
        return await FinishConfigurationWriteAsync(result, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MonitoringSeriesState> ActAsync(int tenantId, Guid agentId, Guid ruleId, string resourceKey,
        MonitoringOperatorActionDto request, bool clear, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var command = await AuthorizeOperatorAsync(tenantId, agentId, ruleId, resourceKey, request, clear, user, cancellationToken);
        var result = clear ? await runtime.ClearAsync(command, cancellationToken).ConfigureAwait(false) : await runtime.AcknowledgeAsync(command, cancellationToken).ConfigureAwait(false);
        if (result.Disposition != MonitoringStoreWriteDisposition.Stored || result.State is null) throw new MonitoringApiException(409, result.Code ?? "monitoring_series_conflict");
        if (result.State.Series != command.Series) throw new InvalidOperationException("Monitoring command returned a different series.");
        return Bounded(await ReadsTenantMonitoringAsync(user, tenantId, cancellationToken).ConfigureAwait(false)
            ? result.State : ScopedAlertProjection.Series(result.State));
    }

    internal async Task<MonitoringOperatorCommand> AuthorizeOperatorAsync(int tenantId, Guid agentId, Guid ruleId, string resourceKey,
        MonitoringOperatorActionDto request, bool clear, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var permission = clear ? NetRatelPermissions.MonitoringClear : NetRatelPermissions.MonitoringAcknowledge;
        if (resourceKey.StartsWith(SensorMonitoringRule.ResourcePrefix, StringComparison.Ordinal))
        {
            var sensorResource = new AccessResource(AccessResourceKind.Sensor, ruleId);
            if (!await access.AuthorizeResourceAsync(user, permission, tenantId, sensorResource, cancellationToken).ConfigureAwait(false))
                throw new MonitoringApiException(403, "sensor_alert_authority_required");
            if (identityScopes is null || request.OccurrenceId == Guid.Empty ||
                !Guid.TryParseExact(resourceKey[SensorMonitoringRule.ResourcePrefix.Length..], "N", out var condition) ||
                !await access.AuthorizeResourceAsync(user, NetRatelPermissions.SensorRead, tenantId, sensorResource, cancellationToken).ConfigureAwait(false))
                throw new MonitoringApiException(403, "sensor_alert_authority_required");
            await using var scope = identityScopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<SensorStore>();
            NetRatel.Shared.Contracts.Sensors.SensorDefinition sensor;
            try { sensor = await store.GetAsync(tenantId, ruleId, cancellationToken).ConfigureAwait(false); }
            catch (SensorStoreException) { throw new MonitoringApiException(404, "monitoring_resource_not_found"); }
            var series = SensorMonitoringRule.Key(tenantId, new(sensor.SensorId, condition, sensor.Settings.Source));
            if ((series.AgentId != agentId && agentId != Guid.Empty) ||
                !sensor.Settings.Conditions.Any(item => item.ConditionId == condition))
                throw new MonitoringApiException(404, "monitoring_resource_not_found");
            return new(series, request.OccurrenceId, RequireOperator(user, request.Reason), request.Reason, request.ExpectedStateRevision,
                request.ExpectedConfigurationRevision, request.ExpectedOperatorRevision, OperatorDisplayName(user));
        }
        var offline = MonitoringOfflinePresentation.IsSeries(new(tenantId, ruleId, agentId, resourceKey));
        var target = offline ? new(tenantId, MonitoringResourceKind.Rule, ruleId) :
            new MonitoringResource(tenantId, MonitoringResourceKind.Series, ruleId, agentId, resourceKey);
        if (!await AllowedAsync(user, permission, target, cancellationToken).ConfigureAwait(false) &&
            !await access.AuthorizeResourceAsync(user, permission, tenantId,
                new(AccessResourceKind.Client, target.AgentId.GetValueOrDefault()), cancellationToken).ConfigureAwait(false))
            throw new MonitoringApiException(403, "monitoring_permission_required");
        if (!offline) await RequireAgentAsync(tenantId, agentId, cancellationToken).ConfigureAwait(false);
        var operatorId = RequireOperator(user, request.Reason);
        var configuration = await GetConfigurationAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (configuration.Rules.All(rule => rule.RuleId != ruleId)) throw new MonitoringApiException(404, "monitoring_resource_not_found");
        if (string.IsNullOrWhiteSpace(resourceKey) || resourceKey.Length > MonitoringLimits.MaximumResourceKeyLength || resourceKey.Any(char.IsControl) || request.OccurrenceId == Guid.Empty)
            throw new MonitoringApiException(400, "invalid_monitoring_series");
        return new MonitoringOperatorCommand(new(tenantId, ruleId, agentId, resourceKey), request.OccurrenceId, operatorId, request.Reason, request.ExpectedStateRevision,
            request.ExpectedConfigurationRevision, request.ExpectedOperatorRevision, OperatorDisplayName(user));
    }

    private async Task<MonitoringConfigurationDto> FinishConfigurationWriteAsync(MonitoringConfigurationWriteResult result, CancellationToken cancellationToken)
    {
        if (result.Disposition != MonitoringConfigurationWriteDisposition.Stored)
            throw new MonitoringApiException(result.Disposition == MonitoringConfigurationWriteDisposition.NotFound ? 404 : 409, "monitoring_configuration_conflict");
        var pending = false;
        try { pending = !await watches.ReconcileTenantAsync(result.Configuration.TenantId, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            pending = true;
            logger.LogWarning(exception, "Monitoring configuration was saved; its service watch reconciliation is pending.");
        }
        return Bounded(ToDto(result.Configuration) with { WatchPolicyUpdatePending = pending });
    }

    private async Task ValidateCandidateAsync(MonitoringConfigurationSnapshot candidate, CancellationToken cancellationToken)
    {
        if (candidate.Rules.Length > MonitoringLimits.MaximumRulesPerTenant || candidate.Groups.Length > MonitoringLimits.MaximumGroupsPerTenant)
            throw new MonitoringApiException(413, "monitoring_configuration_capacity_exceeded");
        Bounded(ToDto(candidate));
        foreach (var id in await directory.GetEligibleAgentsAsync(candidate.TenantId, cancellationToken).ConfigureAwait(false))
        {
            var names = MonitoringServiceWatchPolicySource.SelectNames(candidate, id, true);
            if (!ClientServicesCoordinator.IsValidPolicy(new(1, names, ClientServicesLimits.DefaultWatchIntervalSeconds,
                ClientServicesLimits.DefaultInventoryIntervalSeconds, timeProvider.GetUtcNow().Add(ClientServicesLimits.MaximumPolicyLifetime)), timeProvider.GetUtcNow()))
                throw new MonitoringApiException(400, "service_watch_capacity_exceeded");
        }
    }

    private async Task<ImmutableArray<Guid>> ResolveTargetsAsync(int tenantId, MonitoringTargetSelectionDto targets,
        MonitoringConfigurationSnapshot configuration, ClaimsPrincipal user, string permission, CancellationToken cancellationToken)
    {
        if (targets is null || !MonitoringContractValidator.TryValidateTargets(targets, out _)) throw new MonitoringApiException(400, "invalid_monitoring_targets");
        if (targets.Mode == MonitoringTargetMode.AllEligible)
            await RequireAsync(user, NetRatelPermissions.MonitoringAllTargets, new(tenantId, MonitoringResourceKind.Tenant), cancellationToken).ConfigureAwait(false);
        foreach (var groupId in targets.GroupIds)
            await RequireAsync(user, permission, new(tenantId, MonitoringResourceKind.Group, groupId), cancellationToken).ConfigureAwait(false);
        var eligible = await directory.GetEligibleAgentsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var authorized = new HashSet<Guid>();
        foreach (var id in eligible)
            if (await AllowedAsync(user, permission, new(tenantId, MonitoringResourceKind.Agent, id, id), cancellationToken).ConfigureAwait(false)) authorized.Add(id);
        return MonitoringTargetResolver.Resolve(tenantId, targets, eligible.ToDictionary(id => id, _ => tenantId),
            configuration.Groups.ToDictionary(group => group.GroupId), authorized);
    }

    private async Task RequireBypassScopeAsync(MonitoringConfigurationSnapshot configuration, Guid? ruleId, Guid? agentId,
        Guid? groupId, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var tenantId = configuration.TenantId;
        if (ruleId is Guid rule)
        {
            await RequireAsync(user, NetRatelPermissions.MonitoringBypass, new(tenantId, MonitoringResourceKind.Rule, rule), cancellationToken).ConfigureAwait(false);
            if (configuration.Rules.All(item => item.RuleId != rule)) throw new MonitoringApiException(404, "monitoring_resource_not_found");
        }
        if (agentId is Guid agent)
        {
            await RequireAsync(user, NetRatelPermissions.MonitoringBypass, new(tenantId, MonitoringResourceKind.Agent, agent, agent), cancellationToken).ConfigureAwait(false);
            await RequireAgentAsync(tenantId, agent, cancellationToken).ConfigureAwait(false);
        }
        if (groupId is Guid group)
        {
            await RequireAsync(user, NetRatelPermissions.MonitoringBypass, new(tenantId, MonitoringResourceKind.Group, group), cancellationToken).ConfigureAwait(false);
            var selected = configuration.Groups.SingleOrDefault(item => item.GroupId == group) ?? throw new MonitoringApiException(404, "monitoring_resource_not_found");
            await ResolveTargetsAsync(tenantId, new(MonitoringTargetMode.Selected, selected.AgentIds, []), configuration, user, NetRatelPermissions.MonitoringBypass, cancellationToken).ConfigureAwait(false);
        }
        if (ruleId is null && agentId is null && groupId is null)
            await RequireAsync(user, NetRatelPermissions.MonitoringAllTargets, new(tenantId, MonitoringResourceKind.Tenant), cancellationToken).ConfigureAwait(false);
    }

    private async Task<(MonitoringTargetSupport Support, string Code, DateTimeOffset? At, ClientServicePlatform? Platform)> GetServiceSupportAsync(ClientKey client, CancellationToken cancellationToken)
    {
        var state = await services.GetSnapshotAsync(client, cancellationToken).ConfigureAwait(false);
        if (state.Client != client) throw new InvalidOperationException("Services projection returned a different client.");
        var platforms = state.LastCompleteInventory?.Services.Select(item => item.Platform).Distinct().ToArray() ?? [];
        var platform = platforms.Length == 1 ? platforms[0] : (ClientServicePlatform?)null;
        var active = sessions.GetStatus(client);
        if (active.Connected && !active.SupportsServices) return (MonitoringTargetSupport.Unsupported, "capability-not-negotiated", null, platform);
        if (state.LatestAttempt?.Status == ServiceCollectionStatus.Unsupported)
            return (MonitoringTargetSupport.Unsupported, "collection-unsupported", state.LatestAttempt.ObservedAtUtc, platform);
        if (state.LastCompleteInventory is { } complete)
            return (MonitoringTargetSupport.Supported, "cached-service-evidence", complete.ObservedAtUtc, platform);
        return (MonitoringTargetSupport.Unknown, "evidence-unavailable", null, platform);
    }

    private async Task<(MonitoringTargetSupport Support, string Code, DateTimeOffset? At, ClientServicePlatform? Platform)> GetMetricSupportAsync(ClientKey client, MonitoringConditionDto? condition, CancellationToken cancellationToken)
    {
        var state = await telemetry.GetSnapshotAsync(client, cancellationToken).ConfigureAwait(false);
        if (state.Client != client) throw new InvalidOperationException("Telemetry projection returned a different client.");
        var known = condition?.Kind == MonitoringMetricKind.CpuUsagePercent ? state.Latest?.Cpu is not null : state.Latest?.Disks.Count > 0;
        return (known ? MonitoringTargetSupport.Supported : MonitoringTargetSupport.Unknown,
            known ? "cached-metric-evidence" : "evidence-unavailable", state.Latest?.ObservedAtUtc, null);
    }

    private async Task<AgentDetailDto> RequireAgentAsync(int tenantId, Guid agentId, CancellationToken cancellationToken)
    {
        var agent = await agents.GetAsync(tenantId, agentId, cancellationToken).ConfigureAwait(false);
        if (agent is null || agent.TenantId != tenantId || agent.AgentId != agentId || agent.DeletedAtUtc is not null)
            throw new MonitoringApiException(404, "monitoring_resource_not_found");
        return agent;
    }

    private async Task<MonitoringConfigurationSnapshot> GetConfigurationAsync(int tenantId, CancellationToken cancellationToken)
    {
        var configuration = await configurations.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (configuration.TenantId != tenantId || configuration.Rules.Any(rule => rule.TenantId != tenantId) || configuration.Groups.Any(group => group.TenantId != tenantId) || configuration.Bypasses.Any(bypass => bypass.TenantId != tenantId))
            throw new InvalidOperationException("Monitoring configuration returned a different tenant.");
        return configuration;
    }

    private Task<bool> AllowedAsync(ClaimsPrincipal user, string permission, MonitoringResource resource, CancellationToken cancellationToken) => authorization.AuthorizeAsync(user, permission, resource, cancellationToken);

    private async Task RequireAsync(ClaimsPrincipal user, string permission, MonitoringResource resource, CancellationToken cancellationToken)
    {
        if (!await AllowedAsync(user, permission, resource, cancellationToken).ConfigureAwait(false)) throw new MonitoringApiException(403, "monitoring_permission_required");
    }

    private async Task RequireFlowSelectionAuthorityAsync(ClaimsPrincipal user, int tenantId, CancellationToken cancellationToken)
    {
        if (!await access.AuthorizeAsync(user, NetRatelPermissions.FlowRead, tenantId, cancellationToken).ConfigureAwait(false) ||
            !await access.AuthorizeAsync(user, NetRatelPermissions.FlowExecute, tenantId, cancellationToken).ConfigureAwait(false))
            throw new MonitoringApiException(403, "flow_selection_permission_required");
    }

    private async Task RequireReadOrManageAsync(ClaimsPrincipal user, int tenantId, CancellationToken cancellationToken)
    {
        var resource = new MonitoringResource(tenantId, MonitoringResourceKind.Tenant);
        if (!await AllowedAsync(user, NetRatelPermissions.MonitoringRead, resource, cancellationToken).ConfigureAwait(false) &&
            !await AllowedAsync(user, NetRatelPermissions.MonitoringManage, resource, cancellationToken).ConfigureAwait(false)) throw new MonitoringApiException(403, "monitoring_permission_required");
    }

    private static string? OperatorDisplayName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue("name") ?? user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : new string(name.Trim().Where(c => !char.IsControl(c)).Take(256).ToArray());
    }

    private static Guid RequireOperator(ClaimsPrincipal user, string reason)
    {
        if (!Guid.TryParse(user.FindFirstValue("netratel_principal_id"), out var operatorId) || operatorId == Guid.Empty) throw new MonitoringApiException(401, "monitoring_operator_identity_required");
        MonitoringContractValidator.RequireReason(operatorId, reason);
        return operatorId;
    }

    private static void RequirePage(int maximumCount, string? cursor)
    {
        if (maximumCount is < 1 or > MonitoringLimits.MaximumRowsPerRead || cursor?.Length > MonitoringQueryLimits.MaximumCursorLength) throw new MonitoringApiException(400, "invalid_monitoring_page");
    }

    private static MonitoringConfigurationDto ToDto(MonitoringConfigurationSnapshot configuration) => new(configuration.TenantId,
        configuration.Revision, configuration.Rules, configuration.Groups, configuration.Bypasses, configuration.GeneratedAtUtc);

    public static T Bounded<T>(T value) => MonitoringHttpSerialization.NormalizeBounded(value, MaximumHttpBytes);
}
