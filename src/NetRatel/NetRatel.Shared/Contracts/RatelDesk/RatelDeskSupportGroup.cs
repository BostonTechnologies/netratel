namespace NetRatel.Shared.Contracts.RatelDesk;

public sealed record RatelDeskSupportGroup(string Id, string Name)
{
    public const int MaximumSearchLength = 200;
    public const int MaximumResults = 100;

    public static bool ValidId(string? id) => id is { Length: > 0 and <= 64 } &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    public bool IsValid() => ValidId(Id) && Name is { Length: > 0 and <= 256 } &&
        !string.IsNullOrWhiteSpace(Name) && !Name.Any(char.IsControl);
}

public enum RatelDeskSupportGroupStatus { Available, Unsupported, Denied, Unavailable, StaleConnector, InvalidQuery }

public sealed record RatelDeskSupportGroupResult(RatelDeskSupportGroupStatus Status, string Code,
    IReadOnlyList<RatelDeskSupportGroup> Groups);

public sealed record RatelDeskSupportGroupQuery(long? Revision = null, string? Q = null, string? Id = null, int? Take = null);
