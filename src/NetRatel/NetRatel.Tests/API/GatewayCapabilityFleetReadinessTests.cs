using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Gateway;
using NetRatel.API.Services.Secrets;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Secrets;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class GatewayCapabilityFleetReadinessTests
{
    [Fact]
    public async Task FleetUsesOneScopedReadinessBatchAndIgnoresStaleLocalRegistrations()
    {
        var ct = TestContext.Current.CancellationToken;
        var ready = new ClientKey(3, Guid.NewGuid());
        var stale = new ClientKey(3, Guid.NewGuid());
        var excluded = new ClientKey(4, Guid.NewGuid());
        var presence = new FixturePresence(new[] { ready, stale, excluded }.ToDictionary(key => key,
            key => new ClientPresenceSnapshot(key, ClientPresenceStatus.Online, 5, Guid.NewGuid(), 0, DateTimeOffset.UtcNow,
                "fixture", ["terminal-gateway", "file-gateway"], null, "postgres-committed-presence", true)));
        var registered = DateTimeOffset.UtcNow.AddSeconds(-2);
        var active = presence.Items[ready];
        var older = presence.Items[stale] with { ConnectionId = Guid.NewGuid(), ConnectionEpoch = 4 };
        GatewayCapabilityLease Lease(ClientPresenceSnapshot snapshot, GatewayCapability capability) =>
            new(new OwnerKey(snapshot.Client, snapshot.ConnectionId!.Value, snapshot.ConnectionEpoch!.Value), capability,
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1);
        var terminal = Lease(active, GatewayCapability.Terminal);
        var file = Lease(active, GatewayCapability.File);
        GatewayCapabilityReadiness[] entries = [
            new(terminal, new(registered, ["powershell"], true, true)),
            new(file, new(registered, ["file-stat-v1"])),
            new(Lease(older, GatewayCapability.Terminal), new(registered, ["cmd"], true)),
            new(Lease(older, GatewayCapability.File), new(registered, ["file-delete-v1"]))];
        var reader = new FixtureReadiness(entries);
        var activeTerminal = Assert.IsType<GatewayTerminalAvailability>(new GatewayReadinessSnapshot(entries).Terminal(ready, active));
        Assert.True(activeTerminal.Supports(ExecutionIdentityMode.WindowsPassword));
        Assert.False(activeTerminal.Supports(ExecutionIdentityMode.UnixPrivilegedLocal));

        var terminals = new AgentTerminalSessionRegistry(TimeProvider.System, new ThrowingRealtimeFanoutSink());
        var files = new AgentFileGatewaySessionRegistry(presence);
        using var localTerminal = terminals.Register(stale, presence.Items[stale].ConnectionId!.Value, 5, ["cmd"]);
        using var localFile = files.Register(stale, presence.Items[stale].ConnectionId!.Value, 5);
        var database = Guid.NewGuid().ToString("N");
        using var app = await Host.CreateDefaultBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddAuthentication("FleetFixture").AddScheme<AuthenticationSchemeOptions, FleetFixtureAuth>("FleetFixture", _ => { });
                services.AddAuthorization(options => options.AddPolicy("InteractiveAccount", policy => policy.RequireAuthenticatedUser()));
                services.AddSingleton<IClientPresenceRouter>(presence);
                services.AddSingleton<IClientPresenceReadModel>(presence);
                services.AddSingleton<IAgentTerminalSessionRegistry>(terminals);
                services.AddSingleton<IAgentFileGatewaySessionRegistry>(files);
                services.AddSingleton<IGatewayCapabilityReadinessReader>(reader);
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton<IEffectiveAccessService, FleetFixtureAccess>();
                services.AddDbContext<OrchestratorDbContext>(options => options.UseInMemoryDatabase(database));
                // This fixture grants tenant-wide Terminal access and does not resolve saved accounts.
                services.AddScoped(sp => new ExecutionAccountService(sp.GetRequiredService<OrchestratorDbContext>(),
                    vault: null!, sp.GetRequiredService<IEffectiveAccessService>()));
            })
            .Configure(application =>
            {
                application.UseRouting();
                application.UseAuthentication();
                application.UseAuthorization();
                application.UseEndpoints(endpoints => endpoints.MapClientPresenceReadEndpoints());
            })).StartAsync(ct);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Tenants.AddRange(new Tenant { Id = 3, Name = "Fleet fixture" }, new Tenant { Id = 4, Name = "Excluded fixture" });
            db.Agents.AddRange(new[] { ready, stale, excluded }.Select(key => new Agent
            { Id = key.AgentId, TenantId = key.TenantId, Name = key.AgentId.ToString("N"), IsEnabled = true, Status = AgentStatus.Active }));
            await db.SaveChangesAsync(ct);
        }

        using var http = app.GetTestClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("FleetFixture");
        using var result = await http.GetAsync("/api/v2/client-presence/", ct);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var fleet = await result.Content.ReadFromJsonAsync<ClientPresenceListDto>(cancellationToken: ct);
        Assert.NotNull(fleet);
        Assert.Equal(2, fleet.Items.Count);
        var healthy = Assert.Single(fleet.Items, item => item.AgentId == ready.AgentId);
        Assert.True(healthy.Terminal?.TransportReady);
        Assert.Equal(new[] { "powershell" }, healthy.Terminal!.AvailableShells);
        Assert.True(healthy.File?.SessionActive);
        Assert.Equal(new[] { "file-stat-v1" }, healthy.File!.NegotiatedCapabilities);
        var superseded = Assert.Single(fleet.Items, item => item.AgentId == stale.AgentId);
        Assert.False(superseded.Terminal?.TransportReady);
        Assert.Empty(superseded.Terminal!.AvailableShells);
        Assert.False(superseded.File?.SessionActive);
        Assert.Equal(new[] { ready.AgentId, stale.AgentId }.Order(), Assert.Single(reader.RequestedPages).Select(key => key.AgentId).Order());
        using var forbidden = await http.GetAsync("/api/v2/client-presence/?tenantId=4", ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Single(reader.RequestedPages);
    }

    private sealed class FixtureReadiness(IReadOnlyList<GatewayCapabilityReadiness> items) : IGatewayCapabilityReadinessReader
    {
        public List<ClientKey[]> RequestedPages { get; } = [];
        public Task<IReadOnlyList<GatewayCapabilityReadiness>> ReadAsync(IReadOnlyCollection<ClientKey> clients, CancellationToken ct)
        {
            RequestedPages.Add(clients.ToArray());
            return Task.FromResult<IReadOnlyList<GatewayCapabilityReadiness>>(items.Where(item => clients.Contains(item.Lease.Owner.Client)).ToArray());
        }
    }

    private sealed class FixturePresence(IReadOnlyDictionary<ClientKey, ClientPresenceSnapshot> items) : IClientPresenceRouter, IClientPresenceReadModel
    {
        public IReadOnlyDictionary<ClientKey, ClientPresenceSnapshot> Items => items;
        public Task<ClientPresenceSnapshot> GetSnapshotAsync(ClientKey client, CancellationToken ct) => Task.FromResult(items[client]);
        public Task<ClientPresenceReadModelSnapshot> GetSnapshotAsync(CancellationToken ct) => Task.FromResult(new ClientPresenceReadModelSnapshot(0, []));
        public Task<ClientPresenceSnapshot?> GetClientSnapshotAsync(ClientKey client, CancellationToken ct) => Task.FromResult(items.GetValueOrDefault(client));
        public Task<GatewayPresenceSessionStarted> StartSessionAsync(StartGatewayPresenceSession message, CancellationToken ct) => throw new NotSupportedException();
        public Task<PresenceMessageResult> RecordHeartbeatAsync(RecordGatewayHeartbeat message, CancellationToken ct) => throw new NotSupportedException();
        public Task<PresenceMessageResult> EndSessionAsync(EndGatewayPresenceSession message, CancellationToken ct) => throw new NotSupportedException();
        public Task<ClientPresenceRouteStatus> ProbeAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FleetFixtureAccess : IEffectiveAccessService
    {
        private static readonly HashSet<string> Permitted = [NetRatelPermissions.ClientRead, NetRatelPermissions.TerminalAccess, NetRatelPermissions.FileRead];
        public Task<bool> AuthorizeAsync(ClaimsPrincipal user, string permission, int? tenantId, CancellationToken ct = default) =>
            Task.FromResult(tenantId == 3 && Permitted.Contains(permission));
        public Task<int[]?> GetAuthorizedTenantIdsAsync(ClaimsPrincipal user, string permission, CancellationToken ct = default) =>
            Task.FromResult<int[]?>(Permitted.Contains(permission) ? [3] : []);
        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal user, int? tenantId, CancellationToken ct = default) =>
            Task.FromResult(new EffectiveAccessSnapshot("fleet-fixture", false, false, tenantId == 3 ? Permitted : new HashSet<string>()));
        public Task ReconcileBuiltInRolesAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FleetFixtureAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            Request.Headers.Authorization == "FleetFixture"
                ? AuthenticateResult.Success(new AuthenticationTicket(
                    new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "fleet-fixture")], Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }
}
