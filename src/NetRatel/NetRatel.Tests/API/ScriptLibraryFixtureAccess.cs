using System.Security.Claims;
using NetRatel.Infrastructure.Identity.Authorization;

namespace NetRatel.Tests.API;

internal sealed class ScriptLibraryFixtureAccess : IEffectiveAccessService
{
    private static int? ScopedTenant(ClaimsPrincipal principal) =>
        int.TryParse(principal.FindFirst("fixture_script_tenant")?.Value, out var id) ? id : null;

    public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult(permission == NetRatelPermissions.ScriptEdit && (ScopedTenant(principal) is not { } scoped || scoped == tenantId));

    public Task<int[]?> GetAuthorizedTenantIdsAsync(ClaimsPrincipal principal, string permission, CancellationToken cancellationToken = default) =>
        Task.FromResult<int[]?>(permission == NetRatelPermissions.ScriptEdit
            ? ScopedTenant(principal) is { } tenant ? [tenant] : null
            : []);

    public Task<bool> HasInstancePermissionAsync(ClaimsPrincipal principal, string permission, CancellationToken cancellationToken = default) =>
        AuthorizeAsync(principal, permission, null, cancellationToken);

    public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
