using System.Security.Claims;
using NetRatel.Application.Scripts;
using NetRatel.Infrastructure.Identity.Authorization;

namespace NetRatel.API.Security.Authorization;

internal static class ScriptLibraryAuthorization
{
    public const string PolicyName = "ScriptLibraryAccess";

    public static async Task<ScriptLibraryQuery> WriteAsync(ClaimsPrincipal principal, IEffectiveAccessService access, CancellationToken ct)
    {
        var tenants = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.ScriptEdit, ct);
        var shared = await access.HasInstancePermissionAsync(principal, NetRatelPermissions.ScriptEdit, ct);
        return new(shared, tenants);
    }

    public static async Task<ScriptLibraryQuery> ReadAsync(ClaimsPrincipal principal, IEffectiveAccessService access,
        ScriptLibraryQuery write, CancellationToken ct)
    {
        var execute = await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.ScriptExecute, ct);
        var tenants = execute is null || write.TenantIds is null ? null : write.TenantIds.Union(execute).ToArray();
        var shared = write.IncludeShared || tenants is null || tenants.Length > 0;
        return new(shared, tenants);
    }
}
