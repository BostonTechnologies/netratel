using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Gateway;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using Xunit;
using Yarp.ReverseProxy.Forwarder;

namespace NetRatel.Tests.API;

public sealed partial class McpOperatorClientObservabilityEndpointTests
{
    [Fact]
    public async Task LogSources_ForwardToExactOwnerAndDenyBeforeForwarding()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = ECDsa.Create();
        using var certificate = new CertificateRequest("CN=log-test-peer", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var peer = new GatewayCapabilityReadRouterTests.PeerTransport(certificate);
        var target = new ClientKey(7, Guid.NewGuid());
        var a = Guid.NewGuid();
        var aInstance = Guid.NewGuid();
        var b = Guid.NewGuid();
        var bInstance = Guid.NewGuid();
        var registry = new AgentLogGatewaySessionRegistry();
        var connection = Guid.NewGuid();
        var hello = new AgentLogHello
        {
            Sources = { new LogSourceDescriptor { SourceId = "owner-runtime", Kind = "runtime", DisplayName = "Runtime", Platform = "windows", Available = true } }
        };
        using var registration = registry.Register(target, connection, 53, hello);
        GatewayCapabilityLease? lease = new(new OwnerKey(target, connection, 53), GatewayCapability.Log,
            b, bInstance, registration.RegistrationId, 10);
        GatewayCapabilityRouter Router(IServiceProvider services, Guid id, Guid instance, bool ingress) => new(
            id, instance, GatewayCapabilityReadRouterTests.PrivatePort,
            ingress ? new Dictionary<Guid, (Uri, HttpMessageInvoker)> { [b] = (new Uri("https://peer.test"), new HttpMessageInvoker(peer, false)) }
                : new Dictionary<Guid, (Uri, HttpMessageInvoker)>(),
            (client, capability, _) => Task.FromResult(client == target && capability == GatewayCapability.Log ? lease : null),
            services.GetRequiredService<IHttpForwarder>(), services.GetRequiredService<ILogger<GatewayCapabilityRouter>>());
        using var ingress = await BuildAppAsync(target.AgentId, true, routerFactory: s => Router(s, a, aInstance, true));
        using var owner = await BuildAppAsync(target.AgentId, true, routerFactory: s => Router(s, b, bInstance, false), logRegistry: registry);
        peer.Connect(owner.GetTestServer());
        using var client = AuthorizedClient(ingress);
        var path = $"/api/v2/mcp/operator/agents/7/{target.AgentId:D}/logs/sources";
        using var response = await client.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("owner-runtime", await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(1, peer.Sends);
        Assert.Empty(ingress.Services.GetRequiredService<TestAdmission>().Accepted);
        Assert.Single(owner.Services.GetRequiredService<TestAdmission>().Accepted);

        using var deniedIngress = await BuildAppAsync(target.AgentId, false, routerFactory: s => Router(s, a, aInstance, true));
        using var deniedClient = AuthorizedClient(deniedIngress);
        using var denied = await deniedClient.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(1, peer.Sends);
        Assert.Single(owner.Services.GetRequiredService<TestAdmission>().Accepted);

        using var replacement = registry.Register(target, connection, 53, hello);
        using var stale = await client.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);
        Assert.DoesNotContain("owner-runtime", await stale.Content.ReadAsStringAsync(ct));
        Assert.Equal(2, peer.Sends);
    }
}
