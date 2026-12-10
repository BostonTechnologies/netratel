using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Security;
using NetRatel.API.Bootstrap;
using NetRatel.API.Services.Search;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Endpoints.Auth;

/// <summary>
/// Instance-administrator APIs for role definitions and explicit principal
/// assignments. The browser editor consumes these routes, but the API remains
/// the authoritative boundary for every mutation.
/// </summary>
public static partial class AccessAdministrationEndpoints
{
    public static IEndpointRouteBuilder MapAccessAdministrationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/access/self", async (
            ClaimsPrincipal principal,
            IEffectiveAccessService access,
            HttpContext http,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var snapshot = await access.GetSnapshotAsync(principal, tenantId: null, ct).ConfigureAwait(false);
            var administrator = snapshot.IsInstanceAdministrator || snapshot.IsLegacyOperator;
            var scoped = !administrator && await access.HasRestrictedGrantsAsync(principal, ct).ConfigureAwait(false);
            var workspace = await WorkspaceReadCapabilityService.ReadAsync(principal, access, ct).ConfigureAwait(false);
            var policy = await http.RequestServices.GetRequiredService<IAuthorizationPolicyProvider>().GetPolicyAsync("Operator").ConfigureAwait(false);
            var settings = policy is not null && (await http.RequestServices.GetRequiredService<IAuthorizationService>()
                .AuthorizeAsync(principal, http, policy).ConfigureAwait(false)).Succeeded;
            return Results.Ok(new EffectiveAccessSummary(
                snapshot.PrincipalId,
                administrator,
                snapshot.Permissions.OrderBy(permission => permission, StringComparer.Ordinal).ToArray(), scoped,
                workspace.SearchSections.Contains("clients", StringComparer.Ordinal), workspace.Sensors)
            { Workspace = workspace with { PlatformSettings = settings } });
        }).RequireAuthorization("InteractiveAccount");

        app.MapGet("/api/v2/access/self/tenants", async (
            ClaimsPrincipal principal, NetRatelIdentityDbContext db, OrchestratorDbContext tenants,
            HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var principalId = principal.FindFirst("netratel_principal_id")?.Value;
            if (string.IsNullOrWhiteSpace(principalId)) return Results.Forbid();

            var membership = await db.TenantMemberships.AsNoTracking()
                .Where(entry => entry.PrincipalId == principalId)
                .Select(entry => entry.TenantId).ToArrayAsync(ct).ConfigureAwait(false);
            return Results.Ok(await tenants.Tenants.AsNoTracking()
                .Where(tenant => membership.Contains(tenant.Id) && tenant.DeletedAtUtc == null)
                .OrderBy(tenant => tenant.Name)
                .Select(tenant => new AccessTenantResponse(tenant.Id, tenant.Name))
                .ToArrayAsync(ct).ConfigureAwait(false));
        }).RequireAuthorization("InteractiveAccount").Produces<AccessTenantResponse[]>();

        var group = app.MapGroup("/api/v2/access")
            .WithTags("Access administration")
            .RequireAuthorization("AccessAdministration");
        group.AddEndpointFilter(LocalCookieMutationFilter.InvokeAsync);
        MapTenantMemberships(group);
        MapMembershipInvitations(app, group);
        MapRoleLifecycle(group);
        MapAccessGroups(group);

        group.MapGet("/tenants", async (
            ClaimsPrincipal actor,
            NetRatelIdentityDbContext identityDb,
            OrchestratorDbContext appDb,
            IEffectiveAccessService access,
            CancellationToken ct) =>
        {
            if (await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false))
            {
                return Results.Ok(await appDb.Tenants.AsNoTracking().Where(tenant => tenant.DeletedAtUtc == null)
                    .OrderBy(tenant => tenant.Name)
                    .Select(tenant => new AccessTenantResponse(tenant.Id, tenant.Name))
                    .ToListAsync(ct)
                    .ConfigureAwait(false));
            }

            var actorId = actor.FindFirst("netratel_principal_id")?.Value;
            if (string.IsNullOrWhiteSpace(actorId))
                return Results.Forbid();

            var managedTenantIds = await access.GetAuthorizedTenantIdsAsync(actor, NetRatelPermissions.UserRoleAdministration, ct)
                .ConfigureAwait(false) ?? await identityDb.TenantMemberships.AsNoTracking()
                .Where(membership => membership.PrincipalId == actorId)
                .Select(membership => membership.TenantId).ToArrayAsync(ct).ConfigureAwait(false);
            return Results.Ok(await appDb.Tenants.AsNoTracking()
                .Where(tenant => tenant.DeletedAtUtc == null && managedTenantIds.Contains(tenant.Id))
                .OrderBy(tenant => tenant.Name)
                .Select(tenant => new AccessTenantResponse(tenant.Id, tenant.Name))
                .ToListAsync(ct)
                .ConfigureAwait(false));
        });

        group.MapGet("/roles", async (int? tenantId, ClaimsPrincipal actor, NetRatelIdentityDbContext db, IEffectiveAccessService access, CancellationToken ct) =>
        {
            if (!await CanManageAssignmentsAsync(actor, role: null, tenantId, db, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            var roles = await db.AccessRoles.AsNoTracking()
                .Where(role => role.TenantId == null || role.TenantId == tenantId)
                .OrderByDescending(role => role.IsBuiltIn)
                .ThenByDescending(role => role.DelegationRank)
                .ThenBy(role => role.Name)
                .Select(role => new AccessRoleResponse(
                    role.Id,
                    role.Name,
                    role.Description,
                    role.IsBuiltIn,
                    role.IsInstanceAdministratorRole,
                    role.DelegationRank,
                    role.Permissions.OrderBy(permission => permission.Permission).Select(permission => permission.Permission).ToArray())
                {
                    Revision = role.Revision, TenantId = role.TenantId, ArchivedAtUtc = role.ArchivedAtUtc,
                    ResourceScope = AccessResourceScopeStorage.Read(role.ResourceScopeJson)
                })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false))
                return Results.Ok(roles);

            var assignable = new List<AccessRoleResponse>();
            foreach (var role in roles)
            {
                var candidate = new AccessRole
                {
                    Id = role.Id,
                    Name = role.Name,
                    DelegationRank = role.DelegationRank,
                    IsInstanceAdministratorRole = role.IsInstanceAdministratorRole,
                    TenantId = role.TenantId,
                    ResourceScopeJson = role.ResourceScope is { } scope
                        ? AccessResourceScopeStorage.Write(scope) : AccessResourceScopeStorage.TenantWide
                };
                foreach (var permission in role.Permissions)
                    candidate.Permissions.Add(new AccessRolePermission { Permission = permission });
                if (await CanManageAssignmentsAsync(actor, candidate, tenantId, db, access, ct).ConfigureAwait(false))
                    assignable.Add(role);
            }

            return Results.Ok(assignable);
        });

        group.MapGet("/permissions", async (int? tenantId, ClaimsPrincipal actor, NetRatelIdentityDbContext db,
            IEffectiveAccessService access, CancellationToken ct) =>
        {
            if (tenantId is <= 0 || !await CanManageAssignmentsAsync(actor, role: null, tenantId, db, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            var snapshot = await access.GetSnapshotAsync(actor, tenantId, ct).ConfigureAwait(false);
            var scope = tenantId.HasValue ? PermissionScope.Tenant : PermissionScope.Instance;
            return Results.Ok(NetRatelPermissionCatalog.Definitions
                .Where(permission => (permission.Scopes & scope) != 0 && snapshot.Permissions.Contains(permission.Id))
                .OrderBy(permission => permission.Category)
                .ThenBy(permission => permission.Label, StringComparer.Ordinal)
                .ToArray());
        }).RequireAuthorization("InteractiveAccount").Produces<NetRatelPermissionDefinition[]>()
          .Produces(StatusCodes.Status403Forbidden);

        group.MapGet("/principals/{principalId}/assignments", async (string principalId, int? tenantId, ClaimsPrincipal actor, NetRatelIdentityDbContext db, IEffectiveAccessService access, CancellationToken ct) =>
        {
            if (!await CanManageAssignmentsAsync(actor, role: null, tenantId, db, access, ct).ConfigureAwait(false))
                return Results.Forbid();
            if (!await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false) &&
                !await db.TenantMemberships.AnyAsync(member => member.PrincipalId == principalId && member.TenantId == tenantId, ct).ConfigureAwait(false))
                return Results.Ok(Array.Empty<RoleAssignmentResponse>());

            var rows = await db.PrincipalRoleAssignments.AsNoTracking().Include(row => row.Role)!.ThenInclude(role => role!.Permissions)
                .Where(row => row.PrincipalId == principalId && (!tenantId.HasValue || row.TenantId == tenantId))
                .OrderBy(row => row.TenantId).ToListAsync(ct).ConfigureAwait(false);
            var assignments = new List<RoleAssignmentResponse>();
            foreach (var row in rows)
            {
                var role = row.Role!;
                var ceiling = AccessResourceScopeStorage.Read(row.ResourceScopeJson);
                if (!await CanManageAssignmentsAsync(actor, role, row.TenantId, db, access, ct).ConfigureAwait(false) ||
                    !await CanDelegateResourcesAsync(actor, access, row.TenantId, ceiling, ct).ConfigureAwait(false)) continue;
                assignments.Add(new(row.Id, row.PrincipalId, role.Id, role.Name, row.TenantId, row.CreatedAtUtc)
                {
                    ResourceScope = AccessResourceScopeStorage.Intersect(AccessResourceScopeStorage.Read(role.ResourceScopeJson), ceiling),
                    Revision = row.Revision, FollowRoleScope = row.FollowRoleApprovedBy != null,
                    AssignmentCeiling = ceiling, RoleRevision = role.Revision
                });
            }
            return Results.Ok(assignments);
        });

        group.MapPut("/principals/{principalId}/assignments", AssignRoleAsync)
            .RequireAuthorization("InteractiveAccount");

        group.MapDelete("/principals/{principalId}/assignments/{assignmentId}", async (
            string principalId,
            string assignmentId,
            ClaimsPrincipal actor,
            NetRatelIdentityDbContext db,
            InstanceAdministratorInvariant administrators,
            IEffectiveAccessService access,
            HttpContext http,
            TimeProvider clock,
            CancellationToken ct) =>
        {
            return await administrators.ExecuteDestructiveMutationAsync(async cancellationToken =>
            {
                var assignment = await db.PrincipalRoleAssignments
                    .Include(candidate => candidate.Role).ThenInclude(role => role!.Permissions)
                    .SingleOrDefaultAsync(candidate => candidate.Id == assignmentId && candidate.PrincipalId == principalId, cancellationToken)
                    .ConfigureAwait(false);
                if (assignment is null)
                    return Results.NotFound();

                if (!await CanManageAssignmentsAsync(actor, assignment.Role, assignment.TenantId, db, access, cancellationToken).ConfigureAwait(false))
                    return Results.NotFound();

                if (assignment.TenantId is null && assignment.Role!.IsInstanceAdministratorRole)
                {
                    if (LocalAuthenticationEndpoints.IsGuardAccount(http, assignment.PrincipalId))
                        return Results.Conflict(new { error = "protected_guard_account" });
                    if (!await administrators.HasAdministratorAfterRemovalAsync(null, assignment.Id, cancellationToken).ConfigureAwait(false))
                        return Results.Conflict(new { error = "last_instance_administrator" });
                }

                db.PrincipalRoleAssignments.Remove(assignment);
                IdentityAccessAudit.Record(db, http, clock, assignment.PrincipalId, assignment.TenantId, "assignment.removed",
                    new { assignment.Id, assignment.RoleId }, null, assignment.Role!.Revision);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return Results.NoContent();
            }, ct).ConfigureAwait(false);
        }).RequireAuthorization("InteractiveAccount");

        group.MapGet("/users", async (int? tenantId, ClaimsPrincipal actor, UserManager<LocalUser> users, NetRatelIdentityDbContext db,
            IEffectiveAccessService access, IConfiguration configuration, CancellationToken ct) =>
        {
            if (!await CanManageAssignmentsAsync(actor, role: null, tenantId, db, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            var instanceAdministrator = await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false);
            var response = users.Users.AsNoTracking();
            if (tenantId is not null && !instanceAdministrator)
            {
                var memberPrincipalIds = db.TenantMemberships.AsNoTracking()
                    .Where(membership => membership.TenantId == tenantId)
                    .Select(membership => membership.PrincipalId);
                response = response.Where(user => memberPrincipalIds.Contains(user.PrincipalId));
            }

            var guardPrincipalId = configuration["Authorization:LocalGuardPrincipalId"];
            var result = await response
                .OrderBy(user => user.Email)
                .Select(user => new LocalUserAccessResponse(user.Id, user.PrincipalId, user.Email!, user.DisplayName, user.IsEnabled, user.IsInstanceAdministrator)
                {
                    ActivationPending = user.ActivationPending || user.PasswordHash == null && !user.EmailConfirmed,
                    ArchivedAtUtc = user.ArchivedAtUtc,
                    LastSignInAtUtc = user.LastSignInAtUtc,
                    Revision = user.AuthorizationRevision,
                    IsGuardAccount = instanceAdministrator && user.PrincipalId == guardPrincipalId,
                    TenantMemberships = db.TenantMemberships.Where(member => member.PrincipalId == user.PrincipalId &&
                            (instanceAdministrator || member.TenantId == tenantId))
                        .OrderBy(member => member.TenantId).Select(member => member.TenantId).ToArray()
                })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            return Results.Ok(result);
        });

        group.MapGet("/external-principals", async (int? tenantId, ClaimsPrincipal actor, NetRatelIdentityDbContext db,
            IEffectiveAccessService access, IConfiguration configuration, HttpContext http, CancellationToken ct) =>
        {
            if (!await CanManageAssignmentsAsync(actor, role: null, tenantId, db, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            var principals = db.ApplicationPrincipals.AsNoTracking().Where(principal =>
                principal.ExternalIssuer != null && principal.ExternalSubject != null);
            var instanceAdministrator = await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false);
            if (tenantId is not null && !instanceAdministrator)
                principals = principals.Where(principal => db.TenantMemberships.Any(membership =>
                    membership.PrincipalId == principal.Id && membership.TenantId == tenantId));

            var displayName = configuration["Authentication:Oidc:DisplayName"];
            var oidc = OidcApiConfiguration.Resolve(configuration);
            var authority = oidc.Authority?.TrimEnd('/');
            var knownIssuers = oidc.ValidIssuers.Select(issuer => issuer.TrimEnd('/')).ToArray();
            http.Response.Headers.CacheControl = "no-store";
            var items = await principals.OrderBy(principal => principal.ExternalDisplayName ?? principal.ExternalPreferredUsername ?? principal.ExternalEmail)
                .ThenBy(principal => principal.ExternalIssuer).ThenBy(principal => principal.ExternalSubject)
                .Select(principal => new ExternalPrincipalAccessResponse(principal.Id, principal.ExternalIssuer!, principal.ExternalSubject!,
                    principal.ExternalDisplayName, principal.ExternalEmail)
                {
                    PreferredUsername = principal.ExternalPreferredUsername,
                    LastSignInAtUtc = principal.ExternalLastSignInAtUtc,
                    TenantMemberships = db.TenantMemberships.Where(member => member.PrincipalId == principal.Id &&
                            (instanceAdministrator || member.TenantId == tenantId)).OrderBy(member => member.TenantId)
                        .Select(member => member.TenantId).ToArray()
                })
                .ToListAsync(ct).ConfigureAwait(false);
            return Results.Ok(items.Select(item =>
            {
                var issuer = item.Issuer.TrimEnd('/');
                return (!string.IsNullOrWhiteSpace(displayName) && (issuer == authority || knownIssuers.Contains(issuer, StringComparer.Ordinal)))
                    ? item with { ProviderName = displayName } : item;
            }));
        });

        group.MapGet("/audit", ReadIdentityAuditAsync).RequireAuthorization("InteractiveAccount").Produces<IdentityAccessAuditEvent[]>();

        return app;
    }

    private static async Task<IResult> ReadIdentityAuditAsync(int? tenantId, int? offset, int? limit,
        ClaimsPrincipal actor, NetRatelIdentityDbContext db, IEffectiveAccessService access, HttpContext http, CancellationToken ct)
    {
        if (!await CanManageAssignmentsAsync(actor, null, tenantId, db, access, ct).ConfigureAwait(false) ||
            !await access.AuthorizeAsync(actor, NetRatelPermissions.AuditRead, tenantId, ct).ConfigureAwait(false))
            return Results.Forbid();
        http.Response.Headers.CacheControl = "no-store";
        var entries = await db.IdentityAccessAuditEvents.AsNoTracking()
            .Where(item => tenantId == null || item.TenantId == tenantId)
            .OrderByDescending(item => item.OccurredAtUtc).ThenByDescending(item => item.Id)
            .Skip(Math.Clamp(offset ?? 0, 0, 10_000)).Take(Math.Clamp(limit ?? 50, 1, 100)).ToArrayAsync(ct).ConfigureAwait(false);
        return Results.Ok(entries);
    }

    private static AccessRoleResponse ToResponse(AccessRole role) => new(
        role.Id, role.Name, role.Description, role.IsBuiltIn, role.IsInstanceAdministratorRole,
        role.DelegationRank, role.Permissions.Select(permission => permission.Permission).OrderBy(permission => permission).ToArray())
        { Revision = role.Revision, TenantId = role.TenantId, ArchivedAtUtc = role.ArchivedAtUtc,
            ResourceScope = AccessResourceScopeStorage.Read(role.ResourceScopeJson) };

    private static async Task<bool> IsInstanceAdministratorAsync(
        ClaimsPrincipal actor,
        IEffectiveAccessService access,
        CancellationToken ct)
    {
        var snapshot = await access.GetSnapshotAsync(actor, tenantId: null, ct).ConfigureAwait(false);
        return snapshot.IsLegacyOperator || snapshot.IsInstanceAdministrator;
    }

    private static async Task<bool> CanManageAssignmentsAsync(
        ClaimsPrincipal actor,
        AccessRole? role,
        int? tenantId,
        NetRatelIdentityDbContext db,
        IEffectiveAccessService access,
        CancellationToken ct)
    {
        if (role is not null && role.TenantId is int ownerTenant && ownerTenant != tenantId)
            return false;
        if (await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false))
            return true;

        if (tenantId is not int scopedTenantId)
            return false;

        var actorId = actor.FindFirst("netratel_principal_id")?.Value;
        if (string.IsNullOrWhiteSpace(actorId))
            return false;

        var snapshot = await access.GetSnapshotAsync(actor, scopedTenantId, ct).ConfigureAwait(false);
        if (!snapshot.Permissions.Contains(NetRatelPermissions.UserRoleAdministration))
            return false;

        if (role is null)
            return true;

        if (role.IsInstanceAdministratorRole || !role.Permissions.Select(permission => permission.Permission).ToHashSet(StringComparer.Ordinal).IsSubsetOf(snapshot.Permissions))
            return false;

        var directRoles = db.PrincipalRoleAssignments.AsNoTracking()
            .Where(assignment => assignment.PrincipalId == actorId && assignment.TenantId == scopedTenantId &&
                assignment.ResourceScopeJson == AccessResourceScopeStorage.TenantWide)
            .Select(assignment => assignment.Role!);
        var inheritedRoles = db.AccessGroupRoleAssignments.AsNoTracking()
            .Where(assignment => assignment.ResourceScopeJson == AccessResourceScopeStorage.TenantWide &&
                assignment.Group!.TenantId == scopedTenantId && db.AccessGroupMemberships.Any(member =>
                member.GroupId == assignment.GroupId && member.PrincipalId == actorId) && db.TenantMemberships.Any(membership =>
                membership.PrincipalId == actorId && membership.TenantId == scopedTenantId))
            .Select(assignment => assignment.Role!);
        var ceiling = await directRoles.Concat(inheritedRoles)
            .Where(candidate => candidate.ResourceScopeJson == AccessResourceScopeStorage.TenantWide &&
                candidate.ArchivedAtUtc == null && (candidate.TenantId == null || candidate.TenantId == scopedTenantId) &&
                candidate.Permissions.Any(permission => permission.Permission == NetRatelPermissions.UserRoleAdministration))
            .Select(candidate => (int?)candidate.DelegationRank).MaxAsync(ct).ConfigureAwait(false);
        return ceiling is not null && role.DelegationRank < ceiling.Value &&
            await CanDelegateResourcesAsync(actor, access, scopedTenantId, AccessResourceScopeStorage.Read(role.ResourceScopeJson), ct)
                .ConfigureAwait(false);
    }

    public sealed record CreateAccessRoleRequest(string? Name, string? Description, int DelegationRank, int? TenantId, IReadOnlyList<string>? Permissions)
    {
        public AccessResourceScope? ResourceScope { get; init; }
    }
    public sealed record EffectiveAccessSummary(string? PrincipalId, bool IsInstanceAdministrator, IReadOnlyList<string> Permissions,
        bool IsResourceScoped, bool CanReadFleet, bool CanReadSensors)
    {
        public WorkspaceReadCapabilities? Workspace { get; init; }
    }
    public sealed record AssignRoleRequest(string RoleId, int? TenantId)
    {
        public string? AssignmentId { get; init; }
        public long? ExpectedAssignmentRevision { get; init; }
        public bool FollowRoleScope { get; init; }
        public long? ExpectedRoleRevision { get; init; }
        public AccessResourceScope? ResourceScope { get; init; }
    }
    public sealed record AccessTenantResponse(int TenantId, string Name);
    public sealed record AccessRoleResponse(string Id, string Name, string? Description, bool IsBuiltIn, bool IsInstanceAdministratorRole, int DelegationRank, IReadOnlyList<string> Permissions)
    {
        public long Revision { get; init; }
        public int? TenantId { get; init; }
        public DateTimeOffset? ArchivedAtUtc { get; init; }
        public AccessResourceScope? ResourceScope { get; init; }
    }
    public sealed record RoleAssignmentResponse(string Id, string PrincipalId, string RoleId, string RoleName, int? TenantId, DateTimeOffset CreatedAtUtc)
    {
        public AccessResourceScope? ResourceScope { get; init; }
        public long Revision { get; init; }
        public bool FollowRoleScope { get; init; }
        public AccessResourceScope? AssignmentCeiling { get; init; }
        public long RoleRevision { get; init; }
    }
    public sealed record LocalUserAccessResponse(string UserId, string PrincipalId, string Email, string DisplayName, bool IsEnabled, bool IsInstanceAdministrator)
    {
        public bool ActivationPending { get; init; }
        public DateTimeOffset? ArchivedAtUtc { get; init; }
        public DateTimeOffset? LastSignInAtUtc { get; init; }
        public long Revision { get; init; }
        public bool IsGuardAccount { get; init; }
        public IReadOnlyList<int> TenantMemberships { get; init; } = [];
    }
    public sealed record ExternalPrincipalAccessResponse(string PrincipalId, string Issuer, string Subject,
        string? DisplayName = null, string? Email = null)
    {
        public string? PreferredUsername { get; init; }
        public string? ProviderName { get; init; }
        public DateTimeOffset? LastSignInAtUtc { get; init; }
        public IReadOnlyList<int> TenantMemberships { get; init; } = [];
    }
}
