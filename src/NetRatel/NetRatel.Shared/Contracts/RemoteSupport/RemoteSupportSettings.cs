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
}

public sealed record RemoteSupportDeviceSettings(
    Guid AgentId, string Name, RemoteSupportAccessMode? Mode, RemoteSupportAccessMode EffectiveMode);

public sealed record UpdateRemoteSupportSettings(
    Guid? AgentId, RemoteSupportAccessMode? Mode, RemoteSupportAccessMode? ExpectedMode)
{
    public RemoteSupportDeviceSelection? Selection { get; init; }
}

public sealed record RemoteSupportDeviceSelection(
    RemoteSupportAccessMode Access, IReadOnlyList<Guid> AgentIds, long ExpectedTenantVersion);
