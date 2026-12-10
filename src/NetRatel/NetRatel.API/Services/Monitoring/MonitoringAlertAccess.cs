using System.Security.Claims;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Services.Monitoring;

internal static class MonitoringAlertAccess
{
    public static async Task<MonitoringResourceFilter> ForTenantAsync(IEffectiveAccessService access, ClaimsPrincipal user,
        int tenantId, string permission, CancellationToken ct)
    {
        var clients = await access.GetAuthorizedResourceIdsAsync(user, permission, tenantId, AccessResourceKind.Client, ct).ConfigureAwait(false);
        var sensors = await access.GetAuthorizedResourceIdsAsync(user, permission, tenantId, AccessResourceKind.Sensor, ct).ConfigureAwait(false);
        var sensorReads = await access.GetAuthorizedResourceIdsAsync(user, NetRatelPermissions.SensorRead, tenantId,
            AccessResourceKind.Sensor, ct).ConfigureAwait(false);
        return new(clients, Intersect(sensors, sensorReads));
    }

    public static async Task<AuthorizedTenantResources[]?> SensorTenantsAsync(IEffectiveAccessService access, ClaimsPrincipal user,
        string permission, CancellationToken ct)
    {
        var alerts = await access.GetAuthorizedTenantResourcesAsync(user, permission, AccessResourceKind.Sensor, ct).ConfigureAwait(false);
        if (alerts is { Length: 0 }) return [];
        var reads = await access.GetAuthorizedTenantResourcesAsync(user, NetRatelPermissions.SensorRead, AccessResourceKind.Sensor, ct).ConfigureAwait(false);
        if (alerts is null || reads is null) return alerts ?? reads;
        return alerts.Join(reads, grant => grant.TenantId, grant => grant.TenantId,
                (alert, read) => new AuthorizedTenantResources(alert.TenantId, Intersect(alert.ResourceIds, read.ResourceIds)))
            .Where(grant => grant.ResourceIds is not { Length: 0 }).ToArray();
    }

    private static Guid[]? Intersect(Guid[]? first, Guid[]? second) =>
        first is null || second is null ? first ?? second : first.Intersect(second).ToArray();
}
