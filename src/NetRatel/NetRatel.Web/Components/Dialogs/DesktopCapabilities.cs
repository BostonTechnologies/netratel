using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Web.Components.Dialogs;

public sealed record DesktopCapabilities(bool Rdp, bool DisplaySelection, bool Zoom, bool Immersive, bool Control, bool Reconnect)
{
    public bool AttendedCall { get; init; }
    public bool RedirectMicrophone => Rdp;

    public static DesktopCapabilities For(RemoteSupportV3AccessMode mode) => mode switch
    {
        RemoteSupportV3AccessMode.ManagedWindowsSignIn => new(true, false, false, false, false, true),
        RemoteSupportV3AccessMode.Attended => new(false, true, true, true, true, false) { AttendedCall = true },
        RemoteSupportV3AccessMode.ManagedDesktop => new(false, true, true, true, true, false),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}
