using NetRatel.Shared.Contracts.Access;

namespace NetRatel.Web.Services.Access;

internal static class AccessScopeLabels
{
    internal static readonly AccessResourceSelection All = new(AccessResourceMode.All);
    internal static readonly AccessResourceSelection None = new(AccessResourceMode.None);

    public static AccessResourceSelection Selection(AccessResourceScope? scope, AccessResourceKind kind) =>
        scope is null ? All : scope.For(kind) ?? None;

    public static bool SameSelections(AccessResourceScope? current, AccessResourceScope? proposed) =>
        Enum.GetValues<AccessResourceKind>().All(kind =>
        {
            var before = Selection(current, kind);
            var after = Selection(proposed, kind);
            return before.Mode == after.Mode && (before.Ids ?? []).ToHashSet().SetEquals(after.Ids ?? []);
        });

    public static string DescribeScope(AccessResourceScope? scope) => scope is null ? "Tenant-wide" : Summary(AccessResourceScopeSummary.From(scope));

    public static string Summary(AccessResourceScopeSummary scope) => string.Join(" · ",
        Describe("clients", scope.Clients), Describe("sensors", scope.Sensors), Describe("profiles", scope.CredentialProfiles));

    private static string Describe(string resource, AccessResourceSelectionSummary selection) => selection.Mode switch
    {
        AccessResourceMode.All => $"All {resource}",
        AccessResourceMode.Selected => $"{selection.SelectedCount} selected {resource}",
        _ => $"No {resource}"
    };
}
