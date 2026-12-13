using System.Data;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Gateway;
using NetRatel.API.Services;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.SoftwareInventory;
using NetRatel.Tests.Infrastructure;
using Npgsql;
using Xunit;

namespace NetRatel.Tests.SoftwareInventory;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class SoftwareInventoryPostgresSchedulingTests(PostgreSqlPersistenceFixture postgres)
{
    [Fact]
    public async Task Idle_work_avoids_held_row_locks_and_canceled_lock_attempts_return_the_connection()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateOrchestratorDatabaseAsync(ct);
        var agent = Guid.NewGuid();
        await using var pool = Pool(connection, 1);
        var options = new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(pool).Options;
        await SeedAsync(options, agent, ct);
        await using var blocker = new NpgsqlConnection(connection);
        await blocker.OpenAsync(ct);
        await using var locks = await blocker.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT 1 FROM "Tenants" WHERE "Id" = 7 FOR UPDATE;
            SELECT 1 FROM "Agents" WHERE "TenantId" = 7 FOR UPDATE;
            """, blocker, locks);
        await command.ExecuteNonQueryAsync(ct);

        await using var db = new OrchestratorDbContext(options);
        var service = new SoftwareInventoryService(db, TimeProvider.System);
        using var idleDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idleDeadline.CancelAfter(TimeSpan.FromSeconds(3));
        Assert.Null((await service.WorkAsync(7, agent, idleDeadline.Token)).CollectionId);
        Assert.Equal(0, await db.Set<SoftwareInventoryStateRecord>().CountAsync(ct));

        await AssertCanceledAsync(token => service.RefreshAsync(7, agent, true, token));
        await AssertCanceledAsync(token => service.SetPolicyAsync(7, new(), token));
        await locks.RollbackAsync(ct);
        var work = await service.RefreshAsync(7, agent, true, ct);
        Assert.Equal("Pending", work.LatestScan?.Status);

        async Task AssertCanceledAsync(Func<CancellationToken, Task> call)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(250));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call(deadline.Token));
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
            await using var checkout = await pool.OpenConnectionAsync(ct);
        }
    }

    [Fact]
    public async Task Claims_and_uploads_are_atomic_across_scopes_and_export_releases_its_checkout_between_batches()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateOrchestratorDatabaseAsync(ct);
        var agent = Guid.NewGuid();
        await using var pool = Pool(connection, 4);
        var options = new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(pool).Options;
        await SeedAsync(options, agent, ct);
        var clock = new SoftwareInventoryServiceTests.Clock();
        var refreshes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => UseAsync(service => service.RefreshAsync(7, agent, true, ct))));
        var collection = Assert.Single(refreshes.Select(refresh => refresh.LatestScan!.CollectionId).Distinct());
        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => UseAsync(service => service.WorkAsync(7, agent, ct))));
        Assert.All(claims, claim => Assert.Equal(collection, claim.CollectionId));
        var packages = Enumerable.Range(0, 260)
            .Select(index => new SoftwarePackage("Package " + index, "1", "Example", "x64", "test" + index, "dpkg")).ToArray();
        var chunks = SoftwareInventoryWire.Encode(collection, new(packages, true, "linux", []), clock.Now);
        var duplicate = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => UseAsync(service => service.UploadAsync(7, agent, chunks[0], ct))));
        Assert.All(duplicate, receipt => Assert.True(receipt.Accepted));
        foreach (var chunk in chunks.Skip(1))
            Assert.True((await UseAsync(service => service.UploadAsync(7, agent, chunk, ct))).Accepted);

        await using var readDb = new OrchestratorDbContext(options);
        var reader = new SoftwareInventoryService(readDb, clock);
        await using var export = reader.ExportAsync(7, new(), ct).GetAsyncEnumerator(ct);
        var identities = new HashSet<string>(StringComparer.Ordinal);
        while (await export.MoveNextAsync())
        {
            Assert.Equal(ConnectionState.Closed, readDb.Database.GetDbConnection().State);
            Assert.True(identities.Add(export.Current.Identity));
        }
        Assert.Equal(260, identities.Count);
        Assert.Equal(1, await readDb.Set<SoftwareInventoryScanRecord>().CountAsync(ct));

        async Task<T> UseAsync<T>(Func<SoftwareInventoryService, Task<T>> operation)
        {
            await using var db = new OrchestratorDbContext(options);
            return await operation(new SoftwareInventoryService(db, clock));
        }
    }

    [Fact]
    public async Task Manual_refresh_across_replicas_wakes_only_the_matching_new_control_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateOrchestratorDatabaseAsync(ct);
        var agent = Guid.NewGuid();
        await using var writePool = Pool(connection, 2);
        var options = new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(writePool).Options;
        await SeedAsync(options, agent, ct);
        var time = TimeProvider.System;
        var control = new AgentControlSessionRegistry(time);
        var activity = new ClientUpdateActivityBroker();
        using var subscription = activity.Subscribe(null, null) ?? throw new InvalidOperationException("Activity fixture is full.");
        using var listener = new ClientUpdateActivityListener(new(connection, 2, 2, true, null), activity, control,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ClientUpdateActivityListener>.Instance);
        await listener.StartAsync(ct);
        try
        {
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(5));
            await subscription.Reader.ReadAsync(ready.Token);
            Assert.True(activity.IsConnected);
            var connectionId = Guid.NewGuid();
            using var supported = control.Register(new ClientKey(7, agent), connectionId, 3, provisional: true);
            supported.SetCapabilities([SoftwareInventoryControl.WorkAvailableCapability]);
            Assert.True(supported.Activate());
            using var legacy = control.Register(new ClientKey(8, agent), Guid.NewGuid(), 3);
            await using var db = new OrchestratorDbContext(options);
            var service = new SoftwareInventoryService(db, time, notifications: new(db));
            var refreshed = await service.RefreshAsync(7, agent, true, ct);
            using var delivered = CancellationTokenSource.CreateLinkedTokenSource(ct);
            delivered.CancelAfter(TimeSpan.FromSeconds(5));
            var hint = await supported.Reader.ReadAsync(delivered.Token);
            Assert.NotNull(hint.SoftwareInventoryWorkAvailable);
            Assert.Equal(7, hint.TenantId);
            Assert.Equal(connectionId.ToString("D"), hint.ConnectionId);
            Assert.Equal(3UL, hint.ConnectionEpoch);
            Assert.False(legacy.Reader.TryRead(out _));
            await using var reader = new OrchestratorDbContext(options);
            var claim = await new SoftwareInventoryService(reader, time).WorkAsync(7, agent, ct);
            Assert.Equal(refreshed.LatestScan!.CollectionId, claim.CollectionId);
        }
        finally { await listener.StopAsync(ct); }
    }

    private static NpgsqlDataSource Pool(string connection, int size) =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connection) { Pooling = true, MaxPoolSize = size, Timeout = 2 }.ConnectionString);

    private static async Task SeedAsync(DbContextOptions<OrchestratorDbContext> options, Guid agent, CancellationToken ct)
    {
        await using var db = new OrchestratorDbContext(options);
        db.AddRange(new Tenant { Id = 7, Name = "Example" }, new Agent { Id = agent, TenantId = 7, Name = "Fixture" },
            new SoftwareInventoryPolicyRecord { TenantId = 7, Enabled = false, Interval = 1, Unit = "weeks" });
        await db.SaveChangesAsync(ct);
    }
}
