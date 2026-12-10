using System.Net.Http.Json;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.Web.Services.Access;

public partial interface IAccessAdministrationApiService
{
    Task<IReadOnlyList<NetRatelPermissionDefinition>> GetPermissionCatalogAsync(int? tenantId) => Task.FromResult<IReadOnlyList<NetRatelPermissionDefinition>>([]);
    async Task<AccessRoleDto?> GetRoleAsync(AccessRoleDto role, int? tenantId) =>
        (await GetRolesAsync(tenantId)).SingleOrDefault(item => item.Id == role.Id);
    Task<AccessRoleImpactDto?> GetRoleImpactAsync(AccessRoleDto role) => throw new NotSupportedException();
    Task<AccessRoleChangeImpact?> PreviewRoleChangeAsync(AccessRoleDto role, AccessRoleDraftDto draft, CancellationToken ct) =>
        Task.FromResult<AccessRoleChangeImpact?>(null);
    Task SaveRoleAsync(AccessRoleDto? role, AccessRoleDraftDto draft) => throw new NotSupportedException();
    Task CloneRoleAsync(AccessRoleDto role, string name, int? tenantId) => throw new NotSupportedException();
    Task RetireRoleAsync(AccessRoleDto role, bool archive) => throw new NotSupportedException();
    Task SaveAssignmentScopeAsync(string principalId, AccessRoleDto role, int tenantId, AssignmentScopeChange change, RoleAssignmentDto? assignment) =>
        !change.FollowRoleScope && assignment is null ? AssignAsync(principalId, role.Id, tenantId, role.Revision, change.ResourceScope)
            : throw new NotSupportedException();
    Task SaveGroupRoleScopeAsync(AccessGroupDto group, AccessRoleDto role, AssignmentScopeChange change) => throw new NotSupportedException();
    Task<IReadOnlyList<AccessGroupDto>> GetGroupsAsync(int tenantId) => Task.FromResult<IReadOnlyList<AccessGroupDto>>([]);
    Task SaveGroupAsync(int tenantId, AccessGroupDto? group, string name) => throw new NotSupportedException();
    Task DeleteGroupAsync(AccessGroupDto group) => throw new NotSupportedException();
    Task ChangeGroupGrantAsync(AccessGroupDto group, string targetId, bool role, bool add) => throw new NotSupportedException();
    Task AssignGroupRoleAsync(AccessGroupDto group, string roleId, long? expectedRoleRevision) => ChangeGroupGrantAsync(group, roleId, true, true);
    Task<AccessResourceOptionPage> SearchResourceOptionsAsync(int tenantId, AccessResourceKind kind, string search, int page, CancellationToken ct) =>
        Task.FromResult(new AccessResourceOptionPage([], 0));
    Task<AccessResourceOptionPage> ResolveResourceOptionsAsync(int tenantId, AccessResourceKind kind, IReadOnlyList<Guid> ids, CancellationToken ct) =>
        Task.FromResult(new AccessResourceOptionPage([], 0));
    Task<EffectiveAccessInspection?> InspectAccessAsync(string principalId, int? tenantId) => Task.FromResult<EffectiveAccessInspection?>(null);
    Task<EffectiveAccessSubjects?> FindEffectiveSubjectsAsync(int tenantId, string permission, int offset) => Task.FromResult<EffectiveAccessSubjects?>(null);
    Task<IReadOnlyList<IdentityAccessAuditDto>> GetIdentityAuditAsync(int? tenantId, int offset, int limit) => Task.FromResult<IReadOnlyList<IdentityAccessAuditDto>>([]);
}

public sealed partial class AccessAdministrationApiService
{
    public async Task<IReadOnlyList<NetRatelPermissionDefinition>> GetPermissionCatalogAsync(int? tenantId) =>
        await Client.GetFromJsonAsync<NetRatelPermissionDefinition[]>($"/api/v2/access/permissions{Query(tenantId)}").ConfigureAwait(false) ?? [];

    public Task<AccessRoleImpactDto?> GetRoleImpactAsync(AccessRoleDto role) =>
        Client.GetFromJsonAsync<AccessRoleImpactDto>($"{RolePath(role)}/impact{Query(role.TenantId)}");

    public Task<AccessRoleDto?> GetRoleAsync(AccessRoleDto role, int? tenantId) =>
        Client.GetFromJsonAsync<AccessRoleDto>($"{RolePath(role)}{Query(tenantId)}");

