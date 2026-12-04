using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal static class RemoteSupportV3Host
{
    internal const string HelperCommand = "--remote-support-v3-helper";
    internal const string PackageProbeCommand = "--check-remote-support-v3-package";
    internal const string LogonProbeCommand = "--check-remote-support-v3-logon";

    public static string CheckPackage() =>
        OperatingSystem.IsWindows() ? CheckWindowsPackage() : RemoteSupportV3Readiness.UnsupportedOs;

    public static bool CheckLogon() => OperatingSystem.IsWindows() && CheckWindowsLogon();

    [SupportedOSPlatform("windows")]
    private static bool CheckWindowsLogon()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return WindowsSupportTarget.ReadLogon(identity.AccessToken) is not null;
    }

    [SupportedOSPlatform("windows")]
    private static string CheckWindowsPackage()
    {
        using var image = WindowsSupportPackage.OpenVerified(Environment.ProcessPath, out var readiness);
        return readiness;
    }

    public static Task<int> RunHelperAsync(string name, CancellationToken token) => OperatingSystem.IsWindows()
        ? WindowsSupportViewHelper.RunAsync(name, token)
        : Task.FromResult(2);

    public static (GatewayPresenceExtension? Gateway, string Readiness) CreateExtension(GatewayClientOptions options,
        bool serviceMode, Action<string> log)
    {
        if (!OperatingSystem.IsWindows()) return (null, RemoteSupportV3Readiness.UnsupportedOs);

        var result = CreateWindowsExtension(options, serviceMode, log);
        log($"Remote Support V3 readiness={result.Readiness}.");
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static (GatewayPresenceExtension? Gateway, string Readiness) CreateWindowsExtension(
        GatewayClientOptions options, bool serviceMode, Action<string> log)
    {
        if (GetWindowsInstallationBlocker() is { } blocker) return (null, blocker);

        using var identity = WindowsIdentity.GetCurrent();
        if (!serviceMode || !identity.IsSystem ||
            RemoteSupportV3Protocol.ParseHttpsOrigin(options.Endpoint) is not { } endpoint)
            return (null, RemoteSupportV3Readiness.InvalidClientConfiguration);

        var executable = Environment.ProcessPath;
        using var image = WindowsSupportPackage.OpenVerified(executable, out var readiness);
        if (image is null) return (null, readiness);
        if (!WindowsSupportPackage.AllowDesktopExecution(image))
            return (null, RemoteSupportV3Readiness.UnsafeInstall);

        var client = new RemoteSupportV3Client(endpoint, executable!, log);
        return (new(RemoteSupportV3Protocol.ViewCapability, client.RunForPresenceSessionAsync), readiness);
    }

    [SupportedOSPlatform("windows")]
    private static string? GetWindowsInstallationBlocker()
    {
        try
        {
            using var version = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return version?.GetValue("InstallationType") switch
            {
                "Client" or "Server" => null,
                string { Length: > 0 } => RemoteSupportV3Readiness.UnsupportedWindowsInstallation,
                _ => RemoteSupportV3Readiness.InvalidClientConfiguration
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return RemoteSupportV3Readiness.InvalidClientConfiguration;
        }
    }

}
