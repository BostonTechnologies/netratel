using System.Collections.Immutable;
using System.Data;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.IncidentDeliveries;
using NetRatel.API.Services.Monitoring;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.API.Services.Dashboard;

/// <summary>Reads durable monitoring and committed presence using independent panel permissions.</summary>
public sealed class OperationsDashboardService(IEffectiveAccessService access, IServiceScopeFactory scopes, TimeProvider clock)
{
    public async Task<OperationsDashboardDto> ReadAsync(int tenantId, int page, int pageSize,
        ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (tenantId <= 0 || page is < 0 or > 100_000 || pageSize is < 1 or > 50)
            throw new MonitoringApiException(400, "invalid_dashboard_page");
        var allowed = await OperationsDashboardAccess.ReadAsync(access, user, tenantId, cancellationToken).ConfigureAwait(false);
        if (!allowed.CanOpen) throw new MonitoringApiException(403, "dashboard_permission_required");

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        if (!await db.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId, cancellationToken).ConfigureAwait(false))
            throw new MonitoringApiException(404, "dashboard_tenant_not_found");
        var now = clock.GetUtcNow();
        var presence = allowed.CanReadFleet
            ? await OperationsDashboardQueries.PresenceAsync(db, tenantId, allowed.Fleet, now, cancellationToken).ConfigureAwait(false)
            : new DashboardPresenceCounts();
        var alerts = allowed.CanReadAlerts
            ? await OperationsDashboardQueries.AlertsAsync(db, tenantId, allowed, page, pageSize, cancellationToken).ConfigureAwait(false)
            : new DashboardAlertCounts();
        var clients = await ReadClientsAsync(db, tenantId, alerts, cancellationToken).ConfigureAwait(false);
        var deliveries = allowed.Deliveries ? scope.ServiceProvider.GetService<IncidentDeliveryQueries>() : null;
        var incidentCounts = deliveries is null ? null : await deliveries.CountAsync(tenantId, user, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var routeHealth = deliveries is null ? null : await deliveries.RouteHealthAsync(tenantId, user, cancellationToken).ConfigureAwait(false);
        return new(tenantId, presence.OnlineClients, presence.TotalClients - presence.OnlineClients,
            alerts.FiringClients, alerts.ActiveOccurrences, alerts.PendingSeries, alerts.UnknownSeries,
            alerts.SuppressedOccurrences, alerts.AlertingClients, clients, page, pageSize, now)
        {
            CanReadClients = allowed.CanReadFleet, CanReadAlerts = allowed.CanReadAlerts, CanReadJobs = allowed.RecentJobs,
            FailedIncidentDeliveries = incidentCounts, IncidentRouteHealth = routeHealth,
            SensorAlerts = OperationsDashboardQueries.SensorRows(alerts)
        };
    }

    private static async Task<ImmutableArray<OperationsAlertClientDto>> ReadClientsAsync(OrchestratorDbContext db, int tenantId,
        DashboardAlertCounts alerts, CancellationToken ct)
    {
        var rows = OperationsDashboardQueries.ClientRows(alerts);
        if (rows.Length == 0) return [];
        var identities = (await MonitoringIdentityProjection.ReadAsync(db, tenantId,
            rows.Select(row => row.AgentId), ct).ConfigureAwait(false)).ToDictionary(identity => identity.AgentId);
        return rows.Select(row => new OperationsAlertClientDto(row.AgentId, identities[row.AgentId],
            Enum.IsDefined((MonitoringSeverity)row.HighestSeverity) ? (MonitoringSeverity)row.HighestSeverity :
                throw new InvalidOperationException("invalid_monitoring_severity"),
            row.ActiveOccurrences, row.AcknowledgedOccurrences, row.FiringOccurrences, row.UnknownOccurrences, row.SuppressedOccurrences))
            .ToImmutableArray();
    }
}
