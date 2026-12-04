namespace NetRatel.Shared.Contracts.RemoteSupport;

public enum RemoteSupportAccessMode : short
{
    Disabled,
    ViewOnly,
    AttendedControl,
    SelectedDevicesOnly
}

public sealed record RemoteSupportSettings(
    RemoteSupportAccessMode TenantMode, bool HttpsConfigured, bool TopologySupported,
    IReadOnlyList<RemoteSupportDeviceSettings> Devices);

public sealed record RemoteSupportDeviceSettings(
    Guid AgentId, string Name, RemoteSupportAccessMode? Mode, RemoteSupportAccessMode EffectiveMode);

public sealed record UpdateRemoteSupportSettings(
    Guid? AgentId, RemoteSupportAccessMode? Mode, RemoteSupportAccessMode? ExpectedMode);
