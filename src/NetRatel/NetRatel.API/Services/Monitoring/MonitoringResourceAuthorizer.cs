using System.Security.Claims;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Services.Monitoring;

public enum MonitoringResourceKind { Tenant, Agent, Rule, Group, Series, Bypass }

/// <summary>A permission is always evaluated with the resource's exact application tenant.</summary>
public sealed record MonitoringResource(int TenantId, MonitoringResourceKind Kind, Guid? ResourceId = null, Guid? AgentId = null, string? ResourceKey = null);

public interface IMonitoringResourceAuthorizer
{
    Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, MonitoringResource resource, CancellationToken cancellationToken);
}

/// <summary>Tenant grants authorize owned resources; callers still validate their authoritative ownership.</summary>
public sealed class MonitoringResourceAuthorizer(IEffectiveAccessService access) : IMonitoringResourceAuthorizer
{
    private static readonly HashSet<string> Permissions = new(StringComparer.Ordinal)
    {
        NetRatelPermissions.MonitoringRead, NetRatelPermissions.MonitoringManage,
        NetRatelPermissions.MonitoringAcknowledge, NetRatelPermissions.MonitoringClear,
        NetRatelPermissions.MonitoringBypass, NetRatelPermissions.MonitoringAllTargets, NetRatelPermissions.MetricHistoryRead
    };

    public async Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, MonitoringResource resource, CancellationToken cancellationToken)
    {
        var validRequest = resource.TenantId > 0 && Enum.IsDefined(resource.Kind) && Permissions.Contains(permission) &&
            resource.ResourceId != Guid.Empty && resource.AgentId != Guid.Empty &&
            (resource.Kind is not (MonitoringResourceKind.Agent or MonitoringResourceKind.Series) || resource.AgentId.HasValue);
        if (validRequest && permission == NetRatelPermissions.MetricHistoryRead)
            return resource.AgentId is { } agent && await access.AuthorizeResourceAsync(principal, permission, resource.TenantId,
                new(AccessResourceKind.Client, agent), cancellationToken).ConfigureAwait(false);
        // An empty permission is denied by the effective-access service before it loads any grants.
        var granted = await access.AuthorizeAsync(principal, validRequest ? permission : string.Empty, resource.TenantId, cancellationToken)
            .ConfigureAwait(false);
        return validRequest && granted;
    }
}
