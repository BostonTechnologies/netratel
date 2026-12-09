using Microsoft.AspNetCore.Authorization;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Security.Authorization;

public sealed class EffectiveAccessRequirement(
    string permission,
    bool instanceScope = false,
    string? legacyRequiredScope = null,
    AccessResourceKind? resourceKind = null) : IAuthorizationRequirement
{
    public string Permission { get; } = permission;
    public bool InstanceScope { get; } = instanceScope;
    public string? LegacyRequiredScope { get; } = legacyRequiredScope;
    public AccessResourceKind? ResourceKind { get; } = resourceKind;
}

public sealed class EffectiveAccessHandler(IEffectiveAccessService access) : AuthorizationHandler<EffectiveAccessRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, EffectiveAccessRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true || !NetRatelPermissions.All.Contains(requirement.Permission))
        {
            return;
        }

        if (requirement.InstanceScope)
        {
            var instanceSnapshot = await access.GetSnapshotAsync(context.User, tenantId: null).ConfigureAwait(false);
            if ((instanceSnapshot.IsLegacyOperator || instanceSnapshot.IsInstanceAdministrator) &&
                (!instanceSnapshot.IsLegacyOperator || HasLegacyScope(context.User, requirement.LegacyRequiredScope)))
            {
                context.Succeed(requirement);
            }

            return;
        }

        var tenantId = context.Resource is HttpContext http &&
                       int.TryParse(http.Request.RouteValues["tenantId"]?.ToString(), out var routeTenantId)
            ? routeTenantId
            : (int?)null;
        var snapshot = await access.GetSnapshotAsync(context.User, tenantId).ConfigureAwait(false);
        var authorized = snapshot.Permissions.Contains(requirement.Permission);
        if (!authorized && requirement.ResourceKind is { } kind && tenantId is int resourceTenant &&
            context.Resource is HttpContext target && Guid.TryParse(target.Request.RouteValues["agentId"]?.ToString(), out var agent))
            authorized = await access.AuthorizeResourceAsync(context.User, requirement.Permission, resourceTenant,
                new(kind, agent), target.RequestAborted).ConfigureAwait(false);
        if (authorized && (!snapshot.IsLegacyOperator || HasLegacyScope(context.User, requirement.LegacyRequiredScope)))
        {
            context.Succeed(requirement);
        }
    }

    private static bool HasLegacyScope(System.Security.Claims.ClaimsPrincipal principal, string? requiredScope) =>
        string.IsNullOrWhiteSpace(requiredScope) || principal.Claims
            .Where(claim => claim.Type is "scope" or "scp")
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Any(scope => string.Equals(scope, requiredScope, StringComparison.Ordinal));
}
