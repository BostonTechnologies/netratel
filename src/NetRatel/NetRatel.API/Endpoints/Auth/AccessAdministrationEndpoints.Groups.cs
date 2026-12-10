using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Endpoints.Auth;

public static partial class AccessAdministrationEndpoints
{
    private static void MapAccessGroups(RouteGroupBuilder group)
    {
        var groups = group.MapGroup("/groups").RequireAuthorization("InteractiveAccount");
        group.MapGet("/groups", ListGroupsAsync).RequireAuthorization("InteractiveAccount").Produces<AccessGroupResponse[]>();
        group.MapPost("/groups", CreateGroupAsync).RequireAuthorization("InteractiveAccount").Produces<AccessGroupResponse>(StatusCodes.Status201Created);
        groups.MapPut("/{groupId}", RenameGroupAsync).Produces<AccessGroupResponse>();
        groups.MapDelete("/{groupId}", DeleteGroupAsync);
        groups.MapPut("/{groupId}/members/{principalId}", AddGroupMemberAsync).Produces<AccessGroupResponse>();
        groups.MapDelete("/{groupId}/members/{principalId}", RemoveGroupMemberAsync).Produces<AccessGroupResponse>();
        groups.MapPut("/{groupId}/roles/{roleId}", AssignGroupRoleAsync).Produces<AccessGroupResponse>();
        groups.MapDelete("/{groupId}/roles/{roleId}", RemoveGroupRoleAsync).Produces<AccessGroupResponse>();
    }

    private static async Task<IResult> ListGroupsAsync(int tenantId, ClaimsPrincipal actor, NetRatelIdentityDbContext db,
        IEffectiveAccessService access, CancellationToken ct)
    {
        if (!await CanManageAssignmentsAsync(actor, null, tenantId, db, access, ct).ConfigureAwait(false)) return Results.Forbid();
        var groups = await db.AccessGroups.AsNoTracking().Where(group => group.TenantId == tenantId).OrderBy(group => group.Name)
            .Select(group => new
            {
                group.Id, group.TenantId, group.Name, group.Revision,
                Members = db.AccessGroupMemberships.Where(member => member.GroupId == group.Id).Select(member => member.PrincipalId).ToArray()
            }).ToArrayAsync(ct).ConfigureAwait(false);
        var grants = await db.AccessGroupRoleAssignments.AsNoTracking().Include(grant => grant.Role)!.ThenInclude(role => role!.Permissions)
            .Where(grant => grant.Group!.TenantId == tenantId).OrderBy(grant => grant.RoleId).ToArrayAsync(ct).ConfigureAwait(false);
        var visible = new List<(string GroupId, AccessGroupRoleScope Scope)>();
        foreach (var grant in grants)
        {
            var role = grant.Role!;
            var ceiling = AccessResourceScopeStorage.Read(grant.ResourceScopeJson);
            if (!await CanManageAssignmentsAsync(actor, role, tenantId, db, access, ct).ConfigureAwait(false) ||
                !await CanDelegateResourcesAsync(actor, access, tenantId, ceiling, ct).ConfigureAwait(false)) continue;
            visible.Add((grant.GroupId, new(role.Id, role.Revision, ScopeSummary(role.ResourceScopeJson, grant.ResourceScopeJson))
                { AssignmentCeiling = ceiling, FollowRoleScope = grant.FollowRoleApprovedBy != null }));
        }
        var byGroup = visible.ToLookup(item => item.GroupId, item => item.Scope);
        return Results.Ok(groups.Select(group => new AccessGroupResponse(group.Id, tenantId, group.Name, group.Revision, group.Members,
            byGroup[group.Id].Select(item => item.RoleId).ToArray()) { RoleScopes = byGroup[group.Id].ToArray() }).ToArray());
    }

