namespace NetRatel.Shared.Contracts.Access;

public sealed record EffectiveAccessGrant(string Permission, string Source, string? RoleId, string? RoleName, string? GroupId,
    string? GroupName, int? TenantId)
{
    public AccessResourceScope? ResourceScope { get; init; }
    public long? RoleRevision { get; init; }
    public string? AssignmentId { get; init; }
    public long? GroupRevision { get; init; }
}

public sealed record EffectiveAccessInspection(string PrincipalId, int? TenantId, bool IsInstanceAdministrator,
    IReadOnlyList<EffectiveAccessGrant> Grants)
{
    public IReadOnlyList<EffectiveAccessConstraint> Constraints { get; init; } = [];
}

public sealed record EffectiveAccessConstraint(string Permission, IReadOnlyList<string> AdditionalPermissions, string? AdditionalPolicy);

public sealed record EffectiveAccessSubjects(IReadOnlyList<string> PrincipalIds, int? NextOffset);
