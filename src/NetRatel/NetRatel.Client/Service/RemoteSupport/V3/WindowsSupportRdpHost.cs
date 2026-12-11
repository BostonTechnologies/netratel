using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;
using HostStatus = NetRatel.Shared.Contracts.RemoteSupport.RemoteSupportV3ManagedSignInHostStatus;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal static class WindowsSupportRdpHost
{
    private const string VersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string TerminalServerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string ListenerKey = TerminalServerKey + @"\WinStations\RDP-Tcp";

    [SupportedOSPlatform("windows")]
    public static string Probe()
    {
        try
        {
            using var version = Registry.LocalMachine.OpenSubKey(VersionKey);
            using var policy = Registry.LocalMachine.OpenSubKey(PolicyKey);
            using var service = Registry.LocalMachine.OpenSubKey(TerminalServerKey);
            using var listener = Registry.LocalMachine.OpenSubKey(ListenerKey);
            var configuredPort = listener?.GetValue("PortNumber") is int port ? port : 0;
            return Evaluate(version?.GetValue("InstallationType") as string, version?.GetValue("EditionID") as string,
                Environment.OSVersion.Version, (policy?.GetValue("fDenyTSConnections") ?? service?.GetValue("fDenyTSConnections")) is 0,
                (policy?.GetValue("UserAuthentication") ?? listener?.GetValue("UserAuthentication")) is 1,
                configuredPort, IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint =>
                    endpoint.Port == configuredPort && (endpoint.Address.Equals(IPAddress.Loopback) || endpoint.Address.Equals(IPAddress.Any))));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or NetworkInformationException)
        {
            return HostStatus.ConfigurationUnavailable;
        }
    }

    internal static string Evaluate(string? installation, string? edition, Version version,
        bool enabled, bool nla, int port, bool listening)
    {
        if (version.Major < 10 || version.Build < 17763 || installation is not ("Server" or "Client"))
            return HostStatus.UnsupportedInstallation;
        if (installation == "Client" && edition is not ("Professional" or "ProfessionalN" or "ProfessionalWorkstation" or
            "ProfessionalWorkstationN" or "ProfessionalEducation" or "ProfessionalEducationN" or "Enterprise" or
            "EnterpriseN" or "EnterpriseS" or "EnterpriseSN" or "Education" or "EducationN"))
            return HostStatus.UnsupportedEdition;
        return (enabled, nla, port, listening) switch
        {
            (false, _, _, _) => HostStatus.RemoteDesktopDisabled,
            (_, false, _, _) => HostStatus.NlaRequired,
            (_, _, not 3389, _) => HostStatus.UnsupportedPort,
            (_, _, _, false) => HostStatus.ListenerUnavailable,
            _ => HostStatus.Configured
        };
    }
}
