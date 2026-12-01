using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using NetRatel.Client.Service.Gateway;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal static class RemoteSupportV3Host
{
    internal const string HelperCommand = "--remote-support-v3-helper";

    public static Task<int> RunHelperAsync(string name, CancellationToken token) => OperatingSystem.IsWindows()
        ? WindowsSupportViewHelper.RunAsync(name, token)
        : Task.FromResult(2);

    public static GatewayPresenceExtension? CreateExtension(GatewayClientOptions options, IConfiguration configuration,
        bool serviceMode, bool legacyMode, Action<string> log)
    {
        if (!OperatingSystem.IsWindows() || !serviceMode || legacyMode ||
            !configuration.GetValue<bool>("RemoteSupport:V3:Enabled"))
            return null;

        var client = RemoteSupportV3Client.Create(options.Endpoint, configuration["RemoteSupport:V3:PublisherCertificateSha256"], log);
        return client is null ? null : new("remote-support-v3-view", client.RunForPresenceSessionAsync);
    }
}
