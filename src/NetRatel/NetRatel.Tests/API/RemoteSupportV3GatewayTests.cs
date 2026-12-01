using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Claims;
using Akka.Actor;
using Akka.Hosting;
using Google.Protobuf;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Akka.RemoteSupport;
using NetRatel.API.Endpoints;
using NetRatel.API.Gateway;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.API;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class RemoteSupportV3GatewayTests(PostgreSqlPersistenceFixture fixture)
{
    private const int TenantId = 41;
    private const string Origin = "https://remote-support.example";
    private const string OperatorSession = "operator-test-session";

    [Fact]
    public async Task AuthenticatedViewerWaitsForConsentAndFirstRenderAndLocalStopEndsTheRoute()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 3);
        var system = ActorSystem.Create("remote-support-v3-transport-test");
        try
        {
            await using var app = await BuildAppAsync(client, agent, system, ct);
            using var http = app.GetTestClient();
            http.DefaultRequestHeaders.Add("X-Test-Login", OperatorSession);
            var path = RemoteSupportV3Protocol.AgentPath(client.TenantId, client.AgentId);
            var presence = Assert.IsType<TestPresence>(app.Services.GetRequiredService<IClientPresenceRouter>());
            presence.Capabilities = [RemoteSupportV3Readiness.Capability(RemoteSupportV3Readiness.IntegrityFailed)];
            var blocked = await http.GetFromJsonAsync<RemoteSupportV3InventoryResponse>($"{path}/inventory", ct);
            Assert.Equal(new RemoteSupportV3Availability(false, RemoteSupportV3Readiness.IntegrityFailed),
                new(blocked!.Available, blocked.UnavailableReason));
            Assert.Empty(blocked.Targets);
            presence.Capabilities = [RemoteSupportV3Protocol.ViewCapability];
            http.DefaultRequestHeaders.Add("Origin", "https://other.example");
            var wrongOrigin = await http.GetFromJsonAsync<RemoteSupportV3Availability>($"{path}/capabilities", ct);
            Assert.Equal(new RemoteSupportV3Availability(false, "viewer_origin_mismatch"), wrongOrigin);
            http.DefaultRequestHeaders.Remove("Origin");

            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new GrpcChannelOptions { HttpClient = http });
            var control = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(channel);
            using var commands = control.Connect(cancellationToken: ct);
            var hello = new RemoteSupportV3Presence { Version = 3, ConnectionId = agent.ConnectionId.ToString("D"), ConnectionEpoch = 3 };
            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl { Hello = hello }, ct);
            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
            {
                Inventory = new()
                {
                    Generation = 4,
                    Targets = { new RemoteSupportV3WindowsTarget { SessionId = 2, Label = "Synthetic desktop", LogonFingerprint = new string('A', 64) } }
                }
            }, ct);
            Assert.True(await commands.ResponseStream.MoveNext(ct));
            Assert.True(commands.ResponseStream.Current.Accepted);

            var inventory = Assert.IsType<RemoteSupportV3InventoryResponse>(
                await http.GetFromJsonAsync<RemoteSupportV3InventoryResponse>($"{path}/inventory", ct));
            Assert.True(inventory.Available);
            Assert.Equal(2, Assert.Single(inventory.Targets).WindowsSessionId);
            using var response = await http.PostAsJsonAsync($"{path}/sessions",
                new RemoteSupportV3OpenRequest(Guid.NewGuid(), 2, inventory.Generation, "Verify the synthetic display"), ct);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var opened = Assert.IsType<RemoteSupportV3SessionView>(
                await response.Content.ReadFromJsonAsync<RemoteSupportV3SessionView>(ct));
            Assert.Equal("AwaitingConsent", opened.State);
            var sessionPath = $"{path}/sessions/{opened.Id:D}";
            using var ticketResponse = await http.PostAsync($"{sessionPath}/viewer-ticket", null, ct);
            var ticket = Assert.IsType<RemoteSupportV3ViewerTicket>(
                await ticketResponse.Content.ReadFromJsonAsync<RemoteSupportV3ViewerTicket>(ct));

            var ws = app.GetTestServer().CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers.Origin = Origin;
                request.Headers["X-Test-Login"] = OperatorSession;
            };
            using var viewer = await ws.ConnectAsync(new Uri($"ws://localhost{sessionPath}/viewer"), ct);
            await viewer.SendAsync(WebEncoders.Base64UrlDecode(ticket.Ticket).AsMemory(), WebSocketMessageType.Binary, true, ct);
            Assert.True(await commands.ResponseStream.MoveNext(ct));
            var consent = Assert.IsType<RemoteSupportV3ConsentRequest>(commands.ResponseStream.Current.Request);
            Assert.Equal(2, consent.Target.SessionId);
            Assert.Equal(4, consent.InventoryGeneration);
            Assert.Equal("AwaitingConsent", (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.State);

            var status = new RemoteSupportV3AgentStatus { SessionId = consent.SessionId };
            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
            {
                Status = new() { SessionId = status.SessionId, Stage = RemoteSupportV3AgentStage.AllowView }
            }, ct);
            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
            {
                Status = new() { SessionId = status.SessionId, Stage = RemoteSupportV3AgentStage.Ready }
            }, ct);
            Assert.True(await commands.ResponseStream.MoveNext(ct));
            var grant = Assert.IsType<RemoteSupportV3MediaGrant>(commands.ResponseStream.Current.Media);

            var media = new AgentRemoteSupportV3MediaGateway.AgentRemoteSupportV3MediaGatewayClient(channel);
            using var snapshots = media.Connect(cancellationToken: ct);
            await snapshots.RequestStream.WriteAsync(new RemoteSupportV3AgentMedia
            {
                Hello = new() { Presence = hello, Route = grant }
            }, ct);
            Assert.True(await snapshots.ResponseStream.MoveNext(ct));
            var credit = snapshots.ResponseStream.Current;
            Assert.Equal(1, credit.Sequence);
            Assert.Equal(grant.RouteEpoch, credit.RouteEpoch);

            byte[] jpeg =
            [
                0xff, 0xd8, 0xff, 0xc0, 0x00, 0x11, 0x08, 0x00, 0x10, 0x00, 0x20, 0x03,
                0x01, 0x11, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
                0xff, 0xda, 0x00, 0x0c, 0x03, 0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3f, 0x00,
                0x16, 0xff, 0x00, 0xff, 0xd9
            ];
            await snapshots.RequestStream.WriteAsync(new RemoteSupportV3AgentMedia
            {
                Frame = new()
                {
                    Sequence = 1, RouteEpoch = grant.RouteEpoch, DisplayGeneration = 1, CapturedUnixMs = 1,
                    Width = 32, Height = 16, Jpeg = ByteString.CopyFrom(jpeg)
                }
            }, ct);
            var message = new byte[RemoteSupportV3Protocol.FrameHeaderBytes + jpeg.Length];
            await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(viewer, message, ct);
            Assert.Equal(jpeg, message[RemoteSupportV3Protocol.FrameHeaderBytes..]);
            Assert.Equal("AwaitingFirstFrame", (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.State);

            var ack = new byte[RemoteSupportV3Protocol.AckBytes];
            "NRA3"u8.CopyTo(ack);
            BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(4), grant.RouteEpoch);
            BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(12), 1);
            message.AsSpan(44, sizeof(long)).CopyTo(ack.AsSpan(20));
            await viewer.SendAsync(ack.AsMemory(), WebSocketMessageType.Binary, true, ct);
            Assert.True(await snapshots.ResponseStream.MoveNext(ct));
            Assert.Equal(2, snapshots.ResponseStream.Current.Sequence);
            Assert.Equal("Viewing", (await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct))!.State);

            await commands.RequestStream.WriteAsync(new RemoteSupportV3AgentControl
            {
                Status = new() { SessionId = status.SessionId, Stage = RemoteSupportV3AgentStage.Stop }
            }, ct);
            Assert.True(await commands.ResponseStream.MoveNext(ct));
            Assert.Equal(consent.SessionId, commands.ResponseStream.Current.StopSessionId);
            var stopped = Assert.IsType<RemoteSupportV3SessionView>(await http.GetFromJsonAsync<RemoteSupportV3SessionView>(sessionPath, ct));
            Assert.Equal("Ended", stopped.State);
            Assert.Equal("local_stop", stopped.ReasonCode);
        }
        finally { await system.Terminate(); }
    }

    private async Task<WebApplication> BuildAppAsync(ClientKey client, RemoteSupportV3Agent agent, ActorSystem system, CancellationToken ct)
    {
        var connection = await fixture.CreateOrchestratorDatabaseAsync(ct);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection));
        builder.Services.AddNetRatelRemoteSupportLifecycle();
        builder.Services.AddSingleton(system);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IEffectiveAccessService, TestOperatorAccess>();
        builder.Services.AddSingleton<IClientPresenceRouter>(new TestPresence(client, agent));
        builder.Services.AddSingleton<RemoteSupportV3Admission>();
        builder.Services.AddSingleton<RemoteSupportV3Runtime>();
        builder.Services.AddSingleton<RemoteSupportV3Relay>();
        builder.Services.AddSingleton<IOptionsMonitor<RemoteSupportV3Policy>>(new FixedPolicy(new()
        {
            Enabled = true, SingleReplicaViewOnly = true, EnabledTenantIds = [client.TenantId], ViewerOrigin = Origin
        }));
        builder.Services.AddSingleton<IRemoteSupportV3Authority>(services =>
        {
            var store = services.GetRequiredService<RemoteSupportLifecycleStore>();
            var policy = services.GetRequiredService<IOptionsMonitor<RemoteSupportV3Policy>>();
            var props = RemoteSupportSessionActor.V3Props(store, store, () => policy.CurrentValue, TimeSpan.FromSeconds(3), false);
            var router = system.ActorOf(RemoteSupportSessionRouterActor.V3Props(store, null, props));
            return new AkkaRemoteSupportV3Authority(new FixedRegion(router), store, policy, TimeSpan.FromSeconds(3));
        });
        builder.Services.AddGrpc();
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("AgentGatewayAccess", policy => policy.RequireClaim("role", "agent"));
            options.AddPolicy("RemoteSupportOperator", policy => policy.RequireAuthenticatedUser());
        });

        var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Tenants.Add(new Tenant { Id = client.TenantId, Name = "Synthetic tenant" });
            db.Agents.Add(new Agent { Id = client.AgentId, TenantId = client.TenantId });
            await db.SaveChangesAsync(ct);
        }
        app.Use(async (http, next) =>
        {
            var subject = client.AgentId.ToString("D");
            if (http.Request.Path.Value!.StartsWith("/netratel.gateway.v1.", StringComparison.Ordinal))
                http.User = new(new ClaimsIdentity(
                [
                    new("role", "agent"), new("sub", subject), new("agent_id", subject),
                    new("tenant_id", client.TenantId.ToString()), new("scope", "netratel:connect")
                ], "TestAgent"));
            else if (http.Request.Headers.TryGetValue("X-Test-Login", out var login))
                http.User = new(new ClaimsIdentity(
                [
                    new("sub", "test-operator"), new("iss", Origin), new("sid", login.ToString()),
                    new("exp", DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString())
                ], "Oidc"));
            await next();
        });
        app.UseWebSockets();
        app.UseAuthorization();
        app.MapAgentRemoteSupportV3Endpoints();
        app.MapGrpcService<AgentRemoteSupportV3ControlGatewayService>().RequireAuthorization("AgentGatewayAccess");
        app.MapGrpcService<AgentRemoteSupportV3MediaGatewayService>().RequireAuthorization("AgentGatewayAccess");
        await app.StartAsync(ct);
        return app;
    }

    private sealed class FixedRegion(IActorRef router) : IRequiredActor<RemoteSupportV3Region>
    {
        public IActorRef ActorRef => router;
        public Task<IActorRef> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(router);
    }

    private sealed class FixedPolicy(RemoteSupportV3Policy policy) : IOptionsMonitor<RemoteSupportV3Policy>
    {
        public RemoteSupportV3Policy CurrentValue => policy;
        public RemoteSupportV3Policy Get(string? name) => policy;
        public IDisposable? OnChange(Action<RemoteSupportV3Policy, string?> listener) => null;
    }

    private sealed class TestOperatorAccess : IEffectiveAccessService
    {
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(principal.HasClaim("sub", "test-operator") && permission == NetRatelPermissions.RemoteSupport && tenantId == TenantId);

        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TestPresence(ClientKey client, RemoteSupportV3Agent agent) : IClientPresenceRouter
    {
        public string[] Capabilities { get; set; } = [RemoteSupportV3Protocol.ViewCapability];

        public Task<ClientPresenceSnapshot> GetSnapshotAsync(ClientKey key, CancellationToken cancellationToken) => Task.FromResult(
            new ClientPresenceSnapshot(key, key == client ? ClientPresenceStatus.Online : ClientPresenceStatus.Offline,
                agent.ConnectionEpoch, agent.ConnectionId, 0, DateTimeOffset.UtcNow, "test", Capabilities, null, "test", true));

        public Task<GatewayPresenceSessionStarted> StartSessionAsync(StartGatewayPresenceSession message, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PresenceMessageResult> RecordHeartbeatAsync(RecordGatewayHeartbeat message, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PresenceMessageResult> EndSessionAsync(EndGatewayPresenceSession message, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ClientPresenceRouteStatus> ProbeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
