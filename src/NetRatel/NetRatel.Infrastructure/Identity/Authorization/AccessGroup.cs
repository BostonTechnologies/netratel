namespace NetRatel.Infrastructure.Identity.Authorization;

public sealed class AccessGroup
{
    public string Id { get; init; } = ApplicationPrincipal.CreateId();
    public required string Name { get; set; }
    public required int TenantId { get; init; }
    public long Revision { get; set; } = 1;
}

public sealed class AccessGroupMembership
{
    public required string GroupId { get; init; }
    public required string PrincipalId { get; init; }
    public AccessGroup? Group { get; init; }
}

public sealed class AccessGroupRoleAssignment
{
    public required string GroupId { get; init; }
    public required string RoleId { get; init; }
    public string? FollowRoleApprovedBy { get; set; }
    public string ResourceScopeJson { get; set; } = AccessResourceScopeStorage.TenantWide;
    public AccessGroup? Group { get; init; }
    public AccessRole? Role { get; init; }
}
