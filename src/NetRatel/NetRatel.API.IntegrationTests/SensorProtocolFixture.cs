using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

internal sealed class SensorProtocolFixture : IAsyncDisposable
{
    public const string QueryHost = "status.example.test";
    public readonly IPAddress Address = LocalAddress();
    public string Network => $"{Address}/32";
    public SensorTarget Target { get; private set; } = null!;
    public bool ReceivedRequest => Volatile.Read(ref _requests) != 0 || _tcp?.Pending() == true;

    private readonly CancellationTokenSource _lifetime = new();
    private WebApplication? _listener;
    private UdpClient? _dns;
    private TcpListener? _tcp;
    private Task? _dnsLoop;
    private X509Certificate2? _root, _certificate;
    private X509Store? _trust;
    private int _requests;

    public async Task StartAsync(SensorProtocol protocol, CancellationToken ct, bool trustCertificate = true)
    {
        switch (protocol)
        {
            case SensorProtocol.Dns:
                _dns = new(new IPEndPoint(Address, 53));
                _dnsLoop = RespondToQueriesAsync(_dns, _lifetime.Token);
                Target = new DnsSensorTarget(QueryHost, SensorDnsRecordType.A) { Resolver = Address.ToString() };
                break;
            case SensorProtocol.Icmp:
                Target = new IcmpSensorTarget(Address.ToString());
                break;
            case SensorProtocol.Tcp:
                _tcp = new(Address, 0);
                _tcp.Start();
                Target = new TcpSensorTarget(Address.ToString(), ((IPEndPoint)_tcp.LocalEndpoint).Port);
                break;
            default:
                await StartWebListenerAsync(protocol, trustCertificate, ct);
                break;
        }
    }

    private async Task StartWebListenerAsync(SensorProtocol protocol, bool trustCertificate, CancellationToken ct)
    {
        var tls = protocol is SensorProtocol.Https or SensorProtocol.Tls;
        if (tls) CreateCertificate(trustCertificate);
        var endpoint = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        endpoint.WebHost.ConfigureKestrel(server => server.Listen(Address, 0, listener =>
        {
            if (_certificate is { } certificate) listener.UseHttps(certificate);
        }));
        _listener = endpoint.Build();
        _listener.MapGet("/health", () =>
        {
            Interlocked.Increment(ref _requests);
            return "ready";
        });
        await _listener.StartAsync(ct);
        var uri = new Uri(_listener.Urls.Single());
        Target = protocol == SensorProtocol.Tls
            ? new TlsSensorTarget(uri.Host, uri.Port)
            : new HttpSensorTarget(new Uri(uri, "/health").AbsoluteUri);
    }

    private void CreateCertificate(bool trusted)
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rootRequest = new CertificateRequest("CN=NetRatel disposable sensor fixture", rootKey, HashAlgorithmName.SHA256);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        _root = rootRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(2));
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var leafRequest = new CertificateRequest("CN=NetRatel sensor listener", leafKey, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(Address);
        leafRequest.CertificateExtensions.Add(names.Build());
        using var leaf = leafRequest.Create(_root, now.AddHours(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
        _certificate = leaf.CopyWithPrivateKey(leafKey);
        if (!trusted) return;
        _trust = new(StoreName.Root, StoreLocation.CurrentUser);
        _trust.Open(OpenFlags.ReadWrite);
        using var publicRoot = X509CertificateLoader.LoadCertificate(_root.RawData);
        _trust.Add(publicRoot);
    }

    private async Task RespondToQueriesAsync(UdpClient socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var request = await socket.ReceiveAsync(ct);
            var query = request.Buffer;
            var questionEnd = EndOfQuestion(query);
            if (questionEnd == 0) continue;
            Interlocked.Increment(ref _requests);
            // One A answer using the original question name and transaction ID.
            var response = new byte[questionEnd + 16];
            query.AsSpan(0, questionEnd).CopyTo(response);
            response[2] = 0x81;
            response[3] = 0x80;
            response[7] = 1;
            response[10] = response[11] = 0;
            byte[] answer = [0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 192, 0, 2, 4];
            answer.CopyTo(response, questionEnd);
            await socket.SendAsync(response, request.RemoteEndPoint, ct);
        }
    }

    private static int EndOfQuestion(byte[] query)
    {
        if (query.Length < 17 || BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(4)) != 1) return 0;
        var cursor = 12;
        while (cursor < query.Length && query[cursor] is > 0 and <= 63) cursor += query[cursor] + 1;
        return cursor + 5 <= query.Length && query[cursor] == 0 &&
            BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(cursor + 1)) == 1 ? cursor + 5 : 0;
    }

    private static IPAddress LocalAddress()
    {
        var allowed = SensorAddressPolicy.FromConfiguration(["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"], [], []);
        return NetworkInterface.GetAllNetworkInterfaces().SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address).First(address => address.AddressFamily == AddressFamily.InterNetwork &&
                SensorAddressPolicy.IsPrivateAddress(address) && allowed.AllowsAddress(address));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _lifetime.CancelAsync();
            if (_dnsLoop is not null) await _dnsLoop;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        finally
        {
            _dns?.Dispose();
            _tcp?.Stop();
            if (_listener is not null) await _listener.DisposeAsync();
            if (_root is not null && _trust is not null) _trust.Remove(_root);
            _trust?.Dispose();
            _certificate?.Dispose();
            _root?.Dispose();
            _lifetime.Dispose();
        }
    }
}