    public async Task<AccessRoleChangeImpact?> PreviewRoleChangeAsync(AccessRoleDto role, AccessRoleDraftDto draft, CancellationToken ct)
    {
        using var response = await Client.PostAsJsonAsync($"{RolePath(role)}/impact", draft, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AccessRoleChangeImpact>(cancellationToken: ct).ConfigureAwait(false);
    }

    public Task SaveRoleAsync(AccessRoleDto? role, AccessRoleDraftDto draft) => role is null
        ? SendAsync(HttpMethod.Post, "/api/v2/access/roles", draft)
        : SendAsync(HttpMethod.Put, RolePath(role), draft);

    public Task CloneRoleAsync(AccessRoleDto role, string name, int? tenantId) =>
        SendAsync(HttpMethod.Post, $"{RolePath(role)}/clone", new { name, tenantId, expectedRevision = role.Revision });

    public Task RetireRoleAsync(AccessRoleDto role, bool archive) => SendAsync(archive ? HttpMethod.Post : HttpMethod.Delete,
        $"{RolePath(role)}{(archive ? "/archive" : "")}{RevisionQuery(role.TenantId, role.Revision ?? 0)}");

    public Task SaveAssignmentScopeAsync(string principalId, AccessRoleDto role, int tenantId, AssignmentScopeChange change, RoleAssignmentDto? assignment) =>
        SendAsync(HttpMethod.Put, $"/api/v2/access/principals/{Uri.EscapeDataString(principalId)}/assignments",
            new { roleId = role.Id, tenantId, expectedRoleRevision = role.Revision, assignmentId = assignment?.Id,
                expectedAssignmentRevision = assignment?.Revision, change.FollowRoleScope, change.ResourceScope });

    public Task SaveGroupRoleScopeAsync(AccessGroupDto group, AccessRoleDto role, AssignmentScopeChange change) =>
        SendAsync(HttpMethod.Put, $"{GroupPath(group)}/roles/{Uri.EscapeDataString(role.Id)}{RevisionQuery(group.TenantId, group.Revision)}&expectedRoleRevision={role.Revision}", change);

    public async Task<IReadOnlyList<AccessGroupDto>> GetGroupsAsync(int tenantId) =>
        await Client.GetFromJsonAsync<AccessGroupDto[]>($"/api/v2/access/groups{Query(tenantId)}").ConfigureAwait(false) ?? [];

    public Task SaveGroupAsync(int tenantId, AccessGroupDto? group, string name) => group is null
        ? SendAsync(HttpMethod.Post, "/api/v2/access/groups", new { tenantId, name })
        : SendAsync(HttpMethod.Put, GroupPath(group), new { tenantId, name, expectedRevision = group.Revision });

    public Task DeleteGroupAsync(AccessGroupDto group) => SendAsync(HttpMethod.Delete,
        $"{GroupPath(group)}{RevisionQuery(group.TenantId, group.Revision)}");

    public Task ChangeGroupGrantAsync(AccessGroupDto group, string targetId, bool role, bool add) =>
        SendAsync(add ? HttpMethod.Put : HttpMethod.Delete, $"{GroupPath(group)}/{(role ? "roles" : "members")}/{Uri.EscapeDataString(targetId)}" +
            RevisionQuery(group.TenantId, group.Revision));

    public Task AssignGroupRoleAsync(AccessGroupDto group, string roleId, long? expectedRoleRevision) =>
        SendAsync(HttpMethod.Put, $"{GroupPath(group)}/roles/{Uri.EscapeDataString(roleId)}" +
            RevisionQuery(group.TenantId, group.Revision) + (expectedRoleRevision.HasValue ? $"&expectedRoleRevision={expectedRoleRevision}" : ""));

    public async Task<AccessResourceOptionPage> SearchResourceOptionsAsync(int tenantId, AccessResourceKind kind, string search, int page,
        CancellationToken ct) => await Client.GetFromJsonAsync<AccessResourceOptionPage>(
            $"/api/v2/access/resource-options/{kind}?tenantId={tenantId}&page={page}&search={Uri.EscapeDataString(search)}", ct)
            .ConfigureAwait(false) ?? new([], 0);

    public async Task<AccessResourceOptionPage> ResolveResourceOptionsAsync(int tenantId, AccessResourceKind kind, IReadOnlyList<Guid> ids,
        CancellationToken ct)
    {
        using var response = await Client.PostAsJsonAsync($"/api/v2/access/resource-options/{kind}/resolve?tenantId={tenantId}", ids, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AccessResourceOptionPage>(cancellationToken: ct).ConfigureAwait(false) ?? new([], 0);
    }

    public Task<EffectiveAccessInspection?> InspectAccessAsync(string principalId, int? tenantId) => Client.GetFromJsonAsync<EffectiveAccessInspection>(
        $"/api/v2/access/principals/{Uri.EscapeDataString(principalId)}/effective{Query(tenantId)}");

    public Task<EffectiveAccessSubjects?> FindEffectiveSubjectsAsync(int tenantId, string permission, int offset) => Client.GetFromJsonAsync<EffectiveAccessSubjects>(
        $"/api/v2/access/effective-subjects?tenantId={tenantId}&permission={Uri.EscapeDataString(permission)}&offset={offset}");

    public async Task<IReadOnlyList<IdentityAccessAuditDto>> GetIdentityAuditAsync(int? tenantId, int offset, int limit) =>
        await Client.GetFromJsonAsync<IdentityAccessAuditDto[]>($"/api/v2/access/audit?offset={offset}&limit={limit}{TenantParameter(tenantId)}")
            .ConfigureAwait(false) ?? [];

    private static string RolePath(AccessRoleDto role) => $"/api/v2/access/roles/{Uri.EscapeDataString(role.Id)}";
    private static string GroupPath(AccessGroupDto group) => $"/api/v2/access/groups/{Uri.EscapeDataString(group.Id)}";
    private static string TenantParameter(int? tenantId) => tenantId.HasValue ? $"&tenantId={tenantId}" : string.Empty;
    private static string RevisionQuery(int? tenantId, long revision) => $"?expectedRevision={revision}{TenantParameter(tenantId)}";

    private async Task SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await Client.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}

public sealed record AccessRoleDraftDto(string Name, string? Description, int DelegationRank, int? TenantId, long? ExpectedRevision,
    IReadOnlyList<string> Permissions)
{
    public AccessResourceScope? ResourceScope { get; init; }
}
public sealed record AccessRoleImpactDto(string RoleId, long Revision, int DirectAssignments, int GroupAssignments);
public sealed record AccessGroupDto(string Id, int TenantId, string Name, long Revision, IReadOnlyList<string> PrincipalIds, IReadOnlyList<string> RoleIds)
{
    public IReadOnlyList<AccessGroupRoleScope> RoleScopes { get; init; } = [];
}
public sealed record IdentityAccessAuditDto(string Id, string? ActorPrincipalId, string TargetId, int? TenantId, string Action, string? Before,
    string? After, long Revision, DateTimeOffset OccurredAtUtc, string? Reason);
