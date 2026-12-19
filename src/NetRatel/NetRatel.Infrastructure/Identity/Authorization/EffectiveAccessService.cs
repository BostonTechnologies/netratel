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
    IReadOnlySet<string> Permissions)
{
    internal IReadOnlyList<EffectiveResourceGrant> ResourceGrants { get; init; } = [];
}

internal sealed record EffectiveResourceGrant(string AssignmentId, string RoleId, string RoleName, long RoleRevision,
    string? GroupId, string? GroupName, long? GroupRevision, int TenantId, AccessResourceScope Scope, string[] Permissions);

/// <summary>A null resource ID list includes all resources of the requested kind in this tenant.</summary>
public sealed record AuthorizedTenantResources(int TenantId, Guid[]? ResourceIds);

/// <summary>
/// The sole evaluator for application principal roles. It evaluates a
/// permission and its tenant scope together; callers must not union those
/// results independently.
/// </summary>
public interface IEffectiveAccessService
{
    Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default);
    // Browser extensions require an actual tenant role grant even for administrators.
    Task<bool> HasExplicitClientGrantAsync(ClaimsPrincipal principal, string permission, int tenantId, Guid client,
        CancellationToken ct) => Task.FromResult(false);

    Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default);

    async Task<Guid[]?> GetAuthorizedResourceIdsAsync(ClaimsPrincipal principal, string permission, int tenantId,
        AccessResourceKind kind, CancellationToken cancellationToken = default) =>
        await AuthorizeAsync(principal, permission, tenantId, cancellationToken).ConfigureAwait(false) ? null : [];

    async Task<AuthorizedTenantResources[]?> GetAuthorizedTenantResourcesAsync(ClaimsPrincipal principal, string permission,
        AccessResourceKind kind, CancellationToken cancellationToken = default)
    {
        var tenants = await GetAuthorizedTenantIdsAsync(principal, permission, cancellationToken).ConfigureAwait(false);
        return tenants?.Select(tenant => new AuthorizedTenantResources(tenant, null)).ToArray();
    }

    async Task<bool> AuthorizeResourceAsync(ClaimsPrincipal principal, string permission, int tenantId,
        AccessResource resource, CancellationToken cancellationToken = default)
    {
        if (tenantId <= 0 || resource.Id == Guid.Empty || !Enum.IsDefined(resource.Kind)) return false;
        var ids = await GetAuthorizedResourceIdsAsync(principal, permission, tenantId, resource.Kind, cancellationToken).ConfigureAwait(false);
        return ids is null || ids.Contains(resource.Id);
    }

    Task<Guid[]?> GetWindowsCredentialProfileIdsAsync(ClaimsPrincipal principal, int tenantId, Guid agentId,
        CancellationToken cancellationToken = default) => Task.FromResult<Guid[]?>([]);

    Task<Guid[]> GetTerminalCredentialProfileIdsAsync(ClaimsPrincipal principal, int tenantId, Guid agentId,
        CancellationToken cancellationToken = default) => Task.FromResult<Guid[]>([]);

    Task<bool> HasRestrictedGrantsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default) => Task.FromResult(false);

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

    public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default) =>
        ReadSnapshotAsync(principal, tenantId, includeResources: false, cancellationToken);

    private async Task<EffectiveAccessSnapshot> ReadSnapshotAsync(ClaimsPrincipal principal, int? tenantId,
        bool includeResources, CancellationToken cancellationToken)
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

        var assignments = await TenantWide(DirectAssignments(principalId))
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
            var groupPermissions = await TenantWide(GroupAssignments(principalId))
                .Where(assignment => assignment.Group!.TenantId == tenant)
                .SelectMany(assignment => assignment.Role!.Permissions.Select(permission => permission.Permission))
                .ToArrayAsync(cancellationToken).ConfigureAwait(false);
            permissions.UnionWith(groupPermissions.Where(NetRatelPermissions.All.Contains));
        }
        var assignedInstanceAdministrator = assignments.Any(assignment =>
            assignment.TenantId is null && assignment.IsInstanceAdministratorRole);
        var administrator = localInstanceAdministrator || assignedInstanceAdministrator || externalOperator;
        var resourceGrants = includeResources && tenantId is int resourceTenant && (!administrator || credential is not null)
            ? await ReadResourceGrantsAsync(principalId, resourceTenant, cancellationToken).ConfigureAwait(false)
            : [];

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
            return new(principalId, false, false, permissions)
            {
                ResourceGrants = resourceGrants.Select(grant => grant with
                    { Permissions = grant.Permissions.Where(granted.Contains).ToArray() }).ToArray()
            };
        }

        return new(principalId, false, administrator, administrator ? NetRatelPermissions.All : permissions) { ResourceGrants = resourceGrants };
    }

    public async Task<bool> HasExplicitClientGrantAsync(ClaimsPrincipal principal, string permission, int tenantId,
        Guid client, CancellationToken ct)
    {
        if (principal.HasClaim(c => c.Type == IntegrationCredentialIdClaimType) ||
            principal.FindFirstValue("netratel_principal_id") is not { Length: > 0 } id ||
            !await ((IEffectiveAccessService)this).AuthorizeResourceAsync(principal, permission, tenantId, new(AccessResourceKind.Client, client), ct))
            return false;

        var direct = DirectAssignments(id).Where(a => a.TenantId == tenantId && !a.Role!.IsInstanceAdministratorRole &&
            a.Role.Permissions.Any(p => p.Permission == permission))
            .Select(a => new { Role = a.Role!.ResourceScopeJson, Grant = a.ResourceScopeJson });
        var groups = GroupAssignments(id).Where(a => a.Group!.TenantId == tenantId &&
            a.Role!.Permissions.Any(p => p.Permission == permission))
            .Select(a => new { Role = a.Role!.ResourceScopeJson, Grant = a.ResourceScopeJson });
        var grants = await direct.Concat(groups).ToArrayAsync(ct);
        return grants.Any(a => ReadScope(a.Role, a.Grant).For(AccessResourceKind.Client) is { } selection &&
            (selection.Mode == AccessResourceMode.All || selection.Mode == AccessResourceMode.Selected &&
                selection.Ids?.Contains(client) == true));
    }

    public async Task<Guid[]?> GetAuthorizedResourceIdsAsync(ClaimsPrincipal principal, string permission, int tenantId,
        AccessResourceKind kind, CancellationToken cancellationToken = default)
    {
        if (tenantId <= 0 || !NetRatelPermissions.All.Contains(permission) || !Enum.IsDefined(kind)) return [];
        var snapshot = await ReadSnapshotAsync(principal, tenantId, includeResources: true, cancellationToken).ConfigureAwait(false);
        if (snapshot.Permissions.Contains(permission) ||
            LegacyResourcePermission(permission) is { } legacy && snapshot.Permissions.Contains(legacy)) return null;

        var selections = snapshot.ResourceGrants.Where(grant => grant.Permissions.Contains(permission, StringComparer.Ordinal))
            .Select(grant => grant.Scope.For(kind)).ToArray();
        if (selections.Any(selection => selection?.Mode == AccessResourceMode.All)) return null;
        return selections.Where(selection => selection?.Mode == AccessResourceMode.Selected)
            .SelectMany(selection => selection!.Ids ?? []).Distinct().ToArray();
    }

    public async Task<Guid[]?> GetWindowsCredentialProfileIdsAsync(ClaimsPrincipal principal, int tenantId, Guid agentId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId <= 0 || agentId == Guid.Empty || principal.HasClaim(c => c.Type == "netratel_integration_credential_id")) return [];
        var current = await ReadSnapshotAsync(principal, tenantId, includeResources: true, cancellationToken).ConfigureAwait(false);
        if (current.IsInstanceAdministrator) return null;
        if (current.PrincipalId is not { } principalId || !await db.TenantMemberships.AsNoTracking()
            .AnyAsync(m => m.PrincipalId == principalId && m.TenantId == tenantId, cancellationToken).ConfigureAwait(false))
            return [];
        var client = new AccessResource(AccessResourceKind.Client, agentId);
        // The device, operation and saved account must be on the same assignment.
        return current.ResourceGrants.Where(grant =>
                grant.Permissions.Contains(NetRatelPermissions.RemoteSupport, StringComparer.Ordinal) &&
                grant.Permissions.Contains(NetRatelPermissions.ManagedRemoteAccess, StringComparer.Ordinal) &&
                grant.Permissions.Contains(NetRatelPermissions.RunAs, StringComparer.Ordinal) &&
                grant.Permissions.Contains(NetRatelPermissions.SecretUse, StringComparer.Ordinal) &&
                AccessResourceScopeStorage.Allows(grant.Scope, client))
            .Select(grant => grant.Scope.CredentialProfiles)
            .Where(selection => selection?.Mode == AccessResourceMode.Selected)
            .SelectMany(selection => selection!.Ids ?? []).Distinct().ToArray();
    }

    public async Task<Guid[]> GetTerminalCredentialProfileIdsAsync(ClaimsPrincipal principal, int tenantId, Guid agentId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId <= 0 || agentId == Guid.Empty) return [];
        var snapshot = await ReadSnapshotAsync(principal, tenantId, includeResources: true, cancellationToken).ConfigureAwait(false);
        var client = new AccessResource(AccessResourceKind.Client, agentId);
        return snapshot.ResourceGrants.Where(grant => grant.Permissions.Contains(NetRatelPermissions.TerminalAccess, StringComparer.Ordinal) &&
                grant.Permissions.Contains(NetRatelPermissions.RunAs, StringComparer.Ordinal) &&
                grant.Permissions.Contains(NetRatelPermissions.SecretUse, StringComparer.Ordinal) && AccessResourceScopeStorage.Allows(grant.Scope, client))
            .Select(grant => grant.Scope.CredentialProfiles)
            .Where(selection => selection?.Mode == AccessResourceMode.Selected)
            .SelectMany(selection => selection!.Ids ?? []).Distinct().ToArray();
    }

    public async Task<bool> HasRestrictedGrantsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        if (principal.FindFirstValue("netratel_principal_id") is not { Length: > 0 } id) return false;
        if (await db.ApplicationPrincipals.AsNoTracking().AnyAsync(candidate => candidate.Id == id && candidate.RequiresResourceAuthorization,
            cancellationToken).ConfigureAwait(false)) return true;
        const string wide = AccessResourceScopeStorage.TenantWide;
        if (await DirectAssignments(id).AnyAsync(grant => grant.ResourceScopeJson != wide || grant.Role!.ResourceScopeJson != wide, cancellationToken)
            .ConfigureAwait(false)) return true;
        return await GroupAssignments(id).AnyAsync(grant => grant.ResourceScopeJson != wide || grant.Role!.ResourceScopeJson != wide, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AuthorizedTenantResources[]?> GetAuthorizedTenantResourcesAsync(ClaimsPrincipal principal, string permission,
        AccessResourceKind kind, CancellationToken cancellationToken = default)
    {
        if (!NetRatelPermissions.All.Contains(permission) || !Enum.IsDefined(kind)) return [];
        var broad = await GetAuthorizedTenantIdsAsync(principal, permission, cancellationToken).ConfigureAwait(false);
        if (broad is null) return null;
        if (LegacyResourcePermission(permission) is { } legacy)
        {
            var compatible = await GetAuthorizedTenantIdsAsync(principal, legacy, cancellationToken).ConfigureAwait(false);
            if (compatible is null) return null;
            broad = broad.Union(compatible).ToArray();
        }

        var result = broad.Select(tenant => new AuthorizedTenantResources(tenant, null)).ToList();
        if (principal.Identity?.IsAuthenticated != true || principal.FindFirstValue("netratel_principal_id") is not { Length: > 0 } principalId)
            return result.ToArray();

        var direct = DirectAssignments(principalId)
            .Where(grant => grant.TenantId.HasValue && !broad.Contains(grant.TenantId.Value) &&
                grant.Role!.Permissions.Any(item => item.Permission == permission))
            .Select(grant => grant.TenantId!.Value);
        var groups = GroupAssignments(principalId)
            .Where(grant => !broad.Contains(grant.Group!.TenantId) && grant.Role!.Permissions.Any(item => item.Permission == permission))
            .Select(grant => grant.Group!.TenantId);
        var candidates = await direct.Union(groups).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        foreach (var candidate in candidates)
        {
            var ids = await GetAuthorizedResourceIdsAsync(principal, permission, candidate, kind, cancellationToken).ConfigureAwait(false);
            if (ids is not { Length: 0 }) result.Add(new(candidate, ids));
        }
        return result.ToArray();
    }

    private static string? LegacyResourcePermission(string permission) => permission switch
    {
        NetRatelPermissions.ClientRead => NetRatelPermissions.ClientManagement,
        NetRatelPermissions.MetricHistoryRead or NetRatelPermissions.AlertRead or NetRatelPermissions.AlertHistoryRead => NetRatelPermissions.MonitoringRead,
        NetRatelPermissions.SensorHistoryRead => NetRatelPermissions.SensorRead,
        _ => null
    };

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

        var direct = TenantWide(DirectAssignments(instance.PrincipalId)).Where(assignment => assignment.TenantId != null)
            .Where(assignment => assignment.Role!.Permissions.Any(rolePermission => rolePermission.Permission == permission))
            .Select(assignment => assignment.TenantId!.Value);
        var groups = TenantWide(GroupAssignments(instance.PrincipalId))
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
        var snapshot = await ReadSnapshotAsync(principal, tenantId, includeResources: true, cancellationToken).ConfigureAwait(false);
        if (snapshot.Permissions.Count == 0 && snapshot.ResourceGrants.Count == 0) return new(principalId, tenantId, false, []);

        var assignments = await TenantWide(DirectAssignments(principalId))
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
            var groups = await TenantWide(GroupAssignments(principalId)).Where(assignment => assignment.Group!.TenantId == tenant)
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
        grants.RemoveAll(grant => !snapshot.Permissions.Contains(grant.Permission));
        grants.AddRange(snapshot.ResourceGrants.SelectMany(grant => grant.Permissions.Select(permission => new EffectiveAccessGrant(
            permission, grant.GroupId is null ? "Direct assignment" : "Group inheritance", grant.RoleId, grant.RoleName, grant.GroupId, grant.GroupName, grant.TenantId)
        {
            ResourceScope = grant.Scope,
            RoleRevision = grant.RoleRevision,
            AssignmentId = grant.AssignmentId,
            GroupRevision = grant.GroupRevision
        })));
        return new(principalId, tenantId, snapshot.IsInstanceAdministrator,
            grants.OrderBy(grant => grant.Permission, StringComparer.Ordinal).ThenBy(grant => grant.Source, StringComparer.Ordinal).ToArray())
        {
            Constraints = grants.Select(grant => grant.Permission).Distinct(StringComparer.Ordinal).Select(DescribeConstraint)
                .Where(item => item.AdditionalPermissions.Count > 0 || item.AdditionalPolicy is not null)
                .OrderBy(item => item.Permission, StringComparer.Ordinal).ToArray()
        };
    }

    private async Task<EffectiveResourceGrant[]> ReadResourceGrantsAsync(string principalId, int tenantId, CancellationToken ct)
    {
        const string wide = AccessResourceScopeStorage.TenantWide;
        var direct = await DirectAssignments(principalId)
            .Where(grant => grant.TenantId == tenantId && (grant.ResourceScopeJson != wide || grant.Role!.ResourceScopeJson != wide))
            .Select(grant => new { grant.Id, grant.RoleId, grant.Role!.Name, grant.Role!.Revision,
                RoleScope = grant.Role!.ResourceScopeJson, GrantScope = grant.ResourceScopeJson,
                Permissions = grant.Role!.Permissions.Select(item => item.Permission).ToArray() })
            .ToArrayAsync(ct).ConfigureAwait(false);
        var groups = await GroupAssignments(principalId)
            .Where(grant => grant.Group!.TenantId == tenantId && (grant.ResourceScopeJson != wide || grant.Role!.ResourceScopeJson != wide))
            .Select(grant => new { grant.GroupId, GroupName = grant.Group!.Name, GroupRevision = grant.Group!.Revision,
                grant.RoleId, grant.Role!.Name, grant.Role!.Revision, RoleScope = grant.Role!.ResourceScopeJson,
                GrantScope = grant.ResourceScopeJson, Permissions = grant.Role!.Permissions.Select(item => item.Permission).ToArray() })
            .ToArrayAsync(ct).ConfigureAwait(false);
        return [..direct.Select(grant => new EffectiveResourceGrant(grant.Id, grant.RoleId, grant.Name, grant.Revision,
                    null, null, null, tenantId, ReadScope(grant.RoleScope, grant.GrantScope), KnownPermissions(grant.Permissions))),
                ..groups.Select(grant => new EffectiveResourceGrant($"{grant.GroupId}/{grant.RoleId}", grant.RoleId, grant.Name, grant.Revision,
                    grant.GroupId, grant.GroupName, grant.GroupRevision, tenantId, ReadScope(grant.RoleScope, grant.GrantScope), KnownPermissions(grant.Permissions)))];
    }

    private static AccessResourceScope ReadScope(string role, string grant) =>
        AccessResourceScopeStorage.Intersect(AccessResourceScopeStorage.Read(role), AccessResourceScopeStorage.Read(grant)) ?? new();

    private static string[] KnownPermissions(string[] permissions) => permissions.Where(NetRatelPermissions.All.Contains).ToArray();

    private static IQueryable<PrincipalRoleAssignment> TenantWide(IQueryable<PrincipalRoleAssignment> grants) =>
        grants.Where(grant => grant.ResourceScopeJson == AccessResourceScopeStorage.TenantWide &&
            grant.Role!.ResourceScopeJson == AccessResourceScopeStorage.TenantWide);

    private static IQueryable<AccessGroupRoleAssignment> TenantWide(IQueryable<AccessGroupRoleAssignment> grants) =>
        grants.Where(grant => grant.ResourceScopeJson == AccessResourceScopeStorage.TenantWide &&
            grant.Role!.ResourceScopeJson == AccessResourceScopeStorage.TenantWide);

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
