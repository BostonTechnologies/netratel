using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.API.Gateway;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using Xunit;
using Yarp.ReverseProxy.Forwarder;

namespace NetRatel.Tests.API;

public sealed class GatewayCapabilityReadRouterTests
{
    internal const int PrivatePort = 9444;
    private static readonly ClientKey Target = new(31, Guid.NewGuid());
    private static readonly string TargetPath = $"/clients/{Target.TenantId}/{Target.AgentId:D}";

    [Fact]
    public async Task Reads_reach_each_capability_owner_and_stale_or_untrusted_hops_do_not_dispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = ECDsa.Create();
        using var certificate = new CertificateRequest("CN=synthetic-peer", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var a = new Replica("A");
        var b = new Replica("B");
        var owner = new OwnerKey(Target, Guid.NewGuid(), 53);
        var terminal = new GatewayCapabilityLease(owner, GatewayCapability.Terminal, b.Id, b.Instance, Guid.NewGuid(), 2);
        var file = new GatewayCapabilityLease(owner, GatewayCapability.File, a.Id, a.Instance, Guid.NewGuid(), 3);
        var directory = new Dictionary<GatewayCapability, GatewayCapabilityLease>
        {
            [GatewayCapability.Terminal] = terminal,
            [GatewayCapability.File] = file
        };
        using var aToB = new PeerTransport(certificate);
        using var bToA = new PeerTransport(certificate);
        using var hostA = await StartReplicaAsync(a, b, aToB, directory, ct);
        using var hostB = await StartReplicaAsync(b, a, bToA, directory, ct);
        aToB.Connect(hostB.GetTestServer());
        bToA.Connect(hostA.GetTestServer());
        using var clientA = hostA.GetTestClient();
        using var clientB = hostB.GetTestClient();

        using var request = Authorized(GatewayCapability.Terminal);
        request.Headers.TryAddWithoutValidation(GatewayCapabilityReadRouter.FenceHeader, "spoofed-public-fence");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "untrusted.example");
        using var terminalResponse = await clientA.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.OK, terminalResponse.StatusCode);
        Assert.Equal($"B:{terminal.RegistrationId:D}", await terminalResponse.Content.ReadAsStringAsync(ct));
        Assert.Equal(1, aToB.Sends);
        Assert.Equal(1, b.Dispatches);
        Assert.Equal(0, a.Dispatches);
        Assert.False(aToB.ReceivedProxyHeader);

        using var fileRequest = Authorized(GatewayCapability.File);
        using var fileResponse = await clientB.SendAsync(fileRequest, ct);
        Assert.Equal(HttpStatusCode.OK, fileResponse.StatusCode);
        Assert.Equal($"A:{file.RegistrationId:D}", await fileResponse.Content.ReadAsStringAsync(ct));
        Assert.Equal(1, bToA.Sends);
        Assert.Equal(1, a.Dispatches);

        using var anonymous = await clientA.GetAsync(TargetPath + "/terminal", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var wrongTenant = Authorized(GatewayCapability.Terminal, $"/clients/{Target.TenantId + 1}/{Target.AgentId:D}");
        using var forbidden = await clientA.SendAsync(wrongTenant, ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(1, aToB.Sends);

        using var directPrivate = new HttpClient(hostB.GetTestServer().CreateHandler(http =>
            http.Connection.LocalPort = PrivatePort)) { BaseAddress = new Uri("https://peer.test") };
        using var forgedPeer = Authorized(GatewayCapability.Terminal);
        forgedPeer.Headers.TryAddWithoutValidation(GatewayCapabilityReadRouter.FenceHeader, GatewayCapabilityReadRouter.FormatFence(terminal));
        using var untrusted = await directPrivate.SendAsync(forgedPeer, ct);
        Assert.Equal(HttpStatusCode.NotFound, untrusted.StatusCode);
        Assert.Equal(1, b.Dispatches);

        aToB.BeforeSend = () => directory[GatewayCapability.Terminal] = terminal with
        {
            ReplicaId = a.Id, InstanceId = a.Instance, RegistrationId = Guid.NewGuid(), Generation = 4
        };
        using var stale = Authorized(GatewayCapability.Terminal);
        using var rejected = await clientA.SendAsync(stale, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.Equal(2, aToB.Sends);
        Assert.Equal(1, bToA.Sends);
        Assert.Equal(1, b.Dispatches);
        Assert.Equal(1, a.Dispatches);
    }

    private static HttpRequestMessage Authorized(GatewayCapability capability, string? prefix = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, (prefix ?? TargetPath) + "/" + capability.ToString().ToLowerInvariant());
        request.Headers.Authorization = new AuthenticationHeaderValue("Synthetic", "authorized-reader");
        return request;
    }

    private static async Task<IHost> StartReplicaAsync(Replica replica, Replica other, PeerTransport transport,
        Dictionary<GatewayCapability, GatewayCapabilityLease> owners, CancellationToken cancellationToken)
    {
        var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddAuthentication("Synthetic").AddScheme<AuthenticationSchemeOptions, SyntheticAuth>("Synthetic", _ => { });
                services.AddAuthorization();
                services.AddHttpForwarder();
                services.AddSingleton(sp => new GatewayCapabilityReadRouter(replica.Id, replica.Instance, PrivatePort,
                    new Dictionary<Guid, (Uri, HttpMessageInvoker)>
                    {
                        [other.Id] = (new Uri("https://peer.test"), new HttpMessageInvoker(transport, disposeHandler: false))
                    },
                    (client, capability, _) => Task.FromResult(client == Target ? owners.GetValueOrDefault(capability) : null),
                    sp.GetRequiredService<IHttpForwarder>(), sp.GetRequiredService<ILogger<GatewayCapabilityReadRouter>>()));
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                var router = app.ApplicationServices.GetRequiredService<GatewayCapabilityReadRouter>();
                app.Use((http, next) => GatewayCapabilityReadRouter.Handles(http)
                    ? router.InvokeAsync(http, next)
                    : next(http));
                app.UseEndpoints(routes =>
                {
                    foreach (var capability in new[] { GatewayCapability.Terminal, GatewayCapability.File })
                    {
                        routes.MapGet("/clients/{tenantId:int}/{agentId:guid}/" + capability.ToString().ToLowerInvariant(),
                            async (int tenantId, Guid agentId, HttpContext http, CancellationToken ct) =>
                            {
                                if (new ClientKey(tenantId, agentId) != Target || http.User.Identity?.Name != "reader")
                                    return Results.Forbid();

                                var resolution = await router.ResolveAsync(http, Target, capability,
                                    () => Results.StatusCode(StatusCodes.Status503ServiceUnavailable), ct);
                                if (resolution.Response is { } response) return response;
                                replica.Dispatches++;
                                return Results.Text($"{replica.Name}:{resolution.RegistrationId:D}");
                            }).RequireAuthorization().WithMetadata(new GatewayCapabilityReadRoute(capability));
                    }
                });
            })).Build();
        await host.StartAsync(cancellationToken);
        return host;
    }

    private sealed class Replica(string name)
    {
        public string Name { get; } = name;
        public Guid Id { get; } = Guid.NewGuid();
        public Guid Instance { get; } = Guid.NewGuid();
        public int Dispatches { get; set; }
    }

    internal sealed class PeerTransport(X509Certificate2 certificate) : HttpMessageHandler
    {
        private HttpMessageInvoker? _receiver;
        public Action? BeforeSend { get; set; }
        public int Sends { get; private set; }
        public bool ReceivedProxyHeader { get; private set; }

        public void Connect(TestServer server) =>
            _receiver = new HttpMessageInvoker(server.CreateHandler(http =>
            {
                http.Connection.LocalPort = PrivatePort;
                http.Connection.ClientCertificate = certificate;
            }));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            ReceivedProxyHeader = request.Headers.Contains("X-Forwarded-Host");
            BeforeSend?.Invoke();
            return _receiver!.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _receiver?.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class SyntheticAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Request.Headers.Authorization == "Synthetic authorized-reader"
                ? AuthenticateResult.Success(new AuthenticationTicket(
                    new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "reader")], Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }
}
