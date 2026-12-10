using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Endpoints.Auth;

public static partial class AccessAdministrationEndpoints
{
    private static void MapRoleLifecycle(RouteGroupBuilder group)
    {
        MapResourceScopeOptions(group);
        var roles = group.MapGroup("/roles").RequireAuthorization("InteractiveAccount");
        group.MapPost("/roles", CreateRoleAsync).RequireAuthorization("InteractiveAccount").Produces<AccessRoleResponse>(StatusCodes.Status201Created);
        roles.MapGet("/{roleId}", ReadRoleAsync).Produces<AccessRoleResponse>();
        roles.MapPut("/{roleId}", UpdateRoleAsync).Produces<AccessRoleResponse>();
        roles.MapPost("/{roleId}/clone", CloneRoleAsync).Produces<AccessRoleResponse>(StatusCodes.Status201Created);
        roles.MapGet("/{roleId}/impact", ReadRoleImpactAsync).Produces<RoleImpactResponse>();
        roles.MapPost("/{roleId}/impact", PreviewRoleChangeAsync).Produces<AccessRoleChangeImpact>();
        roles.MapPost("/{roleId}/archive", ArchiveRoleAsync).Produces<AccessRoleResponse>();
        roles.MapDelete("/{roleId}", DeleteRoleAsync);
        group.MapGet("/principals/{principalId}/effective", InspectEffectiveAccessAsync)
            .RequireAuthorization("InteractiveAccount").Produces<EffectiveAccessInspection>();
        group.MapGet("/effective-subjects", FindEffectiveSubjectsAsync)
            .RequireAuthorization("InteractiveAccount").Produces<EffectiveAccessSubjects>();
    }

    private static Task<IResult> CreateRoleAsync(CreateAccessRoleRequest request, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, OrchestratorDbContext app, IEffectiveAccessService access, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct) =>
        invariant.ExecuteDestructiveMutationAsync(token => AddRoleAsync(request, actor, db, app, access, http, clock, token), ct);

    private static async Task<IResult> AddRoleAsync(CreateAccessRoleRequest request, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, OrchestratorDbContext app, IEffectiveAccessService access, HttpContext http,
        TimeProvider clock, CancellationToken ct)
    {
        if (!await CanManageAssignmentsAsync(actor, null, request.TenantId, db, access, ct).ConfigureAwait(false)) return Results.Forbid();
        if (request.TenantId is int tenant && !await app.Tenants.AnyAsync(item => item.Id == tenant && item.DeletedAtUtc == null, ct).ConfigureAwait(false))
            return Results.NotFound();
        if (PreparedRole(request) is not { } role) return InvalidRole();
        if (!await CanManageAssignmentsAsync(actor, role, request.TenantId, db, access, ct).ConfigureAwait(false)) return Results.Forbid();
        if (!await ValidResourceScopeAsync(request.ResourceScope, request.TenantId, app, ct).ConfigureAwait(false)) return InvalidResourceScope();
        if (await db.AccessRoles.AnyAsync(candidate => candidate.TenantId == role.TenantId && candidate.Name == role.Name, ct).ConfigureAwait(false))
            return Results.Conflict(new { error = "role_name_exists" });
        db.AccessRoles.Add(role);
        var response = ToResponse(role);
        IdentityAccessAudit.Record(db, http, clock, role.Id, role.TenantId, "role.created", null, response, role.Revision);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var location = $"/api/v2/access/roles/{role.Id}";
        if (role.TenantId is int ownerTenant) location += $"?tenantId={ownerTenant}";
        return Results.Created(location, response);
    }

