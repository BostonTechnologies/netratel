using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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
public static class AccessAdministrationEndpoints
{
    public static IEndpointRouteBuilder MapAccessAdministrationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/access/self", async (
            ClaimsPrincipal principal,
            IEffectiveAccessService access,
            CancellationToken ct) =>
        {
            var snapshot = await access.GetSnapshotAsync(principal, tenantId: null, ct).ConfigureAwait(false);
            return Results.Ok(new EffectiveAccessSummary(
                snapshot.PrincipalId,
                snapshot.IsInstanceAdministrator || snapshot.IsLegacyOperator,
                snapshot.Permissions.OrderBy(permission => permission, StringComparer.Ordinal).ToArray()));
        }).RequireAuthorization();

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

        group.MapGet("/tenants", async (
            ClaimsPrincipal actor,
            NetRatelIdentityDbContext identityDb,
            OrchestratorDbContext appDb,
            IEffectiveAccessService access,
            CancellationToken ct) =>
        {
            if (await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false))
            {
                return Results.Ok(await appDb.Tenants.AsNoTracking()
                    .OrderBy(tenant => tenant.Name)
                    .Select(tenant => new AccessTenantResponse(tenant.Id, tenant.Name))
                    .ToListAsync(ct)
                    .ConfigureAwait(false));
            }

            var actorId = actor.FindFirst("netratel_principal_id")?.Value;
            if (string.IsNullOrWhiteSpace(actorId))
                return Results.Forbid();

            var managedTenantIds = await identityDb.PrincipalRoleAssignments.AsNoTracking()
                .Where(assignment => assignment.PrincipalId == actorId && assignment.TenantId != null)
                .Where(assignment => assignment.Role!.Permissions.Any(permission => permission.Permission == NetRatelPermissions.UserRoleAdministration))
                .Select(assignment => assignment.TenantId!.Value)
                .Distinct()
                .ToArrayAsync(ct)
                .ConfigureAwait(false);
            return Results.Ok(await appDb.Tenants.AsNoTracking()
                .Where(tenant => managedTenantIds.Contains(tenant.Id))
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
                { Revision = role.Revision })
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
                    IsInstanceAdministratorRole = role.IsInstanceAdministratorRole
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

        group.MapPost("/roles", async (
            [FromBody] CreateAccessRoleRequest request,
            ClaimsPrincipal actor,
            NetRatelIdentityDbContext db,
            IEffectiveAccessService access,
            CancellationToken ct) =>
        {
            if (!await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            var name = request.Name?.Trim();
            var permissions = (request.Permissions ?? [])
                .Where(permission => !string.IsNullOrWhiteSpace(permission))
                .Select(permission => permission.Trim())
                .ToHashSet(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || permissions.Count == 0 || !permissions.IsSubsetOf(NetRatelPermissions.All))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["A unique name and known permission set are required."] });
            }

            if (await db.AccessRoles.AnyAsync(role => role.Name == name, ct).ConfigureAwait(false))
            {
                return Results.Conflict(new { error = "role_name_exists" });
            }

            var actorAccess = await access.GetSnapshotAsync(actor, tenantId: request.TenantId, ct).ConfigureAwait(false);
            if (!actorAccess.IsLegacyOperator && !actorAccess.IsInstanceAdministrator && !permissions.IsSubsetOf(actorAccess.Permissions))
            {
                return Results.Forbid();
            }

            var role = new AccessRole
            {
                Name = name,
                Description = request.Description?.Trim(),
                DelegationRank = Math.Clamp(request.DelegationRank, 0, 999),
                IsBuiltIn = false,
                IsInstanceAdministratorRole = false
            };
            foreach (var permission in permissions)
            {
                role.Permissions.Add(new AccessRolePermission { Permission = permission });
            }

            db.AccessRoles.Add(role);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Results.Created($"/api/v2/access/roles/{role.Id}", ToResponse(role));
        });

        group.MapGet("/principals/{principalId}/assignments", async (string principalId, int? tenantId, ClaimsPrincipal actor, NetRatelIdentityDbContext db, IEffectiveAccessService access, CancellationToken ct) =>
        {
            if (!await CanManageAssignmentsAsync(actor, role: null, tenantId, db, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            var assignments = await db.PrincipalRoleAssignments.AsNoTracking()
                .Where(assignment => assignment.PrincipalId == principalId &&
                    (!tenantId.HasValue || assignment.TenantId == tenantId))
                .OrderBy(assignment => assignment.TenantId)
                .Select(assignment => new RoleAssignmentResponse(
                    assignment.Id,
                    assignment.PrincipalId,
                    assignment.RoleId,
                    assignment.Role!.Name,
                    assignment.TenantId,
                    assignment.CreatedAtUtc))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            return Results.Ok(assignments);
        });

        group.MapPut("/principals/{principalId}/assignments", async (
            string principalId,
            [FromBody] AssignRoleRequest request,
            ClaimsPrincipal actor,
            NetRatelIdentityDbContext identityDb,
            OrchestratorDbContext appDb,
            IEffectiveAccessService access,
            CancellationToken ct) =>
        {
            if (!await CanManageAssignmentsAsync(actor, role: null, request.TenantId, identityDb, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            if (!await identityDb.ApplicationPrincipals.AnyAsync(principal => principal.Id == principalId, ct).ConfigureAwait(false))
            {
                return Results.NotFound();
            }

            var role = await identityDb.AccessRoles.Include(candidate => candidate.Permissions)
                .SingleOrDefaultAsync(candidate => candidate.Id == request.RoleId, ct).ConfigureAwait(false);
            if (role is null)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["roleId"] = ["The role does not exist."] });
            }

            if (request.TenantId is int tenantId && !await appDb.Tenants.AnyAsync(tenant => tenant.Id == tenantId, ct).ConfigureAwait(false))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["tenantId"] = ["The tenant does not exist."] });
            }

            if (!await CanManageAssignmentsAsync(actor, role, request.TenantId, identityDb, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            if (request.TenantId.HasValue && (role.IsInstanceAdministratorRole || role.Permissions.Any(permission =>
                    !NetRatelPermissionCatalog.ById.TryGetValue(permission.Permission, out var definition) ||
                    (definition.Scopes & PermissionScope.Tenant) == 0)))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["roleId"] = ["This role contains authority unavailable at tenant scope."] });

            if (await identityDb.PrincipalRoleAssignments.AnyAsync(assignment => assignment.PrincipalId == principalId && assignment.RoleId == role.Id && assignment.TenantId == request.TenantId, ct).ConfigureAwait(false))
            {
                return Results.NoContent();
            }

            var assignment = new PrincipalRoleAssignment
            {
                PrincipalId = principalId,
                RoleId = role.Id,
                TenantId = request.TenantId,
                CreatedByPrincipalId = actor.FindFirst("netratel_principal_id")?.Value
            };
            identityDb.PrincipalRoleAssignments.Add(assignment);
            await identityDb.SaveChangesAsync(ct).ConfigureAwait(false);
            return Results.Created($"/api/v2/access/principals/{principalId}/assignments/{assignment.Id}",
                new RoleAssignmentResponse(assignment.Id, assignment.PrincipalId, role.Id, role.Name, assignment.TenantId, assignment.CreatedAtUtc));
        });

        group.MapDelete("/principals/{principalId}/assignments/{assignmentId}", async (
            string principalId,
            string assignmentId,
            ClaimsPrincipal actor,
            NetRatelIdentityDbContext db,
            InstanceAdministratorInvariant administrators,
            IEffectiveAccessService access,
            CancellationToken ct) =>
        {
            return await administrators.ExecuteDestructiveMutationAsync(async cancellationToken =>
            {
                var assignment = await db.PrincipalRoleAssignments
                    .Include(candidate => candidate.Role)
                    .SingleOrDefaultAsync(candidate => candidate.Id == assignmentId && candidate.PrincipalId == principalId, cancellationToken)
                    .ConfigureAwait(false);
                if (assignment is null)
                    return Results.NotFound();

                if (!await CanManageAssignmentsAsync(actor, assignment.Role, assignment.TenantId, db, access, cancellationToken).ConfigureAwait(false))
                    return Results.Forbid();

                if (assignment.TenantId is null && assignment.Role!.IsInstanceAdministratorRole &&
                    !await administrators.HasAdministratorAfterRemovalAsync(null, assignment.Id, cancellationToken).ConfigureAwait(false))
                    return Results.Conflict(new { error = "last_instance_administrator" });

                db.PrincipalRoleAssignments.Remove(assignment);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return Results.NoContent();
            }, ct).ConfigureAwait(false);
        });

        group.MapGet("/users", async (int? tenantId, ClaimsPrincipal actor, UserManager<LocalUser> users, NetRatelIdentityDbContext db, IEffectiveAccessService access, CancellationToken ct) =>
        {
            if (!await CanManageAssignmentsAsync(actor, role: null, tenantId, db, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            var response = users.Users.AsNoTracking();
            if (tenantId is not null && !await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false))
            {
                var memberPrincipalIds = db.PrincipalRoleAssignments.AsNoTracking()
                    .Where(assignment => assignment.TenantId == tenantId)
                    .Select(assignment => assignment.PrincipalId);
                response = response.Where(user => memberPrincipalIds.Contains(user.PrincipalId));
            }

            var result = await response
                .OrderBy(user => user.Email)
                .Select(user => new LocalUserAccessResponse(user.Id, user.PrincipalId, user.Email!, user.DisplayName, user.IsEnabled, user.IsInstanceAdministrator))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            return Results.Ok(result);
        });

        group.MapGet("/external-principals", async (int? tenantId, ClaimsPrincipal actor, NetRatelIdentityDbContext db, IEffectiveAccessService access, CancellationToken ct) =>
        {
            if (!await CanManageAssignmentsAsync(actor, role: null, tenantId, db, access, ct).ConfigureAwait(false))
                return Results.Forbid();

            var principals = db.ApplicationPrincipals.AsNoTracking().Where(principal =>
                principal.ExternalIssuer != null && principal.ExternalSubject != null);
            if (tenantId is not null && !await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false))
                principals = principals.Where(principal => db.PrincipalRoleAssignments.Any(assignment =>
                    assignment.PrincipalId == principal.Id && assignment.TenantId == tenantId));

            return Results.Ok(await principals.OrderBy(principal => principal.ExternalIssuer).ThenBy(principal => principal.ExternalSubject)
                .Select(principal => new ExternalPrincipalAccessResponse(principal.Id, principal.ExternalIssuer!, principal.ExternalSubject!,
                    principal.ExternalDisplayName, principal.ExternalEmail))
                .ToListAsync(ct).ConfigureAwait(false));
        });

        return app;
    }

    private static AccessRoleResponse ToResponse(AccessRole role) => new(
        role.Id, role.Name, role.Description, role.IsBuiltIn, role.IsInstanceAdministratorRole,
        role.DelegationRank, role.Permissions.Select(permission => permission.Permission).OrderBy(permission => permission).ToArray())
        { Revision = role.Revision };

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

        var ceiling = await db.PrincipalRoleAssignments.AsNoTracking()
            .Where(assignment => assignment.PrincipalId == actorId && assignment.TenantId == scopedTenantId)
            .Select(assignment => (int?)assignment.Role!.DelegationRank)
            .MaxAsync(ct)
            .ConfigureAwait(false);
        return ceiling is not null && role.DelegationRank < ceiling.Value;
    }

    public sealed record CreateAccessRoleRequest(string? Name, string? Description, int DelegationRank, int? TenantId, IReadOnlyList<string>? Permissions);
    public sealed record EffectiveAccessSummary(string? PrincipalId, bool IsInstanceAdministrator, IReadOnlyList<string> Permissions);
    public sealed record AssignRoleRequest(string RoleId, int? TenantId);
    public sealed record AccessTenantResponse(int TenantId, string Name);
    public sealed record AccessRoleResponse(string Id, string Name, string? Description, bool IsBuiltIn, bool IsInstanceAdministratorRole, int DelegationRank, IReadOnlyList<string> Permissions)
    {
        public long Revision { get; init; }
    }
    public sealed record RoleAssignmentResponse(string Id, string PrincipalId, string RoleId, string RoleName, int? TenantId, DateTimeOffset CreatedAtUtc);
    public sealed record LocalUserAccessResponse(string UserId, string PrincipalId, string Email, string DisplayName, bool IsEnabled, bool IsInstanceAdministrator);
    public sealed record ExternalPrincipalAccessResponse(string PrincipalId, string Issuer, string Subject,
        string? DisplayName = null, string? Email = null);
}
