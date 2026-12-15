using System.Net;
using System.Net.Sockets;

namespace NetRatel.Infrastructure.SystemPairing.Network;

/// <summary>Validate every resolved address and connect directly to the approved IP; never follow a redirect or proxy.</summary>
public static class PairingSafeHttpMessageHandler
{
    public static readonly HttpRequestOptionsKey<bool> AllowPrivateHttpOption = new("NetRatel.Pairing.AllowPrivateHttp");

    public static SocketsHttpHandler Create(bool allowPrivateHttp = true, Func<bool>? currentAllowPrivateHttp = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            // Every operation needs a new checked socket. Reusing a formerly
            // approved private HTTPS connection would bypass opt-in removal.
            PooledConnectionLifetime = TimeSpan.Zero,
            PooledConnectionIdleTimeout = TimeSpan.Zero
        };
        handler.PlaintextStreamFilter = (context, _) =>
        {
            if (context.InitialRequestMessage.Options.TryGetValue(PairingTransport.NetworkStage, out var stage))
                stage("response-headers");
            return ValueTask.FromResult(context.PlaintextStream);
        };
        handler.ConnectCallback = (context, cancellationToken) => ConnectAsync(context, cancellationToken, allowPrivateHttp, currentAllowPrivateHttp);
        return handler;
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken, bool defaultAllowPrivateHttp, Func<bool>? currentAllowPrivateHttp)
    {
        var request = context.InitialRequestMessage;
        var requestUri = request.RequestUri ?? throw new HttpRequestException("The outbound integration request did not contain a URI.");
        var allowPrivateHttp = currentAllowPrivateHttp is not null ? currentAllowPrivateHttp() :
            defaultAllowPrivateHttp || request.Options.TryGetValue(AllowPrivateHttpOption, out var allowed) && allowed;
        request.Options.TryGetValue(PairingTransport.NetworkStage, out var stage);
        stage?.Invoke("dns");
        IReadOnlyList<IPAddress> addresses = IPAddress.TryParse(context.DnsEndPoint.Host, out var literal)
            ? [literal] : await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        if (currentAllowPrivateHttp is not null) allowPrivateHttp = currentAllowPrivateHttp();
        PairingEndpointPolicy.ValidateResolvedAddresses(requestUri, addresses, "Outbound integration endpoint", allowPrivateHttp);
        stage?.Invoke("connect");
        SocketException? lastConnectionError = null;
        foreach (var address in addresses)
        {
            if (currentAllowPrivateHttp is not null)
                PairingEndpointPolicy.ValidateResolvedAddresses(requestUri, addresses, "Outbound integration endpoint", currentAllowPrivateHttp());
            try
            {
                var stream = await OpenSocketAsync(address, context.DnsEndPoint.Port, cancellationToken);
                stage?.Invoke(requestUri.Scheme == "https" ? "tls" : "response-headers");
                return stream;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (SocketException exception) { lastConnectionError = exception; }
        }
        throw new HttpRequestException("The outbound integration endpoint could not be reached.", lastConnectionError);
    }

    private static async ValueTask<Stream> OpenSocketAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }
}
