using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Endpoints.Auth;

public static partial class AccessAdministrationEndpoints
{
    private static void MapTenantMemberships(RouteGroupBuilder group)
    {
        group.MapPut("/tenants/{tenantId:int}/members/{principalId}", AddMembershipAsync)
            .RequireAuthorization("InstanceAdministrator", "InteractiveAccount");
        group.MapDelete("/tenants/{tenantId:int}/members/{principalId}", RemoveMembershipAsync)
            .RequireAuthorization("InteractiveAccount");
    }

    private static async Task<IResult> AddMembershipAsync(int tenantId, string principalId, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, OrchestratorDbContext app, InstanceAdministratorInvariant invariant,
        IEffectiveAccessService access, HttpContext http, TimeProvider clock, CancellationToken ct)
    {
        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            if (!await IsInstanceAdministratorAsync(actor, access, token).ConfigureAwait(false)) return Results.Forbid();
            if (!await app.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId && tenant.DeletedAtUtc == null, token).ConfigureAwait(false) ||
                !await db.ApplicationPrincipals.AsNoTracking().AnyAsync(principal => principal.Id == principalId, token).ConfigureAwait(false))
                return Results.NotFound();
            if (await db.Users.AnyAsync(user => user.PrincipalId == principalId && user.ArchivedAtUtc != null, token).ConfigureAwait(false))
                return Results.Conflict(new { error = "account_archived" });
            if (await db.TenantMemberships.AnyAsync(member => member.TenantId == tenantId && member.PrincipalId == principalId, token).ConfigureAwait(false))
                return Results.NoContent();

