using System.Security.Claims;
using NetRatel.API.Services.Monitoring;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Services.Search;

internal sealed record SearchAlertAccess(int[]? Wide, AuthorizedTenantResources[]? ActiveClients,
    AuthorizedTenantResources[]? HistoryClients, AuthorizedTenantResources[]? ActiveSensors, AuthorizedTenantResources[]? HistorySensors)
{
    public bool HasActive => ActiveClients is not { Length: 0 } || ActiveSensors is not { Length: 0 };
    public bool CanSearch => Wide is not { Length: 0 } || HasActive ||
        HistoryClients is not { Length: 0 } || HistorySensors is not { Length: 0 };

    public static async Task<SearchAlertAccess> ReadAsync(ClaimsPrincipal user, IEffectiveAccessService access, CancellationToken ct)
    {
        var wide = await access.GetAuthorizedTenantIdsAsync(user, NetRatelPermissions.MonitoringRead, ct).ConfigureAwait(false);
        var active = await access.GetAuthorizedTenantResourcesAsync(user, NetRatelPermissions.AlertRead, AccessResourceKind.Client, ct).ConfigureAwait(false);
        var history = await access.GetAuthorizedTenantResourcesAsync(user, NetRatelPermissions.AlertHistoryRead, AccessResourceKind.Client, ct).ConfigureAwait(false);
        var sensors = await MonitoringAlertAccess.SensorTenantsAsync(access, user, NetRatelPermissions.AlertRead, ct).ConfigureAwait(false);
        var sensorHistory = await MonitoringAlertAccess.SensorTenantsAsync(access, user, NetRatelPermissions.AlertHistoryRead, ct).ConfigureAwait(false);
        return new(wide, active, history, sensors, sensorHistory);
    }
}
