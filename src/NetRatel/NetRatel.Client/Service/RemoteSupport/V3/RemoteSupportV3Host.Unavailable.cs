using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using NetRatel.Client.Service.Gateway;

namespace NetRatel.Client.Service.RemoteSupport.V3;

// Non-Windows distributions exclude the capture helper and its stream dependencies.
internal static class RemoteSupportV3Host
{
    internal const string HelperCommand = "--remote-support-v3-helper";

    public static Task<int> RunHelperAsync(string name, CancellationToken token) => Task.FromResult(2);

    public static GatewayPresenceExtension? CreateExtension(GatewayClientOptions options, IConfiguration configuration,
        bool serviceMode, bool legacyMode, Action<string> log) => null;
}