    private static async Task<IResult> UpdateRoleAsync(string roleId, UpdateAccessRoleRequest request, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, OrchestratorDbContext app, IEffectiveAccessService access, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct)
    {
        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            var role = await ReadManageableRoleAsync(roleId, request.TenantId, actor, db, access, token).ConfigureAwait(false);
            if (role is null) return Results.NotFound();
            if (role.IsBuiltIn || role.ArchivedAtUtc.HasValue || role.Revision != request.ExpectedRevision)
                return Results.Conflict(new { error = "role_not_editable" });
            if (ProposedRole(role, request) is not { } proposed)
                return InvalidRole();
            if (!await CanManageAssignmentsAsync(actor, proposed, role.TenantId, db, access, token).ConfigureAwait(false)) return Results.Forbid();
            if (!await ValidResourceScopeAsync(request.ResourceScope, role.TenantId, app, token).ConfigureAwait(false)) return InvalidResourceScope();
            if (!await IsInstanceAdministratorAsync(actor, access, token).ConfigureAwait(false))
            {
                var actorId = actor.FindFirst("netratel_principal_id")?.Value;
                if (await db.PrincipalRoleAssignments.AnyAsync(assignment => assignment.RoleId == roleId && assignment.PrincipalId == actorId, token)
                        .ConfigureAwait(false) || await db.AccessGroupRoleAssignments.AnyAsync(assignment => assignment.RoleId == roleId &&
                        db.AccessGroupMemberships.Any(member => member.GroupId == assignment.GroupId && member.PrincipalId == actorId), token)
                        .ConfigureAwait(false)) return Results.Forbid();
            }
            if (await db.AccessRoles.AnyAsync(candidate => candidate.Id != roleId && candidate.TenantId == role.TenantId &&
                    candidate.Name == proposed.Name, token).ConfigureAwait(false)) return Results.Conflict(new { error = "role_name_exists" });
            if (!SupportsTenant(proposed) && (await db.PrincipalRoleAssignments.AnyAsync(assignment => assignment.RoleId == roleId && assignment.TenantId.HasValue, token)
                    .ConfigureAwait(false) || await db.AccessGroupRoleAssignments.AnyAsync(assignment => assignment.RoleId == roleId, token).ConfigureAwait(false)))
                return Results.Conflict(new { error = "role_has_tenant_assignments" });

            var previousScope = AccessResourceScopeStorage.Read(role.ResourceScopeJson);
            var proposedScope = AccessResourceScopeStorage.Read(proposed.ResourceScopeJson);
            if (!ScopeContains(previousScope, proposedScope) ||
                proposed.Permissions.Select(p => p.Permission).Except(role.Permissions.Select(p => p.Permission)).Any())
            {
                var approvers = await db.PrincipalRoleAssignments.Where(grant => grant.RoleId == roleId && grant.FollowRoleApprovedBy != null)
                    .Select(grant => grant.FollowRoleApprovedBy).Union(db.AccessGroupRoleAssignments
                        .Where(grant => grant.RoleId == roleId && grant.FollowRoleApprovedBy != null)
                        .Select(grant => grant.FollowRoleApprovedBy)).ToArrayAsync(token).ConfigureAwait(false);
                foreach (var approver in approvers)
                {
                    var retained = new ClaimsPrincipal(new ClaimsIdentity([new Claim("netratel_principal_id", approver!)], "ReviewedAssignment"));
                    if (!await CanManageAssignmentsAsync(retained, proposed, role.TenantId, db, access, token).ConfigureAwait(false))
                        return Results.Conflict(new { error = "follow_role_approval_required" });
                }
            }

            var before = ToResponse(role);
            role.Name = proposed.Name;
            role.Description = proposed.Description;
            role.DelegationRank = proposed.DelegationRank;
            if (request.ResourceScope is not null)
            {
                if (role.ResourceScopeJson == AccessResourceScopeStorage.TenantWide)
                {
                    // The first restricted revision binds existing broad grants to the reviewed selection.
                    await db.PrincipalRoleAssignments.Where(grant => grant.RoleId == roleId &&
                            grant.ResourceScopeJson == AccessResourceScopeStorage.TenantWide && grant.FollowRoleApprovedBy == null)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(grant => grant.ResourceScopeJson, proposed.ResourceScopeJson), token)
                        .ConfigureAwait(false);
                    await db.AccessGroupRoleAssignments.Where(grant => grant.RoleId == roleId &&
                            grant.ResourceScopeJson == AccessResourceScopeStorage.TenantWide && grant.FollowRoleApprovedBy == null)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(grant => grant.ResourceScopeJson, proposed.ResourceScopeJson), token)
                        .ConfigureAwait(false);
                }
                role.ResourceScopeJson = proposed.ResourceScopeJson;
                var members = db.AccessGroupRoleAssignments.Where(grant => grant.RoleId == roleId)
                    .Join(db.AccessGroupMemberships, grant => grant.GroupId, member => member.GroupId, (_, member) => member.PrincipalId);
                await MarkResourceRestrictedAsync(db, db.PrincipalRoleAssignments.Where(grant => grant.RoleId == roleId)
                    .Select(grant => grant.PrincipalId).Union(members), token).ConfigureAwait(false);
            }
            role.Revision++;
            var permissions = proposed.Permissions.Select(permission => permission.Permission).ToHashSet(StringComparer.Ordinal);
            foreach (var existing in role.Permissions.ToArray())
            {
                if (!permissions.Remove(existing.Permission)) role.Permissions.Remove(existing);
            }
            foreach (var permission in permissions) role.Permissions.Add(new() { Permission = permission });
            var response = ToResponse(role);
            IdentityAccessAudit.Record(db, http, clock, role.Id, role.TenantId, "role.updated", before, response, role.Revision);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return Results.Ok(response);
        }, ct).ConfigureAwait(false);
    }

    private static async Task<IResult> CloneRoleAsync(string roleId, CloneAccessRoleRequest request, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, OrchestratorDbContext app, IEffectiveAccessService access, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct)
    {
        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            var source = await ReadVisibleRoleAsync(roleId, request.TenantId, actor, db, access, token).ConfigureAwait(false);
            if (source is null || source.ArchivedAtUtc.HasValue) return Results.NotFound();
            if (source.Revision != request.ExpectedRevision) return Results.Conflict(new { error = "role_changed" });
            return await AddRoleAsync(new(request.Name, source.Description, Math.Min(source.DelegationRank, 999), request.TenantId,
                source.Permissions.Select(permission => permission.Permission).ToArray())
                { ResourceScope = AccessResourceScopeStorage.Read(source.ResourceScopeJson) }, actor, db, app, access, http, clock, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static async Task<IResult> ReadRoleImpactAsync(string roleId, int? tenantId, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, CancellationToken ct)
    {
        var role = await ReadManageableRoleAsync(roleId, tenantId, actor, db, access, ct).ConfigureAwait(false);
        return role is null ? Results.NotFound() : Results.Ok(await RoleImpactAsync(role, db, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> PreviewRoleChangeAsync(string roleId, UpdateAccessRoleRequest request, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, HttpContext http, CancellationToken ct)
    {
        var role = await ReadManageableRoleAsync(roleId, request.TenantId, actor, db, access, ct).ConfigureAwait(false);
        if (role is null) return Results.NotFound();
        if (role.IsBuiltIn || role.ArchivedAtUtc.HasValue || role.Revision != request.ExpectedRevision)
            return Results.Conflict(new { error = "role_not_editable" });
        if (ProposedRole(role, request) is not { } proposed || request.ResourceScope is { } scope && !AccessResourceScopeStorage.IsValid(scope))
            return InvalidRole();
        if (!await CanManageAssignmentsAsync(actor, proposed, role.TenantId, db, access, ct).ConfigureAwait(false))
            return Results.Forbid();

        var direct = await db.PrincipalRoleAssignments.Where(grant => grant.RoleId == roleId)
            .GroupBy(grant => grant.ResourceScopeJson)
            .Select(grants => new AssignmentCeiling(grants.Key, grants.Count())).ToArrayAsync(ct).ConfigureAwait(false);
        var groups = await db.AccessGroupRoleAssignments.Where(grant => grant.RoleId == roleId)
            .GroupBy(grant => grant.ResourceScopeJson)
            .Select(grants => new AssignmentCeiling(grants.Key, grants.Count())).ToArrayAsync(ct).ConfigureAwait(false);

        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new AccessRoleChangeImpact(role.Revision, CompareGrants(role, proposed, direct), CompareGrants(role, proposed, groups)));
    }

    private sealed record AssignmentCeiling(string ScopeJson, int Count);

    private static AccessRoleGrantImpact CompareGrants(AccessRole role, AccessRole proposed, AssignmentCeiling[] grants)
    {
        var previous = AccessResourceScopeStorage.Read(role.ResourceScopeJson);
        var next = AccessResourceScopeStorage.Read(proposed.ResourceScopeJson);
        var before = role.Permissions.Select(permission => permission.Permission).ToHashSet(StringComparer.Ordinal);
        var after = proposed.Permissions.Select(permission => permission.Permission).ToHashSet(StringComparer.Ordinal);
        var added = !after.IsSubsetOf(before);
        var removed = !before.IsSubsetOf(after);
        var gains = 0;
        var losses = 0;
        foreach (var grant in grants)
        {
            var ceiling = AccessResourceScopeStorage.Read(grant.ScopeJson);
            var oldScope = AccessResourceScopeStorage.Intersect(previous, ceiling);
            var newScope = AccessResourceScopeStorage.Intersect(next, ceiling);
            if (HasResources(newScope) && (added || !ScopeContains(oldScope, newScope))) gains += grant.Count;
            if (HasResources(oldScope) && (removed || !ScopeContains(newScope, oldScope))) losses += grant.Count;
        }
        return new(grants.Sum(grant => grant.Count), gains, losses);
    }

    private static bool HasResources(AccessResourceScope? scope) => scope is null || Enum.GetValues<AccessResourceKind>()
        .Any(kind => scope.For(kind) is { Mode: AccessResourceMode.All } or
            { Mode: AccessResourceMode.Selected, Ids.Length: > 0 });

    private static bool ScopeContains(AccessResourceScope? outer, AccessResourceScope? inner) =>
        outer is null || inner is not null && Enum.GetValues<AccessResourceKind>().All(kind =>
        {
            var outerSelection = outer.For(kind);
            var innerSelection = inner.For(kind);
            return outerSelection?.Mode == AccessResourceMode.All ||
                innerSelection?.Mode != AccessResourceMode.All && !SelectedIds(innerSelection).Except(SelectedIds(outerSelection)).Any();
        });

    private static async Task<IResult> ReadRoleAsync(string roleId, int? tenantId, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, CancellationToken ct)
    {
        var role = await ReadVisibleRoleAsync(roleId, tenantId, actor, db, access, ct).ConfigureAwait(false);
        return role is null ? Results.NotFound() : Results.Ok(ToResponse(role));
    }

    private static Task<IResult> ArchiveRoleAsync(string roleId, int? tenantId, long expectedRevision, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct) =>
        RetireRoleAsync(roleId, tenantId, expectedRevision, archive: true, actor, db, access, invariant, http, clock, ct);

    private static Task<IResult> DeleteRoleAsync(string roleId, int? tenantId, long expectedRevision, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct) =>
        RetireRoleAsync(roleId, tenantId, expectedRevision, archive: false, actor, db, access, invariant, http, clock, ct);

    private static async Task<IResult> RetireRoleAsync(string roleId, int? tenantId, long expectedRevision, bool archive,
        ClaimsPrincipal actor, NetRatelIdentityDbContext db, IEffectiveAccessService access, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct)
    {
        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            var role = await ReadManageableRoleAsync(roleId, tenantId, actor, db, access, token).ConfigureAwait(false);
            if (role is null) return Results.NotFound();
            if (role.IsBuiltIn || role.Revision != expectedRevision || archive && role.ArchivedAtUtc.HasValue)
                return Results.Conflict(new { error = "role_not_editable" });
            var impact = await RoleImpactAsync(role, db, token).ConfigureAwait(false);
            if (!archive && (impact.DirectAssignments > 0 || impact.GroupAssignments > 0)) return Results.Conflict(impact);
            var before = ToResponse(role);
            if (archive)
            {
                role.ArchivedAtUtc = clock.GetUtcNow();
                role.Revision++;
            }
            else db.AccessRoles.Remove(role);
            var after = archive ? ToResponse(role) : null;
            IdentityAccessAudit.Record(db, http, clock, role.Id, role.TenantId, archive ? "role.archived" : "role.deleted", before, after, role.Revision);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return archive ? Results.Ok(after) : Results.NoContent();
        }, ct).ConfigureAwait(false);
    }

    private static async Task<IResult> InspectEffectiveAccessAsync(string principalId, int? tenantId, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, OrchestratorDbContext tenants, IEffectiveAccessService access, HttpContext http, CancellationToken ct)
    {
        if (!await CanManageAssignmentsAsync(actor, null, tenantId, db, access, ct).ConfigureAwait(false)) return Results.Forbid();
        if (tenantId is int scope && !await tenants.Tenants.AnyAsync(tenant => tenant.Id == scope && tenant.DeletedAtUtc == null, ct)
                .ConfigureAwait(false)) return Results.NotFound();
        if (!await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false) &&
            !await db.TenantMemberships.AnyAsync(membership => membership.PrincipalId == principalId && membership.TenantId == tenantId, ct)
                .ConfigureAwait(false)) return Results.NotFound();
        if (!await db.ApplicationPrincipals.AnyAsync(principal => principal.Id == principalId, ct).ConfigureAwait(false)) return Results.NotFound();
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(await access.InspectAsync(principalId, tenantId, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> FindEffectiveSubjectsAsync(int tenantId, string permission, int? offset, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, OrchestratorDbContext tenants, IEffectiveAccessService access, HttpContext http, CancellationToken ct)
    {
        if (!await CanManageAssignmentsAsync(actor, null, tenantId, db, access, ct).ConfigureAwait(false)) return Results.Forbid();
        if (!NetRatelPermissionCatalog.ById.TryGetValue(permission, out var definition) || (definition.Scopes & PermissionScope.Tenant) == 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["permission"] = ["Choose a registered tenant permission."] });
        if (!await access.AuthorizeAsync(actor, permission, tenantId, ct).ConfigureAwait(false)) return Results.Forbid();
        if (!await tenants.Tenants.AnyAsync(tenant => tenant.Id == tenantId && tenant.DeletedAtUtc == null, ct).ConfigureAwait(false))
            return Results.NotFound();

        const int pageSize = 20;
        var start = Math.Max(offset ?? 0, 0);
        var members = await db.TenantMemberships.AsNoTracking().Where(member => member.TenantId == tenantId)
            .OrderBy(member => member.PrincipalId).Select(member => member.PrincipalId).Skip(start).Take(pageSize + 1)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var matches = new List<string>();
        foreach (var principalId in members.Take(pageSize))
        {
            var inspection = await access.InspectAsync(principalId, tenantId, ct).ConfigureAwait(false);
            if (inspection.Grants.Any(grant => grant.Permission == permission)) matches.Add(principalId);
        }
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new EffectiveAccessSubjects(matches, members.Length > pageSize && start <= int.MaxValue - pageSize ? start + pageSize : null));
    }

    private static async Task<AccessRole?> ReadManageableRoleAsync(string id, int? tenantId, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, CancellationToken ct)
    {
        var role = await ReadVisibleRoleAsync(id, tenantId, actor, db, access, ct).ConfigureAwait(false);
        return role?.TenantId == tenantId ? role : null;
    }

    private static async Task<AccessRole?> ReadVisibleRoleAsync(string id, int? tenantId, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, IEffectiveAccessService access, CancellationToken ct)
    {
        if (!await CanManageAssignmentsAsync(actor, null, tenantId, db, access, ct).ConfigureAwait(false)) return null;
        var role = await db.AccessRoles.Include(candidate => candidate.Permissions).SingleOrDefaultAsync(candidate =>
            candidate.Id == id && (candidate.TenantId == null || candidate.TenantId == tenantId), ct).ConfigureAwait(false);
        return role is not null && await CanManageAssignmentsAsync(actor, role, tenantId, db, access, ct).ConfigureAwait(false) ? role : null;
    }

    private static async Task<RoleImpactResponse> RoleImpactAsync(AccessRole role, NetRatelIdentityDbContext db, CancellationToken ct) => new(role.Id,
        role.Revision, await db.PrincipalRoleAssignments.CountAsync(assignment => assignment.RoleId == role.Id, ct).ConfigureAwait(false),
        await db.AccessGroupRoleAssignments.CountAsync(assignment => assignment.RoleId == role.Id, ct).ConfigureAwait(false));

    private static AccessRole? PreparedRole(CreateAccessRoleRequest request)
    {
        var name = request.Name?.Trim();
        var description = request.Description?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 128 || description?.Length > 512 || request.DelegationRank is < 0 or >= 1000)
            return null;
        var permissions = (request.Permissions ?? []).ToHashSet(StringComparer.Ordinal);
        if (permissions.Count == 0 || !permissions.IsSubsetOf(NetRatelPermissions.All)) return null;
        var role = new AccessRole { Name = name, Description = description, TenantId = request.TenantId, DelegationRank = request.DelegationRank,
            ResourceScopeJson = request.ResourceScope is { } scope ? AccessResourceScopeStorage.Write(scope) : AccessResourceScopeStorage.TenantWide };
        foreach (var permission in permissions) role.Permissions.Add(new() { Permission = permission });
        return role.TenantId.HasValue && !SupportsTenant(role) ? null : role;
    }

    private static AccessRole? ProposedRole(AccessRole role, UpdateAccessRoleRequest request)
    {
        var proposed = PreparedRole(new(request.Name, request.Description, request.DelegationRank, role.TenantId, request.Permissions)
        { ResourceScope = request.ResourceScope });
        if (proposed is not null && request.ResourceScope is null)
            proposed.ResourceScopeJson = role.ResourceScopeJson;
        return proposed;
    }

    private static bool SupportsTenant(AccessRole role) => !role.IsInstanceAdministratorRole && role.Permissions.All(permission =>
        NetRatelPermissionCatalog.ById.TryGetValue(permission.Permission, out var definition) && (definition.Scopes & PermissionScope.Tenant) != 0);

    private static IResult InvalidRole() => Results.ValidationProblem(new Dictionary<string, string[]>
        { ["role"] = ["Provide a role name, a valid delegation rank, and known permissions supported by the scope."] });

    public sealed record UpdateAccessRoleRequest(int? TenantId, long ExpectedRevision, string Name, string? Description,
        int DelegationRank, IReadOnlyList<string> Permissions)
    {
        public AccessResourceScope? ResourceScope { get; init; }
    }
    public sealed record CloneAccessRoleRequest(int? TenantId, long ExpectedRevision, string Name);
    public sealed record RoleImpactResponse(string RoleId, long Revision, int DirectAssignments, int GroupAssignments);
}
