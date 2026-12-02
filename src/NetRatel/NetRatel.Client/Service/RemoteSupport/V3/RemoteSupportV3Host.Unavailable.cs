using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

// Non-Windows distributions exclude the capture helper and its stream dependencies.
internal static class RemoteSupportV3Host
{
    internal const string HelperCommand = "--remote-support-v3-helper";
    internal const string PackageProbeCommand = "--check-remote-support-v3-package";
    internal const string LogonProbeCommand = "--check-remote-support-v3-logon";

    public static string CheckPackage() => RemoteSupportV3Readiness.UnsupportedOs;
    public static bool CheckLogon() => false;

    public static Task<int> RunHelperAsync(string name, CancellationToken token) => Task.FromResult(2);

    public static (GatewayPresenceExtension? Gateway, string Readiness) CreateExtension(GatewayClientOptions options,
        IConfiguration configuration, bool serviceMode, bool legacyMode, Action<string> log) =>
        (null, RemoteSupportV3Readiness.UnsupportedOs);
}
