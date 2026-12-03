using System.Collections.Frozen;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.Infrastructure.Identity.Authorization;

public sealed record EffectiveAccessSnapshot(
    string? PrincipalId,
    bool IsLegacyOperator,
    bool IsInstanceAdministrator,
    IReadOnlySet<string> Permissions);

/// <summary>
/// The sole evaluator for application principal roles. It evaluates a
/// permission and its tenant scope together; callers must not union those
/// results independently.
/// </summary>
public interface IEffectiveAccessService
{
    Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default);
    Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the caller's complete tenant scope for one permission without
    /// separating a role's permission from the tenant to which it was granted.
    /// A null result means unrestricted instance access; an empty result denies
    /// all tenant-backed data. The fail-closed default preserves compatibility
    /// for custom evaluators until they implement scoped discovery explicitly.
    /// </summary>
    Task<int[]?> GetAuthorizedTenantIdsAsync(ClaimsPrincipal principal, string permission, CancellationToken cancellationToken = default) =>
        Task.FromResult<int[]?>([]);

    /// <summary>Checks whether a permission has instance-wide authority.</summary>
    Task<bool> HasInstancePermissionAsync(ClaimsPrincipal principal, string permission, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default);

    Task<EffectiveAccessInspection> InspectAsync(string principalId, int? tenantId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public sealed class EffectiveAccessService(NetRatelIdentityDbContext db, IConfiguration configuration, TimeProvider? clock = null) : IEffectiveAccessService
{
    private const string IntegrationCredentialIdClaimType = "netratel_integration_credential_id";
    private static readonly IReadOnlySet<string> NoPermissions = FrozenSet<string>.Empty;

    public async Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default)
    {
        if (!NetRatelPermissions.All.Contains(permission))
        {
            return false;
        }

        var snapshot = await GetSnapshotAsync(principal, tenantId, cancellationToken).ConfigureAwait(false);
        return snapshot.Permissions.Contains(permission);
    }

    public async Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default)
    {
        if (principal.Identity?.IsAuthenticated != true ||
            principal.HasClaim("token_use", "netratel_service") || principal.HasClaim("auth_mode", "service"))
            return new(null, false, false, NoPermissions);

        var principalId = principal.FindFirst("netratel_principal_id")?.Value;
        var localUser = string.IsNullOrWhiteSpace(principalId) ? null : await db.Users.AsNoTracking()
            .Where(user => user.PrincipalId == principalId)
            .Select(user => new { user.IsEnabled, user.IsInstanceAdministrator })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (localUser is { IsEnabled: false })
            return new(principalId, false, false, NoPermissions);

        var hasCredential = principal.HasClaim(x => x.Type == IntegrationCredentialIdClaimType);
        var oidc = principal.Identities.FirstOrDefault(identity => identity.IsAuthenticated && identity.AuthenticationType == "Oidc");
        var adminGroup = ConfiguredAdminGroup();
        var configuredOidcAdministrator = !hasCredential && oidc is not null && !string.IsNullOrWhiteSpace(adminGroup) &&
            oidc.HasClaim(claim => claim.Type == "groups" && string.Equals(claim.Value, adminGroup, StringComparison.Ordinal));
        if (!configuredOidcAdministrator && !hasCredential && IsLegacyOperator(principal))
        {
            return new(null, true, true, NetRatelPermissions.All);
        }

        if (string.IsNullOrWhiteSpace(principalId))
        {
            return new(null, false, false, NoPermissions);
        }

        var credentialId = principal.FindFirst(IntegrationCredentialIdClaimType)?.Value;
        var credential = string.IsNullOrWhiteSpace(credentialId) ? null : await db.IntegrationCredentials
            .AsNoTracking()
            .Include(candidate => candidate.Grants)
            .Include(candidate => candidate.InstanceGrants)
            .SingleOrDefaultAsync(candidate => candidate.Id == credentialId &&
                (candidate.Purpose == IntegrationCredentialPurpose.Api || candidate.Purpose == IntegrationCredentialPurpose.HttpMcp) &&
                candidate.RevokedAtUtc == null, cancellationToken)
            .ConfigureAwait(false);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        if (hasCredential &&
            (credential is null || credential.ExpiresAtUtc <= now || credential.OwnerPrincipalId != principalId ||
                IntegrationCredentialService.AbandonedCompromise(credential, now)))
        {
            return new(principalId, false, false, NoPermissions);
        }

        if (configuredOidcAdministrator && oidc is not null)
        {
            // An explicit browser administrator mapping uses the same instance authority as a local administrator.
            var issuer = oidc.FindFirst("iss")?.Value.Trim();
            var subject = oidc.FindFirst("sub")?.Value.Trim();
            var bound = !string.IsNullOrWhiteSpace(issuer) && !string.IsNullOrWhiteSpace(subject) &&
                await db.ApplicationPrincipals.AsNoTracking().AnyAsync(candidate => candidate.Id == principalId &&
                    candidate.ExternalIssuer == issuer && candidate.ExternalSubject == subject, cancellationToken).ConfigureAwait(false);
            return new(principalId, false, bound, bound ? NetRatelPermissions.All : NoPermissions);
        }

        var localInstanceAdministrator = localUser is { IsInstanceAdministrator: true };

        var externalOperator = false;
        if (principal.Identity?.AuthenticationType == "NetclawSavedAuthority")
        {
            var saved = await db.ApplicationPrincipals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == principalId, cancellationToken).ConfigureAwait(false);
            if (saved?.ExternalAuthorityExpiresAtUtc > DateTimeOffset.UtcNow && saved.ExternalAuthorityClaimsJson is { } json)
            {
                var facts = JsonSerializer.Deserialize<ExternalAuthorityClaim[]>(json) ?? [];
                externalOperator = IsLegacyOperator(new ClaimsPrincipal(new ClaimsIdentity(facts.Select(x => new Claim(x.Type, x.Value)), "ValidatedOidcAuthority")));
            }
        }

        var assignments = await DirectAssignments(principalId)
            .Where(assignment => assignment.TenantId == null || assignment.TenantId == tenantId)
            .Select(assignment => new
            {
                assignment.TenantId,
                assignment.Role!.IsInstanceAdministratorRole,
                Permissions = assignment.Role.Permissions.Select(permission => permission.Permission)
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var permissions = assignments
            .SelectMany(assignment => assignment.Permissions)
            .Where(NetRatelPermissions.All.Contains)
            .ToHashSet(StringComparer.Ordinal);
        if (tenantId is int tenant)
        {
            var groupPermissions = await GroupAssignments(principalId)
                .Where(assignment => assignment.Group!.TenantId == tenant)
                .SelectMany(assignment => assignment.Role!.Permissions.Select(permission => permission.Permission))
                .ToArrayAsync(cancellationToken).ConfigureAwait(false);
            permissions.UnionWith(groupPermissions.Where(NetRatelPermissions.All.Contains));
        }
        var assignedInstanceAdministrator = assignments.Any(assignment =>
            assignment.TenantId is null && assignment.IsInstanceAdministratorRole);
        var administrator = localInstanceAdministrator || assignedInstanceAdministrator || externalOperator;

        if (credential is not null)
        {
            if (administrator)
            {
                permissions = NetRatelPermissions.All.ToHashSet(StringComparer.Ordinal);
            }

            var granted = (tenantId is null
                    ? credential.InstanceGrants.Select(grant => grant.Permission)
                    : credential.Grants.Where(grant => grant.TenantId == tenantId).Select(grant => grant.Permission))
                .ToHashSet(StringComparer.Ordinal);
            permissions.IntersectWith(granted);

            // A bearer credential is always attenuated. It cannot turn the
            // owner's instance-administrator status into wildcard authority.
            return new(principalId, false, false, permissions);
        }

        return new(principalId, false, administrator, administrator ? NetRatelPermissions.All : permissions);
    }

    public async Task<int[]?> GetAuthorizedTenantIdsAsync(ClaimsPrincipal principal, string permission, CancellationToken cancellationToken = default)
    {
        if (!NetRatelPermissions.All.Contains(permission))
        {
            return [];
        }

        var instance = await GetSnapshotAsync(principal, tenantId: null, cancellationToken).ConfigureAwait(false);
        if (instance.IsLegacyOperator || instance.IsInstanceAdministrator || instance.Permissions.Contains(permission))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(instance.PrincipalId))
        {
            return [];
        }

        var credentialId = principal.FindFirst(IntegrationCredentialIdClaimType)?.Value;
        if (principal.HasClaim(x => x.Type == IntegrationCredentialIdClaimType))
        {
            if (string.IsNullOrWhiteSpace(credentialId)) return [];
            var candidateTenantIds = await db.IntegrationCredentialGrants.AsNoTracking()
                .Where(grant => grant.CredentialId == credentialId && grant.Permission == permission)
                .Select(grant => grant.TenantId)
                .Distinct()
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);
            var authorized = new List<int>(candidateTenantIds.Length);
            foreach (var tenantId in candidateTenantIds)
            {
                if (await AuthorizeAsync(principal, permission, tenantId, cancellationToken).ConfigureAwait(false))
                    authorized.Add(tenantId);
            }
            return authorized.ToArray();
        }

        if (await db.Users.AsNoTracking().AnyAsync(user => user.PrincipalId == instance.PrincipalId && !user.IsEnabled, cancellationToken)
                .ConfigureAwait(false)) return [];

        var direct = DirectAssignments(instance.PrincipalId).Where(assignment => assignment.TenantId != null)
            .Where(assignment => assignment.Role!.Permissions.Any(rolePermission => rolePermission.Permission == permission))
            .Select(assignment => assignment.TenantId!.Value);
        var groups = GroupAssignments(instance.PrincipalId)
            .Where(assignment => assignment.Role!.Permissions.Any(rolePermission => rolePermission.Permission == permission))
            .Select(assignment => assignment.Group!.TenantId);
        return await direct.Concat(groups)
            .Distinct()
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<EffectiveAccessInspection> InspectAsync(string principalId, int? tenantId, CancellationToken cancellationToken = default)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new("netratel_principal_id", principalId)], "NetclawSavedAuthority"));
        var snapshot = await GetSnapshotAsync(principal, tenantId, cancellationToken).ConfigureAwait(false);
        if (snapshot.Permissions.Count == 0) return new(principalId, tenantId, false, []);

        var assignments = await DirectAssignments(principalId)
            .Where(assignment => assignment.TenantId == null || assignment.TenantId == tenantId)
            .Select(assignment => new
            {
                assignment.RoleId,
                assignment.Role!.Name,
                assignment.TenantId,
                Permissions = assignment.Role.Permissions.Select(permission => permission.Permission)
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var grants = assignments.SelectMany(assignment => assignment.Permissions.Select(permission => new EffectiveAccessGrant(
            permission, "Direct assignment", assignment.RoleId, assignment.Name, null, null, assignment.TenantId))).ToList();
        if (tenantId is int tenant)
        {
            var groups = await GroupAssignments(principalId).Where(assignment => assignment.Group!.TenantId == tenant)
                .Select(assignment => new
                {
                    assignment.RoleId,
                    RoleName = assignment.Role!.Name,
                    assignment.GroupId,
                    GroupName = assignment.Group!.Name,
                    Permissions = assignment.Role.Permissions.Select(permission => permission.Permission)
                })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            grants.AddRange(groups.SelectMany(assignment => assignment.Permissions.Select(permission => new EffectiveAccessGrant(
                permission, "Group inheritance", assignment.RoleId, assignment.RoleName, assignment.GroupId, assignment.GroupName, tenant))));
        }
        if (snapshot.IsInstanceAdministrator)
        {
            grants.AddRange(snapshot.Permissions.Select(permission => new EffectiveAccessGrant(permission,
                "Instance administrator authority", null, null, null, null, null)));
        }
        return new(principalId, tenantId, snapshot.IsInstanceAdministrator,
            grants.Where(grant => snapshot.Permissions.Contains(grant.Permission))
                .OrderBy(grant => grant.Permission, StringComparer.Ordinal).ThenBy(grant => grant.Source, StringComparer.Ordinal).ToArray())
        {
            Constraints = snapshot.Permissions.Select(DescribeConstraint)
                .Where(item => item.AdditionalPermissions.Count > 0 || item.AdditionalPolicy is not null)
                .OrderBy(item => item.Permission, StringComparer.Ordinal).ToArray()
        };
    }

    private static EffectiveAccessConstraint DescribeConstraint(string permission) => new(permission,
        NetRatelPermissionCatalog.ById[permission].Dependencies ?? [], permission switch
        {
            NetRatelPermissions.RemoteSupport => "Remote Support requires an eligible Client and a tenant and device policy that allows viewing.",
            NetRatelPermissions.RemoteSupportControl => "Control requires an effective attended-control policy, a compatible Client with input capability, live frames and separate Windows consent.",
            NetRatelPermissions.ComputerUseControl or NetRatelPermissions.ComputerUseView => "Computer Use applies provider, window, session ownership and review policies.",
            NetRatelPermissions.SensorRun => "Sensor probes require tenant target policy and client eligibility.",
            NetRatelPermissions.JobManagement or NetRatelPermissions.ScriptExecute or NetRatelPermissions.TerminalAccess =>
                "Execution can require current target, session, review or run-as admission.",
            NetRatelPermissions.SecretUse or NetRatelPermissions.SecretReveal or NetRatelPermissions.RunAs =>
                "Secret and run-as requests apply resource, credential and session restrictions.",
            NetRatelPermissions.McpConnectivityTest => "The reviewed MCP control-plane policy must admit the exact bounded probe.",
            _ => null
        });

    private IQueryable<PrincipalRoleAssignment> DirectAssignments(string principalId) => db.PrincipalRoleAssignments.AsNoTracking()
        .Where(assignment => assignment.PrincipalId == principalId && assignment.Role!.ArchivedAtUtc == null &&
            (assignment.Role.TenantId == null || assignment.Role.TenantId == assignment.TenantId));

    private IQueryable<AccessGroupRoleAssignment> GroupAssignments(string principalId) => db.AccessGroupRoleAssignments.AsNoTracking()
        .Where(assignment => assignment.Role!.ArchivedAtUtc == null && !assignment.Role.IsInstanceAdministratorRole &&
            (assignment.Role.TenantId == null || assignment.Role.TenantId == assignment.Group!.TenantId))
        .Where(assignment => db.AccessGroupMemberships.Any(member => member.GroupId == assignment.GroupId && member.PrincipalId == principalId) &&
            db.TenantMemberships.Any(membership => membership.PrincipalId == principalId && membership.TenantId == assignment.Group!.TenantId));

    public async Task<bool> HasInstancePermissionAsync(ClaimsPrincipal principal, string permission, CancellationToken cancellationToken = default)
    {
        if (!NetRatelPermissions.All.Contains(permission))
        {
            return false;
        }

        var instance = await GetSnapshotAsync(principal, tenantId: null, cancellationToken).ConfigureAwait(false);
        return instance.IsLegacyOperator || instance.IsInstanceAdministrator || instance.Permissions.Contains(permission);
    }

    public async Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default)
    {
        var existingNames = await db.AccessRoles
            .Where(role => role.IsBuiltIn)
            .Select(role => role.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var known = existingNames.ToHashSet(StringComparer.Ordinal);

        foreach (var definition in BuiltInAccessRoleCatalog.Definitions.Where(definition => !known.Contains(definition.Name)))
        {
            var role = new AccessRole
            {
                Name = definition.Name,
                Description = definition.Description,
                IsBuiltIn = true,
                IsInstanceAdministratorRole = definition.IsInstanceAdministratorRole,
                DelegationRank = definition.DelegationRank
            };
            foreach (var permission in definition.Permissions)
            {
                role.Permissions.Add(new AccessRolePermission { Permission = permission });
            }

            db.AccessRoles.Add(role);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool IsLegacyOperator(ClaimsPrincipal principal)
    {
        var configuredGroup = ConfiguredAdminGroup();
        return principal.Claims.Any(claim =>
                   (claim.Type is "roles" or ClaimTypes.Role) &&
                   string.Equals(claim.Value, "Operator", StringComparison.OrdinalIgnoreCase)) ||
               principal.Claims.Any(claim => claim.Type == "groups" &&
                   (string.Equals(claim.Value, "Operator", StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(configuredGroup) && string.Equals(claim.Value, configuredGroup, StringComparison.OrdinalIgnoreCase))));
    }

    private string? ConfiguredAdminGroup() => configuration["Authorization:Oidc:AdminGroupId"]
        ?? configuration["Authorization:Azure:AdminGroupId"]
        ?? configuration["AzureAd:AdminGroupId"]
        ?? configuration["Jwt:AdminGroupId"];
}
