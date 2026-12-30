using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace NetRatel.API.Endpoints;

internal sealed class IngressReadinessProbe(int port, IReadOnlySet<IPAddress> proxyAddresses)
{
    internal const string Path = "/internal/ingress/ready";

    public static IngressReadinessProbe? Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("IngressReadiness");
        var configuredPort = section.GetValue<int>("Port");
        if (configuredPort == 0) return null;
        if (configuredPort is < 1 or > 65535)
            throw new InvalidOperationException("IngressReadiness:Port must be a valid TCP port.");

        var peers = new HashSet<IPAddress>();
        foreach (var entry in section.GetSection("ProxyAddresses").GetChildren())
        {
            if (!IPAddress.TryParse(entry.Value, out var address))
                throw new InvalidOperationException("IngressReadiness:ProxyAddresses must contain literal proxy IP addresses.");
            address = Normalize(address);
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
                throw new InvalidOperationException("IngressReadiness:ProxyAddresses must contain specific proxy IP addresses.");
            peers.Add(address);
        }

        if (peers.Count == 0)
            throw new InvalidOperationException("IngressReadiness:ProxyAddresses is required when the probe is enabled.");
        return new(configuredPort, peers);
    }

    public void Listen(KestrelServerOptions server, int httpPort, int grpcPort, int? relayPort)
    {
        if (port == httpPort || port == grpcPort || port == relayPort)
            throw new InvalidOperationException("The ingress readiness port must be separate from the API, gRPC and replica relay ports.");
        server.ListenAnyIP(port, listener => listener.Protocols = HttpProtocols.Http1);
    }

    public void Use(IApplicationBuilder app, Func<bool> isReady)
    {
        // Branch before forwarded headers so only the actual transport peer can call the probe.
        app.MapWhen(context => context.Connection.LocalPort == port, branch => branch.Run(context =>
        {
            if (context.Request.Path != Path || !HttpMethods.IsGet(context.Request.Method) ||
                context.Connection.RemoteIpAddress is not { } peer || !proxyAddresses.Contains(Normalize(peer)))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = isReady() ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        }));
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