            var membership = new TenantMembership { TenantId = tenantId, PrincipalId = principalId, CreatedAtUtc = clock.GetUtcNow(),
                CreatedByPrincipalId = actor.FindFirst("netratel_principal_id")?.Value };
            db.TenantMemberships.Add(membership);
            IdentityAccessAudit.Record(db, http, clock, principalId, tenantId, "membership.added", null, new { tenantId }, 1);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return Results.NoContent();
        }, ct).ConfigureAwait(false);
    }

    private static async Task<IResult> RemoveMembershipAsync(int tenantId, string principalId, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, InstanceAdministratorInvariant invariant, IEffectiveAccessService access,
        HttpContext http, TimeProvider clock, CancellationToken ct)
    {
        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            if (!await CanManageAssignmentsAsync(actor, null, tenantId, db, access, token).ConfigureAwait(false)) return Results.Forbid();
            var member = await db.TenantMemberships.SingleOrDefaultAsync(candidate =>
                candidate.PrincipalId == principalId && candidate.TenantId == tenantId, token).ConfigureAwait(false);
            if (member is null) return Results.NoContent();
            var assignments = await db.PrincipalRoleAssignments.Include(assignment => assignment.Role)!.ThenInclude(role => role!.Permissions)
                .Where(assignment => assignment.PrincipalId == principalId && assignment.TenantId == tenantId).ToListAsync(token).ConfigureAwait(false);
            foreach (var assignment in assignments)
            {
                if (!await CanManageAssignmentsAsync(actor, assignment.Role, tenantId, db, access, token).ConfigureAwait(false))
                    return Results.Forbid();
            }

            var groups = await db.AccessGroupMemberships.Include(membership => membership.Group).Where(membership =>
                membership.PrincipalId == principalId && membership.Group!.TenantId == tenantId).ToListAsync(token).ConfigureAwait(false);
            var groupIds = groups.Select(group => group.GroupId).ToArray();
            var groupRoles = await db.AccessRoles.Include(role => role.Permissions).Where(role => db.AccessGroupRoleAssignments.Any(assignment =>
                groupIds.Contains(assignment.GroupId) && assignment.RoleId == role.Id)).ToListAsync(token).ConfigureAwait(false);
            foreach (var role in groupRoles)
            {
                if (!await CanManageAssignmentsAsync(actor, role, tenantId, db, access, token).ConfigureAwait(false))
                    return Results.Forbid();
            }
            foreach (var group in groups) group.Group!.Revision++;
            db.AccessGroupMemberships.RemoveRange(groups);
            db.PrincipalRoleAssignments.RemoveRange(assignments);
            db.TenantMemberships.Remove(member);
            IdentityAccessAudit.Record(db, http, clock, principalId, tenantId, "membership.removed",
                new { tenantId, RoleIds = assignments.Select(assignment => assignment.RoleId).ToArray(),
                    GroupIds = groupIds }, null, 1);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return Results.NoContent();
        }, ct).ConfigureAwait(false);
    }

    private static async Task<IResult> AssignRoleAsync(string principalId, AssignRoleRequest request, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, OrchestratorDbContext app, InstanceAdministratorInvariant invariant,
        IEffectiveAccessService access, HttpContext http, TimeProvider clock, CancellationToken ct)
    {
        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            var tenantId = request.TenantId;
            if (!await CanManageAssignmentsAsync(actor, null, tenantId, db, access, token).ConfigureAwait(false)) return Results.Forbid();
            var instanceAdmin = await IsInstanceAdministratorAsync(actor, access, token).ConfigureAwait(false);
            if (!instanceAdmin && (principalId == actor.FindFirst("netratel_principal_id")?.Value ||
                !await db.TenantMemberships.AnyAsync(member => member.PrincipalId == principalId && member.TenantId == tenantId, token).ConfigureAwait(false)))
                return Results.Forbid();
            if (!await db.ApplicationPrincipals.AnyAsync(principal => principal.Id == principalId, token).ConfigureAwait(false)) return Results.NotFound();
            if (await db.Users.AnyAsync(user => user.PrincipalId == principalId && user.ArchivedAtUtc != null, token).ConfigureAwait(false))
                return Results.Conflict(new { error = "account_archived" });
            if (tenantId is int tenant && !await app.Tenants.AnyAsync(candidate => candidate.Id == tenant && candidate.DeletedAtUtc == null, token).ConfigureAwait(false))
                return Results.NotFound();

            var role = await db.AccessRoles.Include(candidate => candidate.Permissions)
                .SingleOrDefaultAsync(candidate => candidate.Id == request.RoleId, token).ConfigureAwait(false);
            if (role is null) return Results.NotFound();
            if (!await CanManageAssignmentsAsync(actor, role, tenantId, db, access, token).ConfigureAwait(false)) return Results.Forbid();
            var roleScope = AccessResourceScopeStorage.Read(role.ResourceScopeJson);
            var grantScope = AccessResourceScopeStorage.Intersect(roleScope, request.ResourceScope);
            var actorId = actor.FindFirst("netratel_principal_id")?.Value;
            if (request.FollowRoleScope && (role.TenantId is null || roleScope is null || request.ResourceScope is not null ||
                string.IsNullOrEmpty(actorId))) return InvalidResourceScope();
            if (role.ArchivedAtUtc.HasValue ||
                (grantScope is not null || request.ExpectedRoleRevision.HasValue || request.AssignmentId is not null) && request.ExpectedRoleRevision != role.Revision)
                return Results.Conflict(new { error = "role_changed" });
            if (tenantId.HasValue && !SupportsTenant(role))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["roleId"] = ["This role contains authority unavailable at tenant scope."] });
            if (request.ResourceScope is { } requested && (tenantId is not > 0 || !AccessResourceScopeStorage.IsValid(requested)))
                return InvalidResourceScope();
            if (!await CanDelegateResourcesAsync(actor, access, tenantId, request.ResourceScope, token).ConfigureAwait(false))
                return Results.Forbid();
            if (!await ValidResourceScopeAsync(request.ResourceScope, tenantId, app, token).ConfigureAwait(false)) return InvalidResourceScope();

            var assignment = await db.PrincipalRoleAssignments.SingleOrDefaultAsync(row => row.PrincipalId == principalId &&
                row.RoleId == role.Id && row.TenantId == tenantId, token).ConfigureAwait(false);
            var editing = request.AssignmentId is not null || request.ExpectedAssignmentRevision.HasValue;
            if (editing && (tenantId is null || assignment is null || assignment.Id != request.AssignmentId ||
                assignment.Revision != request.ExpectedAssignmentRevision))
                return Results.Conflict(new { error = "assignment_changed" });
            if (!editing && assignment is not null) return Results.NoContent();

            var before = assignment is null ? null : new RoleAssignmentResponse(assignment.Id, principalId, role.Id, role.Name, tenantId, assignment.CreatedAtUtc)
            {
                FollowRoleScope = assignment.FollowRoleApprovedBy is not null, Revision = assignment.Revision, RoleRevision = role.Revision,
                AssignmentCeiling = AccessResourceScopeStorage.Read(assignment.ResourceScopeJson),
                ResourceScope = AccessResourceScopeStorage.Intersect(roleScope, AccessResourceScopeStorage.Read(assignment.ResourceScopeJson))
            };
            if (assignment is null)
            {
                assignment = new() { PrincipalId = principalId, RoleId = role.Id, TenantId = tenantId, CreatedAtUtc = clock.GetUtcNow(),
                    CreatedByPrincipalId = actorId };
                db.PrincipalRoleAssignments.Add(assignment);
            }
            else assignment.Revision++;
            assignment.FollowRoleApprovedBy = request.FollowRoleScope ? actorId : null;
            assignment.ResourceScopeJson = request.FollowRoleScope || grantScope is null
                ? AccessResourceScopeStorage.TenantWide : AccessResourceScopeStorage.Write(grantScope);
            if (grantScope is not null) await MarkResourceRestrictedAsync(db, principalId, token).ConfigureAwait(false);
            var response = new RoleAssignmentResponse(assignment.Id, principalId, role.Id, role.Name, tenantId, assignment.CreatedAtUtc)
            {
                Revision = assignment.Revision, RoleRevision = role.Revision, FollowRoleScope = request.FollowRoleScope,
                AssignmentCeiling = request.FollowRoleScope ? null : grantScope, ResourceScope = grantScope
            };
            IdentityAccessAudit.Record(db, http, clock, principalId, tenantId, editing ? "assignment.updated" : "assignment.created",
                before, response, assignment.Revision);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            if (editing) return Results.Ok(response);
            return Results.Created($"/api/v2/access/principals/{principalId}/assignments/{assignment.Id}", response);
        }, ct).ConfigureAwait(false);
    }
}
