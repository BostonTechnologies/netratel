using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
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

    public static (GatewayPresenceExtension? Gateway, string Readiness) CreateExtension(GatewayClientOptions options, IConfiguration configuration,
        bool serviceMode, bool legacyMode, Action<string> log)
    {
        if (!OperatingSystem.IsWindows()) return (null, RemoteSupportV3Readiness.UnsupportedOs);

        var result = CreateWindowsExtension(options, configuration[ClientConfigurationLoader.RemoteSupportV3Enabled],
            serviceMode, legacyMode, log);
        log($"Remote Support V3 readiness={result.Readiness}.");
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static (GatewayPresenceExtension? Gateway, string Readiness) CreateWindowsExtension(
        GatewayClientOptions options, string? setting, bool serviceMode, bool legacyMode, Action<string> log)
    {
        var readiness = ReadConfiguration(setting);
        if (readiness != RemoteSupportV3Readiness.Ready) return (null, readiness);
        if (!HasInteractiveEdition()) return (null, RemoteSupportV3Readiness.UnsupportedOs);

        using var identity = WindowsIdentity.GetCurrent();
        if (!serviceMode || legacyMode || !identity.IsSystem ||
            RemoteSupportV3Protocol.ParseHttpsOrigin(options.Endpoint) is not { } endpoint)
            return (null, RemoteSupportV3Readiness.InvalidClientConfiguration);

        var executable = Environment.ProcessPath;
        using var image = WindowsSupportPackage.OpenVerified(executable, out readiness);
        if (image is null) return (null, readiness);
        if (!WindowsSupportPackage.AllowDesktopExecution(image))
            return (null, RemoteSupportV3Readiness.UnsafeInstall);

        var client = new RemoteSupportV3Client(endpoint, executable!, log);
        return (new(RemoteSupportV3Protocol.ViewCapability, client.RunForPresenceSessionAsync), readiness);
    }

    [SupportedOSPlatform("windows")]
    private static bool HasInteractiveEdition()
    {
        try
        {
            using var version = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return version?.GetValue("InstallationType") is "Client" or "Server";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    internal static string ReadConfiguration(string? value)
    {
        if (value is null) return RemoteSupportV3Readiness.ClientDisabled;
        if (!bool.TryParse(value, out var enabled)) return RemoteSupportV3Readiness.InvalidClientConfiguration;
        return enabled ? RemoteSupportV3Readiness.Ready : RemoteSupportV3Readiness.ClientDisabled;
    }
}
