using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed class RemoteSupportV3ReplicaPeers : IDisposable
{
    private readonly X509Certificate2 _certificate;
    private readonly IReadOnlyDictionary<Guid, Peer> _peers;

    private RemoteSupportV3ReplicaPeers(Guid replica, int port, X509Certificate2 certificate, IReadOnlyDictionary<Guid, Peer> peers)
    {
        Replica = replica;
        Port = port;
        _certificate = certificate;
        _peers = peers;
    }

    public Guid Replica { get; }
    public Guid Instance { get; } = Guid.NewGuid();
    public int Port { get; }

    public static RemoteSupportV3ReplicaPeers? Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("RemoteSupport:ReplicaRelay");
        if (!section.GetValue<bool>("Enabled")) return null;
        if (!Guid.TryParse(section["ReplicaId"], out var replica) || replica == Guid.Empty ||
            section.GetValue<int>("Port") is not (>= 1 and <= 65535))
            throw new InvalidOperationException("Remote Support replica relay requires a replica ID and a private port.");

        var port = section.GetValue<int>("Port");
        var peers = new Dictionary<Guid, Peer>();
        foreach (var entry in section.GetSection("Peers").GetChildren())
        {
            if (!Guid.TryParse(entry.Key, out var id) || id == Guid.Empty ||
                !Uri.TryCreate(entry["Address"], UriKind.Absolute, out var address) ||
                address.Scheme != Uri.UriSchemeHttps ||
                address.UserInfo.Length != 0 || address.PathAndQuery != "/" || address.Fragment.Length != 0 ||
                entry["CertificateSha256"] is not { Length: 64 } pin || !pin.All(Uri.IsHexDigit) ||
                !peers.TryAdd(id, new(address, pin.ToUpperInvariant())))
                throw new InvalidOperationException("Every Remote Support peer requires a fixed HTTPS address and SHA-256 certificate pin.");
        }
        if (peers.Count is < 2 or > 8 || !peers.TryGetValue(replica, out var local) || local.Address.Port != port ||
            peers.Values.Select(peer => peer.Pin).Distinct().Count() != peers.Count ||
            peers.Values.Select(peer => peer.Address).Distinct().Count() != peers.Count)
            throw new InvalidOperationException("Configure distinct private addresses and certificates for two to eight Remote Support replicas.");

        var path = section["CertificatePath"];
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("Remote Support replica relay requires a private TLS certificate.");
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, section["CertificatePassword"], X509KeyStorageFlags.EphemeralKeySet);
        if (certificate.HasPrivateKey && IsPinned(certificate, local.Pin))
            return new(replica, port, certificate, peers);
        certificate.Dispose();
        throw new InvalidOperationException("The Remote Support relay certificate does not match the local replica pin.");
    }

    public void Listen(KestrelServerOptions kestrel, int apiPort, int gatewayPort)
    {
        if (Port == apiPort || Port == gatewayPort)
            throw new InvalidOperationException("The Remote Support peer port must differ from both API ingress ports.");
        kestrel.ListenAnyIP(Port, endpoint =>
        {
            endpoint.Protocols = HttpProtocols.Http1AndHttp2;
            endpoint.UseHttps(https =>
            {
                https.ServerCertificate = _certificate;
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                https.ClientCertificateValidation = (cert, _, _) =>
                    _peers.Any(entry => entry.Key != Replica && IsPinned(cert, entry.Value.Pin));
            });
        });
    }

    public IReadOnlyDictionary<Guid, (Uri Address, HttpMessageInvoker Transport)> CreateTransports() =>
        _peers.Where(entry => entry.Key != Replica).ToDictionary(entry => entry.Key, entry =>
        {
            var peer = entry.Value;
            return (peer.Address, new HttpMessageInvoker(new SocketsHttpHandler
            {
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(3),
                SslOptions = new SslClientAuthenticationOptions
                {
                    ClientCertificates = new X509CertificateCollection { _certificate },
                    RemoteCertificateValidationCallback = (_, cert, _, _) => cert is X509Certificate2 verified && IsPinned(verified, peer.Pin)
                }
            }));
        });

    private static bool IsPinned(X509Certificate2 certificate, string pin) =>
        DateTime.UtcNow >= certificate.NotBefore.ToUniversalTime() &&
        DateTime.UtcNow < certificate.NotAfter.ToUniversalTime() &&
        certificate.GetCertHashString(HashAlgorithmName.SHA256) == pin;

    public void Dispose() => _certificate.Dispose();

    private sealed record Peer(Uri Address, string Pin);
}
