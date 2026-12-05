using MudBlazor;
using NetRatel.Web.Components.Dialogs;
using NetRatel.Web.Models.Clients;

namespace NetRatel.Web.Services.RemoteSupport;

/// <summary>Operator entry point for Remote Support.</summary>
public static class RemoteSupportDialogLauncher
{
    public static DialogParameters<RemoteSupportV3Dialog> CreateParameters(ClientPresentationModel client) =>
        new()
        {
            { dialog => dialog.TenantId, client.TenantId },
            { dialog => dialog.AgentId, client.AgentId },
            { dialog => dialog.HostLabel, client.HostName },
            { dialog => dialog.TenantLabel, client.TenantName },
            { dialog => dialog.PlatformLabel, client.OperatingSystem == "Win32NT" ? "Windows" : client.OperatingSystem }
        };

    public static DialogOptions CreateOptions() => new()
    {
        MaxWidth = MaxWidth.Medium,
        NoHeader = true,
        FullWidth = true,
        CloseOnEscapeKey = false,
        BackdropClick = false
    };
}
