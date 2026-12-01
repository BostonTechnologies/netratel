using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class SensorStorePostgresTests(PostgreSqlPersistenceFixture fixture)
{
    private static readonly SensorAuthority Operator = new("fixture-operator", null);
    private static readonly SensorSettings Settings = new("Example health",
        new(SensorSourceKind.Server), new HttpSensorTarget("https://health.example.test/"));
    private static readonly SensorPollBudget Budget = new(8, 4, 2, 4, 8);

    [Fact]
    public async Task Definitions_and_approvals_are_tenant_scoped_and_retirement_is_revision_fenced()
    {
        var dbOptions = await DatabaseAsync();
        var clock = new FixtureClock();
        await using var db = new OrchestratorDbContext(dbOptions);
        Assert.False(db.Database.HasPendingModelChanges());
        var store = new SensorStore(db, clock);
        var created = await store.CreateAsync(11, Settings with { Enabled = false }, Operator, default);
        await Assert.ThrowsAsync<SensorStoreException>(() => store.GetAsync(12, created.SensorId, default));
        var policyId = Guid.NewGuid();
        await store.SavePolicyAsync(11, policyId,
            new(0, new(Settings.Source, SensorProtocol.Https, "health.example.test", 443)), Operator, default);
        Assert.NotNull(await store.FindApprovalAsync(11, Settings.Source, Settings.Target, default));
        Assert.Null(await store.FindApprovalAsync(12, Settings.Source, Settings.Target, default));

        await using var competing = new OrchestratorDbContext(dbOptions);
        var second = new SensorStore(competing, clock);
        var update = await second.UpdateAsync(11, created.SensorId, new(created.Revision, Settings), Operator, default);
        var conflict = await Assert.ThrowsAsync<SensorStoreException>(() =>
            store.UpdateAsync(11, created.SensorId, new(created.Revision, Settings), Operator, default));
        Assert.Equal(SensorStoreFailure.Conflict, conflict.Failure);
        await second.RetireAsync(11, created.SensorId, update.Revision, Operator, default);
        Assert.Empty((await second.ListAsync(11, new(), default)).Items);
        Assert.Equal(3, await competing.SensorAudits.CountAsync(row => row.ResourceId == created.SensorId));
    }

    [Fact]
    public async Task Competing_replicas_claim_one_poll_and_reject_duplicate_or_stale_completion()
    {
        var dbOptions = await DatabaseAsync();
        var clock = new FixtureClock();
        await using var setup = new OrchestratorDbContext(dbOptions);
        var starter = new SensorStore(setup, clock);
        var sensor = await starter.CreateAsync(11, Settings, Operator, default);
        var planned = Assert.Single((await starter.ListAsync(11, new(), default)).Items);
        clock.Now = planned.NextPollUtc!.Value;
        await using var firstDb = new OrchestratorDbContext(dbOptions);
        await using var secondDb = new OrchestratorDbContext(dbOptions);
        var first = new SensorStore(firstDb, clock);
        var second = new SensorStore(secondDb, clock);
        var claims = await Task.WhenAll(first.AdmitDueAsync(Budget, default), second.AdmitDueAsync(Budget, default));
        var claim = Assert.Single(claims.SelectMany(x => x));
        var success = new SensorProbeResult(SensorOutcome.Up, SensorFailure.None, new(TotalMilliseconds: 8, HttpStatus: 200));
        await using var resultsDb = new OrchestratorDbContext(dbOptions);
        var results = new SensorStore(resultsDb, clock);
        Assert.False(await results.CompleteAsync(claim with { TenantId = 12 }, success, clock.Now, default));
        Assert.False(await results.CompleteAsync(claim with { LeaseId = Guid.NewGuid() }, success, clock.Now, default));
        Assert.True(await results.CompleteAsync(claim, success, clock.Now, default));
        Assert.False(await results.CompleteAsync(claim, success, clock.Now, default));

        var history = await results.HistoryAsync(11, sensor.SensorId, clock.Now.AddMinutes(-1), clock.Now.AddMinutes(1), null, 5, default);
        Assert.Equal(claim.PollId, Assert.Single(history.Items).PollId);
        var point = Assert.Single(await results.AvailabilityAsync(11, sensor.SensorId, clock.Now.AddMinutes(-1), clock.Now.AddMinutes(1), 1, default));
        Assert.Equal(100d, point.AvailabilityPercent);
        Assert.Equal(100d, point.CoveragePercent);
        Assert.Equal(8d, point.P95Milliseconds);
    }

    [Fact]
    public async Task Restart_expires_assigned_work_and_compresses_missed_schedule_slots()
    {
        var dbOptions = await DatabaseAsync();
        var clock = new FixtureClock();
        await using var setup = new OrchestratorDbContext(dbOptions);
        var starter = new SensorStore(setup, clock);
        var sensor = await starter.CreateAsync(11, Settings, Operator, default);
        clock.Now = Assert.Single((await starter.ListAsync(11, new(), default)).Items).NextPollUtc!.Value;
        var start = clock.Now;
        var first = Assert.Single(await starter.AdmitDueAsync(Budget, default));
        clock.Now = start.AddMinutes(4).AddSeconds(30);
        await using var restartedDb = new OrchestratorDbContext(dbOptions);
        var restarted = new SensorStore(restartedDb, clock);
        Assert.Empty(await restarted.AdmitDueAsync(Budget, default));
        var gap = await restartedDb.SensorScheduleGaps.SingleAsync();
        Assert.Equal(start.AddMinutes(1), gap.FirstSlotUtc);
        Assert.Equal(start.AddMinutes(4), gap.LastSlotUtc);
        var history = await restarted.HistoryAsync(11, sensor.SensorId, start, clock.Now, null, 5, default);
        Assert.Equal(SensorFailure.MissedDeadline, Assert.Single(history.Items).Result.Failure);
        Assert.False(await restarted.CompleteAsync(first, SensorProbeRunner.Unknown(SensorFailure.Cancelled), clock.Now, default));
        var point = Assert.Single(await restarted.AvailabilityAsync(11, sensor.SensorId, start, clock.Now, 1, default));
        Assert.Equal(5, point.Unknown);
        Assert.Null(point.AvailabilityPercent);
        Assert.Equal(0d, point.CoveragePercent);
    }

    [Fact]
    public async Task Client_work_requires_the_committed_connection_and_disconnect_records_unknown()
    {
        var connection = await fixture.CreateOrchestratorDatabaseAsync();
        await using var services = new ServiceCollection().AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection))
            .BuildServiceProvider();
        var ownerStore = new ClientConnectionEpochStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10)));
        var client = new ClientKey(11, Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;
        var reserved = await ownerStore.ReserveAsync(new(client, Guid.NewGuid(), Guid.NewGuid(), 0, now,
            now.AddSeconds(30), now.AddMinutes(10), new("sensor-fixture", ["presence"], null)), default);
        var owner = Assert.IsType<Reservation>(reserved.Reservation).Owner;
        Assert.Equal(OwnershipDisposition.Accepted,
            (await ownerStore.CommitAsync(reserved.Reservation!, new(owner, 1, DateTimeOffset.UtcNow), default)).Disposition);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var clock = new FixtureClock { Now = now };
        var store = new SensorStore(db, clock);
        Assert.True(await store.AnnounceClientAsync(11, client.AgentId, owner.Epoch, owner.ConnectionId,
            SensorLimits.Capability(SensorKind.Http), "fixture", default));
        Assert.True(await store.SupportsClientSensorAsync(11, client.AgentId, SensorKind.Http, default));
        var settings = Settings with { Source = new(SensorSourceKind.Client, client.AgentId) };
        var definition = await store.CreateAsync(11, settings, Operator, default);
        clock.Now = Assert.Single((await store.ListAsync(11, new(), default)).Items).NextPollUtc!.Value;
        Assert.Empty(await store.AdmitDueAsync(Budget, default));
        Assert.Equal(Guid.Empty, (await db.SensorPolls.AsNoTracking().SingleAsync()).LeaseId);
        Assert.Null(await store.TakeClientPollAsync(12, client.AgentId, owner.Epoch, owner.ConnectionId, default));
        Assert.Null(await store.TakeClientPollAsync(11, client.AgentId, owner.Epoch + 1, owner.ConnectionId, default));
        var lease = Assert.IsType<SensorPollLease>(await store.TakeClientPollAsync(11, client.AgentId, owner.Epoch, owner.ConnectionId, default));
        var success = new SensorProbeResult(SensorOutcome.Up, SensorFailure.None, new(HttpStatus: 200));
        Assert.False(await store.CompleteAsync(lease with { ClientConnectionId = Guid.NewGuid() }, success, clock.Now, default));
        Assert.True(await store.CompleteAsync(lease, success, clock.Now, default));
        await db.ClientConnectionOwners.Where(row => row.TenantId == 11 && row.AgentId == client.AgentId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Active, false));
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Empty(await store.AdmitDueAsync(Budget, default));
        Assert.Null(await store.TakeClientPollAsync(11, client.AgentId, owner.Epoch, owner.ConnectionId, default));
        clock.Now = clock.Now.AddSeconds(settings.TimeoutSeconds + 6);
        Assert.Empty(await store.AdmitDueAsync(Budget, default));
        var state = Assert.Single((await store.ListAsync(11, new(), default)).Items);
        Assert.Equal(definition.SensorId, state.SensorId);
        Assert.Equal(SensorState.Unknown, state.State);
        Assert.Equal(SensorFailure.ExecutorUnavailable, state.Latest?.Failure);
        Assert.Equal(SensorOutcome.Up, state.LastKnownOutcome);
    }

    [Fact]
    public async Task Accepted_sensor_results_use_shared_occurrences_and_outbox_and_unknown_breaks_recovery()
    {
        var connection = await fixture.CreateOrchestratorDatabaseAsync();
        var dbOptions = new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options;
        await using var setup = new OrchestratorDbContext(dbOptions);
        // Outbox claims use the later of the database clock and the injected clock.
        var databaseNow = await setup.Database.SqlQuery<DateTimeOffset>($"""SELECT clock_timestamp() AS "Value" """)
            .SingleAsync();
        var clock = new FixtureClock { Now = databaseNow };
        await using var serviceProvider = new ServiceCollection().AddDbContext<OrchestratorDbContext>(
            builder => builder.UseNpgsql(connection))
            .BuildServiceProvider();
        var monitoring = new MonitoringStore(serviceProvider.GetRequiredService<IServiceScopeFactory>(), clock,
            new PublishedFlows(), new EmptyDirectory());
        var flowId = Guid.NewGuid();
        var starter = new SensorStore(setup, clock, monitoring);
        var settings = Settings with { Conditions = [new(SensorValidation.DefaultConditionId, "Health", PublishedFlowVersionId: flowId)] };
        var definition = await starter.CreateAsync(11, settings, Operator, default);
        clock.Now = Assert.Single((await starter.ListAsync(11, new(), default)).Items).NextPollUtc!.Value;
        var key = SensorMonitoringRule.Key(11, new(definition.SensorId, SensorValidation.DefaultConditionId, Settings.Source));
        var failed = new SensorProbeResult(SensorOutcome.Down, SensorFailure.UnexpectedStatus, new(HttpStatus: 503, TotalMilliseconds: 12));
        var succeeded = new SensorProbeResult(SensorOutcome.Up, SensorFailure.None, new(HttpStatus: 200, TotalMilliseconds: 9));
        async Task Poll(SensorProbeResult result)
        {
            await using var admission = new OrchestratorDbContext(dbOptions);
            var claim = Assert.Single(await new SensorStore(admission, clock, monitoring).AdmitDueAsync(Budget, default));
            await using var ingestion = new OrchestratorDbContext(dbOptions);
            Assert.True(await new SensorStore(ingestion, clock, monitoring).CompleteAsync(claim, result, clock.Now, default));
            clock.Now = clock.Now.AddMinutes(1);
        }
        await Poll(failed);
        await Poll(failed);
        Assert.Null((await monitoring.LoadSeriesAsync(key, default))!.Occurrence);
        await Poll(failed);
        var raised = (await monitoring.LoadSeriesAsync(key, default))!.Occurrence!;
        Assert.Equal(3, raised.RaisedEvidence.Sensor!.ConsecutiveCount);
        await Poll(failed);
        await Poll(failed);
        Assert.Single(await setup.MonitoringFlowOutbox.ToArrayAsync());
        var lease = Assert.Single(await monitoring.ClaimOutboxAsync(new(11, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default));
        var envelope = MonitoringCanonicalFlowEvent.Create(lease.Intent);
        Assert.Equal(flowId, envelope?.FlowVersionId);
        Assert.Null(envelope?.Data?.Sensor?.Origin.Source.AgentId);
        await Poll(succeeded);
        await Poll(SensorProbeRunner.Unknown(SensorFailure.ExecutorUnavailable));
        await Poll(succeeded);
        Assert.Null((await monitoring.LoadSeriesAsync(key, default))!.Occurrence!.EndedAtUtc);
        await Poll(succeeded);
        Assert.Equal(MonitoringClosureDisposition.Recovered, (await monitoring.LoadSeriesAsync(key, default))!.Occurrence!.ClosureDisposition);
        await Poll(failed);
        await Poll(failed);
        await Poll(failed);
        Assert.NotEqual(raised.OccurrenceId, (await monitoring.LoadSeriesAsync(key, default))!.Occurrence!.OccurrenceId);
        Assert.Equal(2, await setup.MonitoringFlowOutbox.CountAsync());
    }

    private async Task<DbContextOptions<OrchestratorDbContext>> DatabaseAsync() =>
        new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(await fixture.CreateOrchestratorDatabaseAsync()).Options;

    private sealed class FixtureClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class EmptyDirectory : IMonitoringClientDirectory
    {
        public Task<ImmutableArray<Guid>> GetEligibleAgentsAsync(int tenantId, CancellationToken cancellationToken) => Task.FromResult(ImmutableArray<Guid>.Empty);
        public Task<MonitoringEvidenceFence?> GetCurrentEvidenceAsync(ClientKey client, CancellationToken cancellationToken) =>
            Task.FromResult<MonitoringEvidenceFence?>(null);
    }

    private sealed class PublishedFlows : IMonitoringPublishedFlowProvider
    {
        public Task<bool> IsPublishedAsync(int tenantId, Guid flowVersionId, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<ImmutableArray<MonitoringPublishedFlowDto>> ListPublishedAsync(int tenantId, int maximumCount, CancellationToken cancellationToken) =>
            Task.FromResult(ImmutableArray<MonitoringPublishedFlowDto>.Empty);
    }
}
