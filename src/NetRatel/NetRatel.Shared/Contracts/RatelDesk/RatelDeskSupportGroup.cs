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
    IReadOnlyList<RatelDeskSupportGroup> Groups)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AdministrationUrl { get; init; }
}

public sealed record RatelDeskQueueReadiness(RatelDeskSupportGroupStatus Status, string Code, string? AdministrationUrl)
{
    public string Description => Status switch
    {
        RatelDeskSupportGroupStatus.Available when Code == "queue-configuration-required" => "Queue routing is available. Approve eligible support groups in RatelDesk to route to a named queue.",
        RatelDeskSupportGroupStatus.Available => "Named queue routing is available. The receiver returned an approved support group.",
        RatelDeskSupportGroupStatus.Unsupported => "This RatelDesk receiver does not advertise named queue routing.",
        RatelDeskSupportGroupStatus.Denied => "The receiver denied access to named queue routing. Check the saved connection.",
        RatelDeskSupportGroupStatus.StaleConnector => "The receiver binding changed. Review the current connection.",
        _ => "Named queue routing could not be checked. Run the connection test again."
    };
}

public sealed record RatelDeskSupportGroupQuery(long? Revision = null, string? Q = null, string? Id = null, int? Take = null);
