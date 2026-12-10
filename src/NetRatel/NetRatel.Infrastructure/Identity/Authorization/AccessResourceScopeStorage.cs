using System.Text.Json;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.Infrastructure.Identity.Authorization;

public static class AccessResourceScopeStorage
{
    public const string TenantWide = "null";
    public const int MaximumSelectedIds = 1000;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly AccessResourceScope NoResources = new();

    public static string Write(AccessResourceScope scope) => JsonSerializer.Serialize(scope, Options);

    public static AccessResourceScope? Read(string json)
    {
        if (json == TenantWide) return null;
        try
        {
            var scope = JsonSerializer.Deserialize<AccessResourceScope>(json, Options);
            return scope is not null && IsValid(scope) ? scope : NoResources;
        }
        catch (JsonException)
        {
            return NoResources;
        }
    }

    public static bool IsValid(AccessResourceScope scope) =>
        IsValid(scope.Clients) && IsValid(scope.Sensors) && IsValid(scope.CredentialProfiles);

    private static bool IsValid(AccessResourceSelection? selection) => selection switch
    {
        null => true,
        { Mode: AccessResourceMode.None or AccessResourceMode.All } => selection.Ids is null or { Length: 0 },
        { Mode: AccessResourceMode.Selected } => (selection.Ids ?? []).Length <= MaximumSelectedIds &&
            (selection.Ids ?? []).All(id => id != Guid.Empty),
        _ => false
    };

    public static AccessResourceScope? Intersect(AccessResourceScope? role, AccessResourceScope? grant) =>
        AccessResourceScope.Intersect(role, grant);

    public static bool Allows(AccessResourceScope scope, AccessResource resource) => resource.Id != Guid.Empty &&
        scope.For(resource.Kind) is { } selection && (selection.Mode == AccessResourceMode.All ||
            selection.Mode == AccessResourceMode.Selected && selection.Ids?.Contains(resource.Id) == true);
}
