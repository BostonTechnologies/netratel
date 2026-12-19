namespace NetRatel.Shared.Contracts.RemoteSupport;

public enum RemoteSupportAccessMode : short
{
    Disabled,
    ViewOnly,
    AttendedControl,
    SelectedDevicesOnly,
    AllDevicesViewOnly,
    AllDevicesAttendedControl
}

public sealed record RemoteSupportSettings(
    RemoteSupportAccessMode TenantMode, bool HttpsConfigured, bool TopologySupported,
    IReadOnlyList<RemoteSupportDeviceSettings> Devices)
{
    public RemoteSupportExtensionSettings? Extensions { get; init; }
    public RemoteSupportExtensionSettings ExtensionDefaults { get; init; } = new();
    public bool ManagedVerificationRequired { get; init; }
    public bool LocalReauthentication { get; init; }
    public ManagedAccessPolicy ManagedAccess { get; init; } = new();
    public Dictionary<Guid, string> AvailableGroups { get; init; } = [];
    public long TenantVersion { get; init; }
    public IReadOnlyList<Guid> SelectedAgentIds { get; init; } = [];
    public RemoteSupportAccessMode SelectedAccess { get; init; } = RemoteSupportAccessMode.ViewOnly;
    public RemoteSupportSessionLimits SessionLimits { get; init; } = RemoteSupportSessionLimits.Default;
}

public sealed record RemoteSupportDeviceSettings(
    Guid AgentId, string Name, RemoteSupportAccessMode? Mode, RemoteSupportAccessMode EffectiveMode);

public sealed record UpdateRemoteSupportSettings(
    Guid? AgentId, RemoteSupportAccessMode? Mode, RemoteSupportAccessMode? ExpectedMode)
{
    public RemoteSupportExtensionSettings? Extensions { get; init; }
    public ManagedAccessPolicy? ManagedAccess { get; init; }
    public RemoteSupportDeviceSelection? Selection { get; init; }
    public RemoteSupportSessionLimits? SessionLimits { get; init; }
    public long? ExpectedTenantVersion { get; init; }
}

/// <summary>Each null override follows the corresponding server default, which is off unless configured.</summary>
public sealed record RemoteSupportExtensionSettings
{
    public bool? AttendedPaste { get; init; }
    public bool? AttendedVoice { get; init; }
    public bool? ManagedDesktopPaste { get; init; }
    public bool? WindowsPaste { get; init; }
    public bool? WindowsMicrophone { get; init; }

    public bool ManagedSettingsDifferFrom(RemoteSupportExtensionSettings other) =>
        ManagedDesktopPaste != other.ManagedDesktopPaste || WindowsPaste != other.WindowsPaste ||
        WindowsMicrophone != other.WindowsMicrophone;
}

public sealed record RemoteSupportDeviceSelection(
    RemoteSupportAccessMode Access, IReadOnlyList<Guid> AgentIds, long ExpectedTenantVersion);

public sealed record RemoteSupportSessionLimits(int MaximumSessionMinutes, int ConsentTimeoutSeconds)
{
    public static readonly RemoteSupportSessionLimits Default = new(30, 120);

    public bool IsValid() => MaximumSessionMinutes is >= 1 and <= 30 &&
        ConsentTimeoutSeconds >= 10 && ConsentTimeoutSeconds <= MaximumSessionMinutes * 60;
}

public sealed record ManagedAccessPolicy
{
    public bool Enabled { get; init; }
    public bool RequireSavedCredential { get; init; }
    public bool AllDevices { get; init; }
    public Guid[] Groups { get; init; } = [];
    public string[] Tags { get; init; } = [];
    public Guid[] Include { get; init; } = [];
    public Guid[] Exclude { get; init; } = [];

    public bool Valid() => Groups is { Length: <= 500 } && Include is { Length: <= 5000 } &&
        Exclude is { Length: <= 5000 } && Tags is { Length: <= 100 } &&
        !Groups.Contains(Guid.Empty) && !Include.Contains(Guid.Empty) && !Exclude.Contains(Guid.Empty) &&
        !Include.Intersect(Exclude).Any() &&
        Tags.All(t => RemoteSupportV3Protocol.ValidText(t, 128) && t.Trim() == t);

    public bool Allows(Guid client, IEnumerable<string> tags, IEnumerable<Guid> groups) =>
        Enabled && Valid() && !Exclude.Contains(client) && (AllDevices || Include.Contains(client) ||
            Groups.Intersect(groups).Any() || Tags.Intersect(tags, StringComparer.OrdinalIgnoreCase).Any());

    public static ManagedAccessPolicy Read(string? json)
    {
        if (json is null) return new();
        try
        {
            var policy = System.Text.Json.JsonSerializer.Deserialize<ManagedAccessPolicy>(json);
            return policy?.Valid() == true ? policy : new();
        }
        catch (System.Text.Json.JsonException) { return new(); }
    }
}
