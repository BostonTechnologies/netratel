namespace NetRatel.Shared.Contracts.Access;

public enum AccessResourceKind { Client, Sensor, CredentialProfile }

public enum AccessResourceMode { None, All, Selected }

public sealed record AccessResourceSelection(AccessResourceMode Mode, Guid[]? Ids = null);

/// <summary>Missing selections deny access to their resource kind.</summary>
public sealed record AccessResourceScope(
    AccessResourceSelection? Clients = null,
    AccessResourceSelection? Sensors = null,
    AccessResourceSelection? CredentialProfiles = null)
{
    public static AccessResourceScope? Intersect(AccessResourceScope? role, AccessResourceScope? grant) =>
        role is null || grant is null ? role ?? grant : new(
            Intersect(role.Clients, grant.Clients), Intersect(role.Sensors, grant.Sensors),
            Intersect(role.CredentialProfiles, grant.CredentialProfiles));

    private static AccessResourceSelection? Intersect(AccessResourceSelection? left, AccessResourceSelection? right)
    {
        if (left?.Mode == AccessResourceMode.All) return right;
        if (right?.Mode == AccessResourceMode.All) return left;
        return left?.Mode == AccessResourceMode.Selected && right?.Mode == AccessResourceMode.Selected
            ? new(AccessResourceMode.Selected, (left.Ids ?? []).Intersect(right.Ids ?? []).ToArray())
            : null;
    }

    public AccessResourceSelection? For(AccessResourceKind kind) => kind switch
    {
        AccessResourceKind.Client => Clients,
        AccessResourceKind.Sensor => Sensors,
        AccessResourceKind.CredentialProfile => CredentialProfiles,
        _ => null
    };
}

public readonly record struct AccessResource(AccessResourceKind Kind, Guid Id);

public sealed record AccessResourceSelectionSummary(AccessResourceMode Mode, int SelectedCount)
{
    internal static AccessResourceSelectionSummary From(AccessResourceSelection? selection) =>
        new(selection?.Mode ?? AccessResourceMode.None, selection?.Ids?.Distinct().Count() ?? 0);
}

public sealed record AccessResourceScopeSummary(AccessResourceSelectionSummary Clients, AccessResourceSelectionSummary Sensors,
    AccessResourceSelectionSummary CredentialProfiles)
{
    public static AccessResourceScopeSummary From(AccessResourceScope scope) => new(
        AccessResourceSelectionSummary.From(scope.Clients), AccessResourceSelectionSummary.From(scope.Sensors),
        AccessResourceSelectionSummary.From(scope.CredentialProfiles));
}

public sealed record AccessGroupRoleScope(string RoleId, long RoleRevision, AccessResourceScopeSummary? ResourceScope)
{
    public bool FollowRoleScope { get; init; }
    public AccessResourceScope? AssignmentCeiling { get; init; }
}

public sealed record AssignmentScopeChange(bool FollowRoleScope, AccessResourceScope? ResourceScope);

public sealed record AccessResourceOption(Guid Id, string Name, string? Detail = null, string? Hostname = null, string? OperatingSystem = null);

public sealed record AccessResourceOptionPage(IReadOnlyList<AccessResourceOption> Items, int TotalCount);
