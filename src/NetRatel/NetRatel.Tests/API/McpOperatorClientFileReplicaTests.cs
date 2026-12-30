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
    public async Task ReviewedFileWriteRejectsReplacedRegistrationAndReplaysOneSuccessfulReceiptAcrossOwners()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = ECDsa.Create();
        using var certificate = new CertificateRequest("CN=file-test-peer", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var peer = new GatewayCapabilityReadRouterTests.PeerTransport(certificate);
        var target = new ClientKey(7, Guid.NewGuid());
        var a = Guid.NewGuid();
        var aInstance = Guid.NewGuid();
        var b = Guid.NewGuid();
        var bInstance = Guid.NewGuid();
        var original = new GatewayCapabilityLease(new OwnerKey(target, Guid.NewGuid(), 53), GatewayCapability.File,
            b, bInstance, Guid.NewGuid(), 10);
        GatewayCapabilityLease? current = original;
        var actor = "operator-1";
        var fence = new FileTestFence(() => current);
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var confirmations = new McpOperatorConfirmationService(db);
        GatewayCapabilityRouter Router(IServiceProvider services, Guid id, Guid instance, bool ingress) => new(
            id, instance, GatewayCapabilityReadRouterTests.PrivatePort,
            ingress ? new Dictionary<Guid, (Uri, HttpMessageInvoker)> { [b] = (new Uri("https://peer.test"), new HttpMessageInvoker(peer, false)) }
                : new Dictionary<Guid, (Uri, HttpMessageInvoker)>(),
            (client, capability, _) => Task.FromResult<GatewayCapabilityLease?>(client == target && capability == GatewayCapability.File ? current : null),
            services.GetRequiredService<IHttpForwarder>(), services.GetRequiredService<ILogger<GatewayCapabilityRouter>>());
        using var ingress = await BuildAppAsync(target.AgentId, true, confirmations: confirmations,
            configureDelegation: d => d with { Identity = d.Identity with { Subject = actor } },
            routerFactory: s => Router(s, a, aInstance, true), enqueueFence: fence);
        using var owner = await BuildAppAsync(target.AgentId, true, confirmations: confirmations,
            configureDelegation: d => d with { Identity = d.Identity with { Subject = actor } },
            routerFactory: s => Router(s, b, bInstance, false), enqueueFence: fence);
        peer.Connect(owner.GetTestServer());
        using var client = AuthorizedClient(ingress);
        var ingressFiles = ingress.Services.GetRequiredService<TestFileRegistry>();
        var ownerFiles = owner.Services.GetRequiredService<TestFileRegistry>();
        GatewayFileGatewayAvailability? Availability(Guid replica) => current is { } lease && lease.ReplicaId == replica
            ? new GatewayFileGatewayAvailability(lease.Owner.ConnectionId, (ulong)lease.Owner.Epoch,
                ["file-policy-roots-v1", FileGatewaySecurityCapabilities.ProtectedPaths], DateTimeOffset.UtcNow)
                { RegistrationId = lease.RegistrationId }
            : null;
        ingressFiles.Availability = () => Availability(a);
        ownerFiles.Availability = () => Availability(b);
        var root = $"/api/v2/mcp/operator/agents/7/{target.AgentId:D}/files/write-text";
        const string path = "/var/lib/netratel/fixture.txt";
        async Task<(string Token, string Key)> Preview()
        {
            using var response = await client.PostAsJsonAsync(root + "/preview", new { path, text = "marker" }, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;
            return (body["planToken"]!.GetValue<string>(), body["idempotencyKey"]!.GetValue<string>());
        }
        async Task<HttpResponseMessage> Confirm((string Token, string Key) plan, string text = "marker") =>
            await client.PostAsJsonAsync(root + "/confirm", new { path, text, planToken = plan.Token, idempotencyKey = plan.Key }, ct);

        var stalePlan = await Preview();
        Assert.Equal(1, peer.Sends);
        current = original with { ReplicaId = a, InstanceId = aInstance, RegistrationId = Guid.NewGuid(), Generation = 11 };
        using var stale = await Confirm(stalePlan);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("confirmation_plan_stale", await stale.Content.ReadAsStringAsync(ct));
        Assert.Empty(ingressFiles.MutationRegistrations);
        Assert.Empty(ownerFiles.MutationRegistrations);

        var replacement = original with { RegistrationId = Guid.NewGuid(), Generation = 12 };
        current = replacement;
        var plan = await Preview();
        using var changed = await Confirm(plan, "changed");
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Empty(ownerFiles.MutationRegistrations);
        actor = "operator-2";
        using var wrongActor = await Confirm(plan);
        Assert.Contains(wrongActor.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.Conflict });
        Assert.Empty(ownerFiles.MutationRegistrations);
        actor = "operator-1";
        using var accepted = await Confirm(plan);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(replacement.RegistrationId, Assert.Single(ownerFiles.MutationRegistrations));
        Assert.Empty(ingressFiles.MutationRegistrations);
        current = original with { ReplicaId = a, InstanceId = aInstance, RegistrationId = Guid.NewGuid(), Generation = 13 };
        using var replay = await Confirm(plan);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Contains("\"replayed\":true", await replay.Content.ReadAsStringAsync(ct));
        Assert.Single(ownerFiles.MutationRegistrations);
        Assert.Empty(ingressFiles.MutationRegistrations);
        ingress.Services.GetRequiredService<TestAdmission>().FailureCodeOverride = "policy_denied";
        using var denied = await Confirm(plan);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Single(ownerFiles.MutationRegistrations);

        ingress.Services.GetRequiredService<TestAdmission>().FailureCodeOverride = null;
        current = original with { RegistrationId = Guid.NewGuid(), Generation = 14 };
        var interruptedPlan = await Preview();
        var frameQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ownerFiles.BoundWriteQueued = frameQueued;
        ownerFiles.BoundWriteReceipt = receipt.Task;
        var dispatch = Confirm(interruptedPlan);
        try
        {
            await frameQueued.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            using var pending = await Confirm(interruptedPlan);
            Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
            Assert.Contains("idempotency_pending", await pending.Content.ReadAsStringAsync(ct));
            Assert.Equal(2, ownerFiles.MutationRegistrations.Count);
        }
        finally
        {
            receipt.TrySetException(new AgentFileGatewaySessionUnavailableException(target));
        }
        using var unknown = await dispatch;
        Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);
        Assert.Contains("outcome_unknown", await unknown.Content.ReadAsStringAsync(ct));
        current = null;
        using var unknownReplay = await Confirm(interruptedPlan);
        Assert.Equal(HttpStatusCode.Conflict, unknownReplay.StatusCode);
        Assert.Contains("outcome_unknown", await unknownReplay.Content.ReadAsStringAsync(ct));
        Assert.Equal(2, ownerFiles.MutationRegistrations.Count);
        Assert.Empty(ingressFiles.MutationRegistrations);
    }

    private sealed class FileTestFence(Func<GatewayCapabilityLease?> current) : IGatewayCapabilityEnqueueFence
    {
        public async Task<TResult?> EnqueueOnCurrentAsync<TResult>(GatewayCapabilityLease lease, Func<CancellationToken, Task<TResult>> enqueue, CancellationToken ct) where TResult : class =>
            lease == current() ? await enqueue(ct) : null;
    }
}
