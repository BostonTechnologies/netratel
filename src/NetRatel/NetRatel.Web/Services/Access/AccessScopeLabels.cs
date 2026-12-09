using NetRatel.Shared.Contracts.Access;

namespace NetRatel.Web.Services.Access;

internal static class AccessScopeLabels
{
    public static string Summary(AccessResourceScopeSummary scope) => string.Join(" · ",
        Describe("clients", scope.Clients), Describe("sensors", scope.Sensors), Describe("profiles", scope.CredentialProfiles));

    private static string Describe(string resource, AccessResourceSelectionSummary selection) => selection.Mode switch
    {
        AccessResourceMode.All => $"All {resource}",
        AccessResourceMode.Selected => $"{selection.SelectedCount} selected {resource}",
        _ => $"No {resource}"
    };
}
