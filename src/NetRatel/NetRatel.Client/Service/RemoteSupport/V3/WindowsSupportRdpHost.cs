using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;
using HostStatus = NetRatel.Shared.Contracts.RemoteSupport.RemoteSupportV3ManagedSignInHostStatus;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal static class WindowsSupportRdpHost
{
    // GetProductInfo PRODUCT_ENTERPRISE_S_EVALUATION (Windows Enterprise LTSC Evaluation).
    private const uint EnterpriseSEvaluation = 0x81;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetProductInfo(uint major, uint minor, uint servicePackMajor, uint servicePackMinor, out uint product);

    private const string VersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string TerminalServerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string ListenerKey = TerminalServerKey + @"\WinStations\RDP-Tcp";

    [SupportedOSPlatform("windows")]
    internal static bool RecordingAllowed()
    {
        try
        {
            using var policy = Registry.LocalMachine.OpenSubKey(PolicyKey);
            using var listener = Registry.LocalMachine.OpenSubKey(ListenerKey);
            // Unknown domain or per-user policy is still enforced by Windows at AUDIN open.
            return policy?.GetValue("fDisableAudioCapture") is null or 0 &&
                listener?.GetValue("fDisableAudioCapture") is null or 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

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
            var edition = version?.GetValue("EditionID") as string;
            uint product = 0;
            if (edition == "EnterpriseSEval" && !GetProductInfo(10, 0, 0, 0, out product))
                return HostStatus.ConfigurationUnavailable;
            return Evaluate(version?.GetValue("InstallationType") as string, edition,
                Environment.OSVersion.Version, (policy?.GetValue("fDenyTSConnections") ?? service?.GetValue("fDenyTSConnections")) is 0,
                (policy?.GetValue("UserAuthentication") ?? listener?.GetValue("UserAuthentication")) is 1,
                configuredPort, IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint =>
                    endpoint.Port == configuredPort && (endpoint.Address.Equals(IPAddress.Loopback) || endpoint.Address.Equals(IPAddress.Any))), product);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or NetworkInformationException)
        {
            return HostStatus.ConfigurationUnavailable;
        }
    }

    // The authenticated device supplies the binding for the local listener.
    // Never learn a pin from a remote TLS handshake or a browser request.
    [SupportedOSPlatform("windows")]
    internal static string? ListenerPin()
    {
        try
        {
            using var listener = Registry.LocalMachine.OpenSubKey(ListenerKey);
            var binding = listener?.GetValue("SSLCertificateSHA1Hash") as byte[];
            using var store = new X509Store(binding is null ? "Remote Desktop" : "My", StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var now = DateTime.UtcNow;
            var certificates = store.Certificates;
            try
            {
                var matches = certificates.Cast<X509Certificate2>().Where(c => c.HasPrivateKey &&
                    c.NotBefore.ToUniversalTime() <= now && c.NotAfter.ToUniversalTime() > now &&
                    (binding is null || Convert.ToHexString(binding).Equals(c.Thumbprint, StringComparison.OrdinalIgnoreCase)))
                    .Take(2).ToArray();
                return matches.Length == 1 ? matches[0].GetCertHashString(HashAlgorithmName.SHA256) : null;
            }
            finally { foreach (var certificate in certificates) certificate.Dispose(); }
        }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    internal static string Evaluate(string? installation, string? edition, Version version,
        bool enabled, bool nla, int port, bool listening, uint product = 0)
    {
        if (version.Major < 10 || version.Build < 17763 || installation is not ("Server" or "Client"))
            return HostStatus.UnsupportedInstallation;
        if (installation == "Client" && !(edition == "EnterpriseSEval" && product == EnterpriseSEvaluation) &&
            edition is not ("Professional" or "ProfessionalN" or "ProfessionalWorkstation" or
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

// A stalled or inaccessible certificate store disables Windows sign-in only.
// The single control loop owns this probe and reuses a pending read across retries.
internal sealed class WindowsListenerCertificateProbe(Func<string?> read, Action<string> log)
{
    private Task<string?>? _pending;

    internal async Task<string> ReadAsync(CancellationToken ct)
    {
        _pending ??= Task.Run(read);
        try
        {
            var result = await _pending.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            _pending = null;
            return result ?? "";
        }
        catch (Exception failure) when (!ct.IsCancellationRequested && failure is not OutOfMemoryException)
        {
            if (_pending?.IsCompleted == true) _pending = null;
            log($"Warning: Remote Support RDP certificate unavailable ({failure.GetType().Name}).");
            return "";
        }
    }
}
