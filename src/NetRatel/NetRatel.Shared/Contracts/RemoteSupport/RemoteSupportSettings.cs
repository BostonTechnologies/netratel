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
    public RemoteSupportDeviceSelection? Selection { get; init; }
    public RemoteSupportSessionLimits? SessionLimits { get; init; }
    public long? ExpectedTenantVersion { get; init; }
}

public sealed record RemoteSupportDeviceSelection(
    RemoteSupportAccessMode Access, IReadOnlyList<Guid> AgentIds, long ExpectedTenantVersion);

public sealed record RemoteSupportSessionLimits(int MaximumSessionMinutes, int ConsentTimeoutSeconds)
{
    public static readonly RemoteSupportSessionLimits Default = new(30, 120);

    public bool IsValid() => MaximumSessionMinutes is >= 1 and <= 30 &&
        ConsentTimeoutSeconds >= 10 && ConsentTimeoutSeconds <= MaximumSessionMinutes * 60;
}
