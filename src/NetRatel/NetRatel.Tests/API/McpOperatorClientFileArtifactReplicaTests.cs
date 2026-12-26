using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetRatel.API.Gateway;
using NetRatel.Application.Operations;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.FileSystem;
using Xunit;
using Yarp.ReverseProxy.Forwarder;

namespace NetRatel.Tests.API;

public sealed partial class McpOperatorClientFileEndpointTests
{
    [Fact]
    public async Task ArtifactCollectionFencesOwnerAndReplaysAcrossOwnerLoss()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = ECDsa.Create();
        using var certificate = new CertificateRequest("CN=artifact-peer", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var peer = new GatewayCapabilityReadRouterTests.PeerTransport(certificate);
        var target = new ClientKey(7, Guid.NewGuid());
        var a = Guid.NewGuid(); var ai = Guid.NewGuid(); var b = Guid.NewGuid(); var bi = Guid.NewGuid();
        var original = new GatewayCapabilityLease(new OwnerKey(target, Guid.NewGuid(), 53), GatewayCapability.File,
            b, bi, Guid.NewGuid(), 10);
        GatewayCapabilityLease? current = original;
        var actor = "operator-1";
        var artifacts = new TestArtifactStore();
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var confirmations = new McpOperatorConfirmationService(db);
        var fence = new FileTestFence(() => current);
        GatewayCapabilityRouter Router(IServiceProvider services, Guid id, Guid instance, bool ingress) => new(
            id, instance, GatewayCapabilityReadRouterTests.PrivatePort,
            ingress ? new Dictionary<Guid, (Uri, HttpMessageInvoker)> { [b] = (new Uri("https://peer.test"), new HttpMessageInvoker(peer, false)) }
                : new Dictionary<Guid, (Uri, HttpMessageInvoker)>(),
            (client, capability, _) => Task.FromResult<GatewayCapabilityLease?>(client == target && capability == GatewayCapability.File ? current : null),
            services.GetRequiredService<IHttpForwarder>(), services.GetRequiredService<ILogger<GatewayCapabilityRouter>>());
        using var ingress = await BuildAppAsync(target.AgentId, true, confirmations: confirmations,
            configureDelegation: d => d with { Identity = d.Identity with { Subject = actor } },
            routerFactory: s => Router(s, a, ai, true), enqueueFence: fence, sharedArtifacts: artifacts);
        using var owner = await BuildAppAsync(target.AgentId, true, confirmations: confirmations,
            configureDelegation: d => d with { Identity = d.Identity with { Subject = actor } },
            routerFactory: s => Router(s, b, bi, false), enqueueFence: fence, sharedArtifacts: artifacts);
        peer.Connect(owner.GetTestServer());
        using var client = AuthorizedClient(ingress);
        var ingressFiles = ingress.Services.GetRequiredService<TestFileRegistry>();
        var ownerFiles = owner.Services.GetRequiredService<TestFileRegistry>();
        GatewayFileGatewayAvailability? Availability(Guid replica) => current is { } lease && lease.ReplicaId == replica
            ? new GatewayFileGatewayAvailability(lease.Owner.ConnectionId, (ulong)lease.Owner.Epoch,
                ["file-policy-roots-v1", FileGatewaySecurityCapabilities.ProtectedPaths], DateTimeOffset.UtcNow)
                { RegistrationId = lease.RegistrationId } : null;
        ingressFiles.Availability = () => Availability(a);
        ownerFiles.Availability = () => Availability(b);
        var root = $"/api/v2/mcp/operator/agents/7/{target.AgentId:D}/files/artifacts/collect";
        const string path = "/var/log/agent.log";
        async Task<(string Token, string Key)> Preview()
        {
            using var response = await client.PostAsJsonAsync(root + "/preview", new { path }, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;
            return (body["planToken"]!.GetValue<string>(), body["idempotencyKey"]!.GetValue<string>());
        }
        Task<HttpResponseMessage> Confirm((string Token, string Key) plan) =>
            client.PostAsJsonAsync(root + "/confirm", new { path, planToken = plan.Token, idempotencyKey = plan.Key }, ct);

        var stalePlan = await Preview();
        Assert.Equal(1, peer.Sends);
        current = original with { ReplicaId = a, InstanceId = ai, RegistrationId = Guid.NewGuid(), Generation = 11 };
        using var stale = await Confirm(stalePlan);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("confirmation_plan_stale", await stale.Content.ReadAsStringAsync(ct));
        Assert.Empty(ownerFiles.ReadRegistrations);
        Assert.Empty(ingressFiles.ReadRegistrations);

        current = original with { RegistrationId = Guid.NewGuid(), Generation = 12 };
        var plan = await Preview();
        actor = "operator-2";
        using var wrongActor = await Confirm(plan);
        Assert.Contains(wrongActor.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.Conflict });
        Assert.Empty(ownerFiles.ReadRegistrations);
        actor = "operator-1";
        using var accepted = await Confirm(plan);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var artifactId = JsonNode.Parse(await accepted.Content.ReadAsStringAsync(ct))!["artifactId"]!.GetValue<Guid>();
        Assert.Equal(current!.RegistrationId, Assert.Single(ownerFiles.ReadRegistrations));
        Assert.Empty(ingressFiles.ReadRegistrations);
        // Model a persisted artifact whose confirmation completion was lost.
        var receipt = await db.McpOperatorIdempotencyRecords.SingleAsync(record => record.Id == artifacts.Artifacts.Single().IdempotencyId, ct);
        receipt.Outcome = McpOperatorIdempotencyOutcome.Pending;
        receipt.ResultReference = null;
        receipt.CompletedAtUtc = null;
        await db.SaveChangesAsync(ct);
        current = null;
        ingress.Services.GetRequiredService<TestAdmission>().ReadRootsOverride = ["/different"];
        using var denied = await Confirm(plan);
        Assert.Contains(denied.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.Conflict });
        Assert.Equal(McpOperatorIdempotencyOutcome.Pending, receipt.Outcome);
        ingress.Services.GetRequiredService<TestAdmission>().ReadRootsOverride = null;
        using var replay = await Confirm(plan);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = JsonNode.Parse(await replay.Content.ReadAsStringAsync(ct))!;
        Assert.Equal(artifactId, replayBody["artifactId"]!.GetValue<Guid>());
        Assert.True(replayBody["replayed"]!.GetValue<bool>());
        Assert.Single(ownerFiles.ReadRegistrations);
        await db.Entry(receipt).ReloadAsync(ct);
        Assert.Equal(McpOperatorIdempotencyOutcome.Succeeded, receipt.Outcome);
        Assert.Equal(artifactId.ToString("D"), receipt.ResultReference);
    }
}
