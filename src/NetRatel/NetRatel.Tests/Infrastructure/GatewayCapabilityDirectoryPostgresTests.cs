using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class GatewayCapabilityDirectoryPostgresTests(PostgreSqlPersistenceFixture fixture)
{
    [Fact]
    public async Task Same_epoch_replacement_rejects_late_publish_renew_and_release()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(cancellationToken);
        var clock = new TestClock();
        await using var first = Provider(connection, clock);
        await using var second = Provider(connection, clock);
        var a = first.GetRequiredService<GatewayCapabilityDirectory>();
        var b = second.GetRequiredService<GatewayCapabilityDirectory>();
        var client = await AddClientAsync(first, cancellationToken);
        var owner = await ActivateAsync(first, client, clock, cancellationToken);
        var old = NewLease(owner, GatewayCapability.Terminal, await a.ReserveGenerationAsync(cancellationToken));
        var late = NewLease(owner, GatewayCapability.Terminal, await a.ReserveGenerationAsync(cancellationToken));
        var newRegistration = NewLease(owner, GatewayCapability.Terminal, await b.ReserveGenerationAsync(cancellationToken));
        var file = NewLease(owner, GatewayCapability.File, await a.ReserveGenerationAsync(cancellationToken));

        Assert.True(await a.PublishAsync(old, cancellationToken) > TimeSpan.Zero);
        Assert.True(await a.PublishAsync(file, cancellationToken) > TimeSpan.Zero);
        Assert.True(await b.PublishAsync(newRegistration, cancellationToken) > TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, await a.PublishAsync(late, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await a.RenewAsync(old, cancellationToken));
        await a.ReleaseAsync(old, cancellationToken);

        Assert.Equal(newRegistration, await a.FindAsync(client, GatewayCapability.Terminal, cancellationToken));
        Assert.Equal(file, await b.FindAsync(client, GatewayCapability.File, cancellationToken));
        Assert.True(await b.RenewAsync(newRegistration, cancellationToken) > TimeSpan.Zero);

        await b.ReleaseAsync(newRegistration, cancellationToken);
        Assert.Equal(TimeSpan.Zero, await a.PublishAsync(late, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await b.RenewAsync(newRegistration, cancellationToken));
        Assert.Null(await a.FindAsync(client, GatewayCapability.Terminal, cancellationToken));
        Assert.Equal(file, await b.FindAsync(client, GatewayCapability.File, cancellationToken));
    }

    [Fact]
    public async Task Replaced_presence_expired_lease_and_foreign_tenant_are_rejected()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(cancellationToken);
        var clock = new TestClock();
        await using var provider = Provider(connection, clock);
        var routes = provider.GetRequiredService<GatewayCapabilityDirectory>();
        var client = await AddClientAsync(provider, cancellationToken);
        var foreignTenant = await AddClientAsync(provider, cancellationToken);
        var owner = await ActivateAsync(provider, client, clock, cancellationToken);
        var old = NewLease(owner, GatewayCapability.File, await routes.ReserveGenerationAsync(cancellationToken));
        Assert.True(await routes.PublishAsync(old, cancellationToken) > TimeSpan.Zero);

        var foreignKey = new ClientKey(foreignTenant.TenantId, client.AgentId);
        var foreignLease = NewLease(owner with { Client = foreignKey }, GatewayCapability.File,
            await routes.ReserveGenerationAsync(cancellationToken));
        Assert.Null(await routes.FindAsync(foreignKey, GatewayCapability.File, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await routes.PublishAsync(foreignLease, cancellationToken));

        var replacement = await ActivateAsync(provider, client, clock, cancellationToken);
        Assert.True(replacement.Epoch > owner.Epoch);
        Assert.Null(await routes.FindAsync(client, GatewayCapability.File, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await routes.RenewAsync(old, cancellationToken));

        var current = NewLease(replacement, GatewayCapability.File, await routes.ReserveGenerationAsync(cancellationToken));
        Assert.True(await routes.PublishAsync(current, cancellationToken) > TimeSpan.Zero);
        await routes.ReleaseAsync(old, cancellationToken);
        Assert.Equal(current, await routes.FindAsync(client, GatewayCapability.File, cancellationToken));

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(await routes.FindAsync(client, GatewayCapability.File, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await routes.RenewAsync(current, cancellationToken));
    }

    private static GatewayCapabilityLease NewLease(OwnerKey owner, GatewayCapability capability, long generation) =>
        new(owner, capability, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), generation);

    private static ServiceProvider Provider(string connection, TimeProvider clock) => new ServiceCollection()
        .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection))
        .AddSingleton(clock)
        .AddSingleton(new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10)))
        .AddSingleton<IClientConnectionEpochStore, ClientConnectionEpochStore>()
        .AddSingleton<GatewayCapabilityDirectory>()
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    private static async Task<ClientKey> AddClientAsync(ServiceProvider provider, CancellationToken cancellationToken)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var tenant = new Tenant { Name = $"Capability-{Guid.NewGuid():N}" };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(cancellationToken);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, IsEnabled = true, Status = AgentStatus.Active,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.Agents.Add(agent);
        await db.SaveChangesAsync(cancellationToken);
        return new ClientKey(tenant.Id, agent.Id);
    }

    private static async Task<OwnerKey> ActivateAsync(ServiceProvider provider, ClientKey client, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var store = provider.GetRequiredService<IClientConnectionEpochStore>();
        var now = clock.GetUtcNow();
        var admission = await store.ReserveAsync(new AdmissionRequest(client, Guid.NewGuid(), Guid.NewGuid(), 0,
            now, now.AddSeconds(30), now.AddMinutes(10), new PresenceMetadata("test", ["presence"], null)), cancellationToken);
        var reservation = Assert.IsType<Reservation>(admission.Reservation);
        var committed = await store.CommitAsync(reservation, new HeartbeatRequest(reservation.Owner, 1, now), cancellationToken);
        Assert.Equal(OwnershipDisposition.Accepted, committed.Disposition);
        return reservation.Owner;
    }

    private sealed class TestClock : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public void Advance(TimeSpan delta) => _offset += delta;
    }
}
