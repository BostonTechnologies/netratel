using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.SoftwareInventory;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class SoftwareInventoryPostgresTests(PostgreSqlPersistenceFixture fixture)
{
    [Fact]
    public async Task Migration_concurrent_refresh_and_estate_queries_use_durable_tenant_scoped_authority()
    {
        var connection = await fixture.CreateDatabaseAsync();
        OrchestratorDbContext Open() => new(new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options);
        var first = Guid.NewGuid(); var second = Guid.NewGuid(); var other = Guid.NewGuid(); var unscanned = Guid.NewGuid();
        await using (var db = Open())
        {
            await db.Database.MigrateAsync();
            db.Database.HasPendingModelChanges().Should().BeFalse();
            db.AddRange(new Tenant { Id = 7, Name = "Example" }, new Tenant { Id = 8, Name = "Other" },
                new Agent { Id = first, TenantId = 7, Name = first.ToString(), DeviceInfoJson = """{"hostName":"linux-example","operatingSystem":"Linux"}""" },
                new Agent { Id = second, TenantId = 7, Name = "two", FriendlyName = "Office desktop" },
                new Agent { Id = unscanned, TenantId = 7, Name = "New device" },
                new Agent { Id = other, TenantId = 8, Name = "other" });
            await db.SaveChangesAsync();
        }
        async Task<SoftwareInventoryStatus> Refresh()
        {
            await using var db = Open();
            return await new SoftwareInventoryService(db, TimeProvider.System).RefreshAsync(7, first, true, default);
        }
        var refreshes = await Task.WhenAll(Refresh(), Refresh());
        refreshes.Select(status => status.LatestScan!.CollectionId).Distinct().Should().ContainSingle();
        foreach (var (tenant, agent) in new[] { (7, first), (7, second), (8, other) })
        {
            await using var db = Open();
            var service = new SoftwareInventoryService(db, TimeProvider.System);
            var work = await service.WorkAsync(tenant, agent, default);
            var packages = new List<SoftwarePackage> { new("Example Tool", "2", "Publisher", "x64", "example", "rpm") };
            if (agent == first) packages.Add(packages[0] with { Scope = "user" });
            foreach (var chunk in SoftwareInventoryWire.Encode(work.CollectionId!.Value, new(packages, true, "linux", []), DateTimeOffset.UtcNow))
                (await service.UploadAsync(tenant, agent, chunk, default)).Accepted.Should().BeTrue();
        }
        // A second tenant must get a turn even while the first has a backlog.
        var previousTenant = 0;
        for (var i = 0; i < 3; i++)
        {
            await using var worker = Open();
            var queue = new SoftwareInventoryService(worker, TimeProvider.System);
            var claim = await queue.ClaimAsync(previousTenant, default);
            claim.Should().NotBeNull();
            claim!.TenantId.Should().Be(i == 1 ? 8 : 7);
            previousTenant = claim.TenantId;
            (await queue.FinishAsync(claim!, default)).Should().BeTrue();
        }
        // Hold an exclusive row lock on another connection. Idle discovery must
        // read the committed snapshot and return without waiting for a writer.
        await using (var writer = Open())
        await using (var tx = await writer.Database.BeginTransactionAsync())
        await using (var reader = Open())
        {
            await writer.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Agents\" WHERE \"Id\"={first} FOR UPDATE");
            var idle = await new SoftwareInventoryService(reader, TimeProvider.System).WorkAsync(7, first, default);
            idle.CollectionId.Should().BeNull();
            idle.PollAfterSeconds.Should().BeGreaterThanOrEqualTo(60);
            reader.Database.CurrentTransaction.Should().BeNull();
        }
        await using (var db = Open())
        {
            var service = new SoftwareInventoryService(db, TimeProvider.System);
            var installations = await service.InstallationsAsync(7, new(Publisher: "publish", Os: "linux", Source: "rpm", Status: "fresh", Sort: "client"), default);
            installations.Total.Should().Be(3);
            installations.Devices.Should().Be(2);
            installations.Items.Should().NotContain(item => item.AgentId == other);
            installations.Items.Where(item => item.AgentId == first).Should().OnlyContain(item => item.Client == "linux-example");
            installations.Items.Single(item => item.AgentId == second).Client.Should().Be("Office desktop");
            (await service.InstallationsAsync(7, new(Search: "linux-example"), default)).Total.Should().Be(2);
            var prevalence = await service.AggregateAsync(7, new(Search: "tool"), default);
            prevalence.Items.Should().ContainSingle().Which.Should().Be(new SoftwarePrevalenceDto("Example Tool", "2", "Publisher", "rpm", 2, 3));
            var exported = new List<SoftwareInstallationDto>();
            await foreach (var item in service.ExportAsync(8, new(), default)) exported.Add(item);
            exported.Should().ContainSingle().Which.AgentId.Should().Be(other);
            var summary = await service.SummaryAsync(7, default);
            summary.Clients.Should().Be(3);
            summary.Inventoried.Should().Be(2);
            summary.NeverScanned.Should().Be(1);
            summary.Installations.Should().Be(3);
            summary.Products.Should().Be(1);
            var clients = await service.ClientsAsync(7, new(), default);
            clients.Total.Should().Be(3);
            clients.Items.Single(item => item.AgentId == unscanned).Status.Should().Be("NeverScanned");
            clients.Items.Single(item => item.AgentId == first).InstalledEntries.Should().Be(2);
            clients.Items.Should().NotContain(item => item.AgentId == other);
            (await service.ClientsAsync(7, new(Search: "linux-example"), default)).Items.Should().ContainSingle().Which.Client.Should().Be("linux-example");
            (await service.ChangesAsync(7, first, 0, 50, default)).Items.Should().OnlyContain(item => item.Client == "linux-example");
            (await service.SummaryAsync(999, default)).Clients.Should().Be(0);
        }
    }

    [Fact]
    public async Task Pool_pressure_throttles_work_and_reopens_after_relief()
    {
        var limits = new InventoryLimits().Budget(8);
        (limits.Workers + limits.RequestSlots + 1).Should().BeLessThanOrEqualTo(6);
        using var pipeline = new InventoryPipeline(limits);
        pipeline.Observe(97, 2, 7, 8, 1);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var busy = await pipeline.AdmitAsync(context, true, () =>
            pipeline.AdmitAsync(context, false, () => throw new InvalidOperationException("unexpected admission")));
        ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)busy).StatusCode.Should().Be(429);
        context.Response.Headers.RetryAfter.ToString().Should().Be("5");
        pipeline.Observe(97, 2, 1, 8, 0);
        var ok = await pipeline.AdmitAsync(context, true, () =>
            pipeline.AdmitAsync(context, false, () => Task.FromResult(Microsoft.AspNetCore.Http.Results.Ok())));
        ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)ok).StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task Admission_rejects_excess_without_ack_and_accepts_after_drain()
    {
        var connection = await fixture.CreateDatabaseAsync();
        OrchestratorDbContext Open() => new(new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options);
        var agents = new[] { Guid.NewGuid(), Guid.NewGuid() };
        using var pipeline = new InventoryPipeline(new InventoryLimits { QueueCapacity = 1, TenantCapacity = 1 });
        SoftwareInventoryService Service(OrchestratorDbContext db) => new(db, TimeProvider.System, pipeline);
        await using (var db = Open())
        {
            await db.Database.MigrateAsync();
            db.Add(new Tenant { Id = 8, Name = "Example" });
            db.AddRange(agents.Select(id => new Agent { Id = id, TenantId = 8, Name = id.ToString() }));
            await db.SaveChangesAsync();
        }

        async Task<SoftwareChunkUpload> Work(Guid agent)
        {
            await using var db = Open();
            var id = (await Service(db).WorkAsync(8, agent, default)).CollectionId!.Value;
            return SoftwareInventoryWire.Encode(id, new([new("Tool", "1", "Example", "x64", "one", "rpm")], true, "linux", []),
                DateTimeOffset.UtcNow).Single();
        }
        async Task<SoftwareChunkAcknowledgement> Upload(Guid agent, SoftwareChunkUpload chunk)
        {
            await using var db = Open();
            return await Service(db).UploadAsync(8, agent, chunk, default);
        }

        var first = await Work(agents[0]);
        var second = await Work(agents[1]);
        (await Upload(agents[0], first)).Accepted.Should().BeTrue();
        await Assert.ThrowsAsync<InventoryBusyException>(() => Upload(agents[1], second));
        (await Upload(agents[0], first)).Accepted.Should().BeTrue();
        await using (var db = Open())
        {
            var service = Service(db);
            (await service.StatusAsync(8, agents[1], default)).LatestScan!.ReceivedChunks.Should().Be(0);
            var claim = await service.ClaimAsync(0, default);
            (await service.FinishAsync(claim!, default)).Should().BeTrue();
        }
        (await Upload(agents[1], second)).Status.Should().Be("Queued");
    }

    [Fact]
    public async Task Multiple_chunks_with_submicrosecond_wire_timestamp_complete_across_independent_requests()
    {
        var connection = await fixture.CreateDatabaseAsync();
        OrchestratorDbContext Open() => new(new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options);
        var agent = Guid.NewGuid();
        Guid collection;
        await using (var db = Open())
        {
            await db.Database.MigrateAsync();
            db.AddRange(new Tenant { Id = 7, Name = "Example" }, new Agent { Id = agent, TenantId = 7, Name = "inventory-example" });
            await db.SaveChangesAsync();
            collection = (await new SoftwareInventoryService(db, TimeProvider.System).WorkAsync(7, agent, default)).CollectionId!.Value;
        }
        // The old client outbox retains all seven fractional digits. Do not pre-normalize its wire payload.
        var now = DateTimeOffset.UtcNow;
        var detected = new DateTimeOffset(now.UtcTicks - now.UtcTicks % 10 + 7, TimeSpan.Zero);
        var packages = Enumerable.Range(0, 205).Select(index => new SoftwarePackage("Package " + index, "1", "Example", "x64", "pkg-" + index, "dpkg")).ToArray();
        var chunks = SoftwareInventoryWire.Encode(collection, new(packages, true, "linux", []), detected);
        chunks.Should().HaveCount(3);
        async Task<SoftwareChunkAcknowledgement> Upload(SoftwareChunkUpload chunk)
        {
            // HTTP ingestion creates a new scoped DbContext for every request, including duplicate retries.
            await using var db = Open();
            return await new SoftwareInventoryService(db, TimeProvider.System).UploadAsync(7, agent, chunk, default);
        }
        (await Upload(chunks[0])).Accepted.Should().BeTrue();
        (await Upload(chunks[0])).Accepted.Should().BeTrue();
        await using (var db = Open())
        {
            var service = new SoftwareInventoryService(db, TimeProvider.System);
            var status = await service.StatusAsync(7, agent, default);
            status.LatestScan!.ReceivedChunks.Should().Be(1);
            status.LastSuccessfulScanUtc.Should().BeNull();
            (await service.InstallationsAsync(7, new(), default)).Total.Should().Be(0);
            var stored = await db.Set<SoftwareInventoryScanRecord>().SingleAsync(row => row.CollectionId == collection);
            stored.DetectedAtUtc.Should().Be(detected.AddTicks(-7));
        }
        // Precision normalization must not accept a genuinely different collection timestamp.
        await Assert.ThrowsAsync<ArgumentException>(() => Upload(chunks[1] with { DetectedAtUtc = detected.AddMilliseconds(1) }));
        (await Upload(chunks[1])).Accepted.Should().BeTrue();
        var final = await Upload(chunks[2]);
        final.Accepted.Should().BeTrue();
        final.Status.Should().Be("Queued");
        (await Upload(chunks[2])).Status.Should().Be("Queued");
        await using (var worker = Open())
        {
            var queue = new SoftwareInventoryService(worker, TimeProvider.System);
            var claim = (await queue.ClaimAsync(0, default))!;
            await using var peer = Open();
            var other = new SoftwareInventoryService(peer, TimeProvider.System);
            (await other.ClaimAsync(0, default)).Should().BeNull();
            await peer.Set<SoftwareInventoryScanRecord>().Where(s => s.CollectionId == collection)
                .ExecuteUpdateAsync(update => update.SetProperty(s => s.AvailableAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1)));
            var replacement = (await other.ClaimAsync(0, default))!;
            (await queue.FinishAsync(claim, default)).Should().BeFalse();
            (await other.FinishAsync(replacement, default)).Should().BeTrue();
            (await peer.Set<SoftwareInventoryScanRecord>().AsNoTracking().SingleAsync()).Status.Should().Be("Complete");
        }
        (await Upload(chunks[0])).Status.Should().Be("Complete");
        await using (var db = Open())
        {
            var service = new SoftwareInventoryService(db, TimeProvider.System);
            var status = await service.StatusAsync(7, agent, default);
            status.LatestScan!.ReceivedChunks.Should().Be(3);
            status.LastSuccessfulScanUtc.Should().NotBeNull();
            (await service.InstallationsAsync(7, new(PageSize: 100), default)).Total.Should().Be(205);
            (await service.InstallationsAsync(8, new(), default)).Total.Should().Be(0);
            (await service.UploadAsync(8, agent, chunks[0], default)).Accepted.Should().BeFalse();
        }
    }
}