    private static Task<IResult> CreateGroupAsync(CreateGroupRequest request, ClaimsPrincipal actor, NetRatelIdentityDbContext db,
        OrchestratorDbContext app, IEffectiveAccessService access, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, CancellationToken ct) => invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            if (!await CanManageAssignmentsAsync(actor, null, request.TenantId, db, access, token).ConfigureAwait(false)) return Results.Forbid();
            if (!await app.Tenants.AnyAsync(tenant => tenant.Id == request.TenantId && tenant.DeletedAtUtc == null, token).ConfigureAwait(false))
                return Results.NotFound();
            if (request.Name?.Trim() is not { Length: > 0 and <= 128 } name) return InvalidGroupName();
            if (await db.AccessGroups.AnyAsync(group => group.TenantId == request.TenantId && group.Name == name, token).ConfigureAwait(false))
                return Results.Conflict(new { error = "group_name_exists" });
            var group = new AccessGroup { Name = name, TenantId = request.TenantId };
            db.AccessGroups.Add(group);
            var response = new AccessGroupResponse(group.Id, group.TenantId, group.Name, group.Revision, [], []);
            IdentityAccessAudit.Record(db, http, clock, group.Id, group.TenantId, "group.created", null, response, group.Revision);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return Results.Created($"/api/v2/access/groups?tenantId={group.TenantId}", response);
        }, ct);

    private static Task<IResult> RenameGroupAsync(string groupId, UpdateGroupRequest request, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, CancellationToken ct) => ChangeGroupAsync(groupId, request.TenantId, request.ExpectedRevision, "group.updated",
            actor, db, access, invariant, http, clock, async (group, token) =>
            {
                if (request.Name?.Trim() is not { Length: > 0 and <= 128 } name) return InvalidGroupName();
                if (await db.AccessGroups.AnyAsync(candidate => candidate.TenantId == group.TenantId && candidate.Id != group.Id &&
                        candidate.Name == name, token).ConfigureAwait(false)) return Results.Conflict(new { error = "group_name_exists" });
                group.Name = name;
                return null;
            }, ct);

    private static Task<IResult> DeleteGroupAsync(string groupId, int tenantId, long expectedRevision, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, CancellationToken ct) => ChangeGroupAsync(groupId, tenantId, expectedRevision, "group.deleted",
            actor, db, access, invariant, http, clock, (group, _) =>
            {
                db.AccessGroups.Remove(group);
                return Task.FromResult<IResult?>(null);
            }, ct, delete: true);

    private static Task<IResult> AddGroupMemberAsync(string groupId, string principalId, int tenantId, long expectedRevision, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, CancellationToken ct) => ChangeGroupMemberAsync(groupId, principalId, tenantId, expectedRevision, true, actor, db, access, invariant, http, clock, ct);

    private static Task<IResult> RemoveGroupMemberAsync(string groupId, string principalId, int tenantId, long expectedRevision, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, CancellationToken ct) => ChangeGroupMemberAsync(groupId, principalId, tenantId, expectedRevision, false, actor, db, access, invariant, http, clock, ct);

    private static Task<IResult> ChangeGroupMemberAsync(string groupId, string principalId, int tenantId, long expectedRevision, bool add,
        ClaimsPrincipal actor, NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct) => ChangeGroupAsync(groupId, tenantId, expectedRevision,
            add ? "group.member-added" : "group.member-removed", actor, db, access, invariant, http, clock, async (_, token) =>
            {
                var membership = await db.AccessGroupMemberships.FindAsync([groupId, principalId], token).ConfigureAwait(false);
                if (!add)
                {
                    if (membership is not null) db.AccessGroupMemberships.Remove(membership);
                    return null;
                }
                if (actor.FindFirst("netratel_principal_id")?.Value == principalId &&
                    !await IsInstanceAdministratorAsync(actor, access, token).ConfigureAwait(false)) return Results.Forbid();
                if (!await db.TenantMemberships.AnyAsync(member => member.TenantId == tenantId && member.PrincipalId == principalId, token).ConfigureAwait(false) ||
                    await db.Users.AnyAsync(user => user.PrincipalId == principalId && user.ArchivedAtUtc != null, token).ConfigureAwait(false))
                    return Results.NotFound();
                if (membership is null) db.AccessGroupMemberships.Add(new() { GroupId = groupId, PrincipalId = principalId });
                if (await db.AccessGroupRoleAssignments.AnyAsync(grant => grant.GroupId == groupId &&
                    (grant.ResourceScopeJson != AccessResourceScopeStorage.TenantWide || grant.Role!.ResourceScopeJson != AccessResourceScopeStorage.TenantWide), token)
                    .ConfigureAwait(false)) await MarkResourceRestrictedAsync(db, principalId, token).ConfigureAwait(false);
                return null;
            }, ct);

    private static Task<IResult> AssignGroupRoleAsync(string groupId, string roleId, int tenantId, long expectedRevision, long? expectedRoleRevision, AssignmentScopeChange? change, OrchestratorDbContext app, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, CancellationToken ct) => ChangeGroupRoleAsync(groupId, roleId, tenantId, expectedRevision, true, actor, db, access, invariant, http, clock, ct, expectedRoleRevision, change, app);

    private static Task<IResult> RemoveGroupRoleAsync(string groupId, string roleId, int tenantId, long expectedRevision, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, CancellationToken ct) => ChangeGroupRoleAsync(groupId, roleId, tenantId, expectedRevision, false, actor, db, access, invariant, http, clock, ct);

    private static Task<IResult> ChangeGroupRoleAsync(string groupId, string roleId, int tenantId, long expectedRevision, bool add,
        ClaimsPrincipal actor, NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct, long? expectedRoleRevision = null, AssignmentScopeChange? change = null,
        OrchestratorDbContext? app = null) => ChangeGroupAsync(groupId, tenantId, expectedRevision,
            add ? "group.role-assigned" : "group.role-removed", actor, db, access, invariant, http, clock, async (_, token) =>
            {
                var assignment = await db.AccessGroupRoleAssignments.FindAsync([groupId, roleId], token).ConfigureAwait(false);
                if (!add)
                {
                    if (assignment is not null) db.AccessGroupRoleAssignments.Remove(assignment);
                    return null;
                }
                var role = await ReadVisibleRoleAsync(roleId, tenantId, actor, db, access, token).ConfigureAwait(false);
                if (role is null) return Results.NotFound();
                if (role.ArchivedAtUtc.HasValue || !SupportsTenant(role)) return InvalidRole();
                if ((change is not null || expectedRoleRevision.HasValue || role.ResourceScopeJson != AccessResourceScopeStorage.TenantWide) &&
                    role.Revision != expectedRoleRevision)
                    return Results.Conflict(new { error = "role_changed" });
                var actorId = actor.FindFirst("netratel_principal_id")?.Value;
                if (!await IsInstanceAdministratorAsync(actor, access, token).ConfigureAwait(false) &&
                    await db.AccessGroupMemberships.AnyAsync(member => member.GroupId == groupId && member.PrincipalId == actorId, token).ConfigureAwait(false))
                    return Results.Forbid();
                if (assignment is not null && change is null) return null;
                var roleScope = AccessResourceScopeStorage.Read(role.ResourceScopeJson);
                var follow = change?.FollowRoleScope == true;
                if (follow && (role.TenantId is null || roleScope is null || change!.ResourceScope is not null ||
                    string.IsNullOrEmpty(actorId))) return InvalidResourceScope();
                if (change?.ResourceScope is { } requested)
                {
                    if (!await ValidResourceScopeAsync(requested, tenantId, app!, token).ConfigureAwait(false)) return InvalidResourceScope();
                    if (!await CanDelegateResourcesAsync(actor, access, tenantId, requested, token).ConfigureAwait(false)) return Results.Forbid();
                }
                if (assignment is null)
                {
                    assignment = new() { GroupId = groupId, RoleId = roleId };
                    db.AccessGroupRoleAssignments.Add(assignment);
                }
                var effective = AccessResourceScopeStorage.Intersect(roleScope, change?.ResourceScope);
                assignment.FollowRoleApprovedBy = follow ? actorId : null;
                assignment.ResourceScopeJson = follow || effective is null ? AccessResourceScopeStorage.TenantWide : AccessResourceScopeStorage.Write(effective);
                if (effective is not null)
                    await MarkResourceRestrictedAsync(db, db.AccessGroupMemberships.Where(member => member.GroupId == groupId)
                        .Select(member => member.PrincipalId), token).ConfigureAwait(false);
                return null;
            }, ct);

    private static async Task<IResult> ChangeGroupAsync(string groupId, int tenantId, long expectedRevision, string action, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, Func<AccessGroup, CancellationToken, Task<IResult?>> change, CancellationToken ct, bool delete = false)
    {
        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            if (!await CanManageAssignmentsAsync(actor, null, tenantId, db, access, token).ConfigureAwait(false)) return Results.Forbid();
            var group = await db.AccessGroups.SingleOrDefaultAsync(group => group.Id == groupId && group.TenantId == tenantId, token).ConfigureAwait(false);
            if (group is null) return Results.NotFound();
            if (group.Revision != expectedRevision) return Results.Conflict(new { error = "group_changed" });
            var grants = await db.AccessGroupRoleAssignments.Include(grant => grant.Role)!.ThenInclude(role => role!.Permissions)
                .Where(grant => grant.GroupId == groupId).ToListAsync(token).ConfigureAwait(false);
            foreach (var grant in grants)
            {
                if (!await CanManageAssignmentsAsync(actor, grant.Role, tenantId, db, access, token).ConfigureAwait(false) ||
                    !await CanDelegateResourcesAsync(actor, access, tenantId, AccessResourceScopeStorage.Read(grant.ResourceScopeJson), token)
                        .ConfigureAwait(false)) return Results.Forbid();
            }
            var before = await GroupResponseAsync(group, db, token).ConfigureAwait(false);
            if (await change(group, token).ConfigureAwait(false) is { } rejected) return rejected;
            if (!delete) group.Revision++;
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            var after = delete ? null : await GroupResponseAsync(group, db, token).ConfigureAwait(false);
            IdentityAccessAudit.Record(db, http, clock, groupId, tenantId, action, before, after, group.Revision);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return delete ? Results.NoContent() : Results.Ok(after);
        }, ct).ConfigureAwait(false);
    }

    private static async Task<AccessGroupResponse> GroupResponseAsync(AccessGroup group, NetRatelIdentityDbContext db, CancellationToken ct)
    {
        var members = await db.AccessGroupMemberships.Where(member => member.GroupId == group.Id).Select(member => member.PrincipalId)
            .OrderBy(id => id).ToArrayAsync(ct).ConfigureAwait(false);
        var roles = await db.AccessGroupRoleAssignments.Where(assignment => assignment.GroupId == group.Id).OrderBy(assignment => assignment.RoleId)
            .Select(assignment => new AccessGroupRoleScope(assignment.RoleId, assignment.Role!.Revision,
                ScopeSummary(assignment.Role.ResourceScopeJson, assignment.ResourceScopeJson)) { FollowRoleScope = assignment.FollowRoleApprovedBy != null,
                    AssignmentCeiling = AccessResourceScopeStorage.Read(assignment.ResourceScopeJson) })
            .ToArrayAsync(ct).ConfigureAwait(false);
        return new(group.Id, group.TenantId, group.Name, group.Revision, members, roles.Select(role => role.RoleId).ToArray()) { RoleScopes = roles };
    }

    private static AccessResourceScopeSummary? ScopeSummary(string role, string grant)
    {
        var scope = AccessResourceScopeStorage.Intersect(AccessResourceScopeStorage.Read(role), AccessResourceScopeStorage.Read(grant));
        return scope is null ? null : AccessResourceScopeSummary.From(scope);
    }

    private static IResult InvalidGroupName() => Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["Use a group name of 1 to 128 characters."] });

    public sealed record CreateGroupRequest(int TenantId, string Name);
    public sealed record UpdateGroupRequest(int TenantId, string Name, long ExpectedRevision);
    public sealed record AccessGroupResponse(string Id, int TenantId, string Name, long Revision, IReadOnlyList<string> PrincipalIds, IReadOnlyList<string> RoleIds)
    {
        public IReadOnlyList<AccessGroupRoleScope> RoleScopes { get; init; } = [];
    }
}
