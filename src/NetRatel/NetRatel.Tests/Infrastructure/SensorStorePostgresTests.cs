using System.Collections.Immutable;
using System.Text.Json;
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
    public async Task Editor_is_audited_but_cannot_replace_the_scheduled_principal_on_edit_or_resume()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new OrchestratorDbContext(await DatabaseAsync());
        var store = new SensorStore(db, new FixtureClock());
        var editor = new SensorAuthority("editor", "different-credential", """{"TenantId":11}""");
        var sensor = await store.CreateAsync(11, Settings, Operator, ct);
        var edited = await store.UpdateAsync(11, sensor.SensorId, new(sensor.Revision,
            Settings with { PollIntervalSeconds = 90, Conditions = [new(Guid.NewGuid(), "Availability", PublishedFlowVersionId: Guid.NewGuid())] }), editor, ct);
        Assert.Equal(Operator, await store.GetAuthorityAsync(11, sensor.SensorId, edited.Revision, ct));
        var paused = await store.SetEnabledAsync(11, sensor.SensorId, edited.Revision, false, editor, ct);
        var resumed = await store.SetEnabledAsync(11, sensor.SensorId, paused.Revision, true, editor, ct);
        Assert.Equal(Operator, await store.GetAuthorityAsync(11, sensor.SensorId, resumed.Revision, ct));
        Assert.Equal(3, await db.SensorAudits.CountAsync(row => row.ResourceId == sensor.SensorId && row.PrincipalId == editor.PrincipalId, ct));

        var transferred = await store.RebindAsync(11, sensor.SensorId, resumed.Revision, editor, false, ct);
        var (_, owner, flow) = await store.GetBindingsAsync(11, sensor.SensorId, ct);
        Assert.Equal((editor.PrincipalId, editor.IntegrationCredentialId), (owner.PrincipalId, owner.IntegrationCredentialId));
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(editor.DelegatedPolicyJson!),
            JsonSerializer.Deserialize<JsonElement>(owner.DelegatedPolicyJson!)));
        Assert.Equal(Operator, flow);
        var replay = await Assert.ThrowsAsync<SensorStoreException>(() =>
            store.RebindAsync(11, sensor.SensorId, resumed.Revision, editor, true, ct));
        Assert.Equal(SensorStoreFailure.Conflict, replay.Failure);
        await store.RebindAsync(11, sensor.SensorId, transferred.Revision, editor, true, ct);
        var reviewed = await store.GetBindingsAsync(11, sensor.SensorId, ct);
        Assert.Equal(editor with { DelegatedPolicyJson = null }, reviewed.Flow);
        Assert.True(await db.SensorAudits.AnyAsync(row => row.ResourceId == sensor.SensorId && row.Operation == "sensor.rebind_with_flow"
            && row.PrincipalId == editor.PrincipalId && row.Revision == reviewed.Definition.Revision, ct));
    }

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
        Assert.Equal(4, point.CompressedGapCount);
        Assert.Equal(0, point.DurationSampleCount);
        Assert.Null(point.AvailabilityPercent);
        Assert.Equal(0d, point.CoveragePercent);
        var overview = Assert.Single((await restarted.ListAsync(11, new(), default)).Items);
        Assert.Null(overview.Availability24Hours);
        Assert.Equal(0d, overview.Coverage24Hours);
    }

    [Fact]
    public async Task History_and_percentiles_use_exact_bounds_and_the_eligible_scheduled_population()
    {
        await using var db = new OrchestratorDbContext(await DatabaseAsync());
        var clock = new FixtureClock();
        var store = new SensorStore(db, clock);
        var sensor = await store.CreateAsync(11, Settings with { Enabled = false }, Operator, default);
        var from = clock.Now.AddHours(-2);
        var to = clock.Now;
        SensorPollRecord Poll(int minute, double? duration, SensorOutcome outcome = SensorOutcome.Up, SensorTrigger trigger = SensorTrigger.Scheduled)
        {
            var stamp = from.AddMinutes(minute);
            var failure = outcome switch
            {
                SensorOutcome.Down => SensorFailure.TimedOut,
                SensorOutcome.Unknown => SensorFailure.ExecutorUnavailable,
                _ => SensorFailure.None
            };
            var result = new SensorProbeResult(outcome, failure, new(TotalMilliseconds: duration));
            return new()
            {
                TenantId = 11, SensorId = sensor.SensorId, PollId = Guid.NewGuid(), DefinitionRevision = sensor.Revision,
                SourceKind = SensorSourceKind.Server, Trigger = trigger, SlotUtc = stamp, AdmittedAtUtc = stamp,
                DeadlineUtc = stamp.AddSeconds(10), LeaseId = Guid.NewGuid(), CompletedAtUtc = stamp, ObservedAtUtc = stamp,
                Outcome = outcome, TotalMilliseconds = duration, ResultJson = JsonSerializer.Serialize(result, SensorJsonContext.Default.SensorProbeResult)
            };
        }

        var first = Poll(0, 10);
        var latest = Poll(90, 0);
        var exclusiveEnd = Poll(120, 250);
        db.SensorPolls.AddRange(latest, Poll(-1, 250), first, Poll(10, 20), Poll(20, 30), Poll(30, 40), Poll(40, 100),
            Poll(91, null), Poll(92, 500, SensorOutcome.Down), Poll(93, null, SensorOutcome.Unknown),
            Poll(94, 600, trigger: SensorTrigger.Manual), exclusiveEnd);
        await db.SaveChangesAsync();

        var buckets = await store.AvailabilityAsync(11, sensor.SensorId, from, to, 2, default);
        Assert.Equal(from, buckets[0].FromUtc);
        Assert.Equal(buckets[0].ToExclusiveUtc, buckets[1].FromUtc);
        Assert.Equal(to, buckets[1].ToExclusiveUtc);
        Assert.Equal(5, buckets[0].DurationSampleCount);
        Assert.Equal(1, buckets[1].DurationSampleCount);
        Assert.Equal(0d, buckets[1].P95Milliseconds);
        var summary = Assert.Single(await store.AvailabilityAsync(11, sensor.SensorId, from, to, 1, default));
        Assert.Equal(6, summary.DurationSampleCount);
        Assert.Equal(0d, summary.LatestDurationMilliseconds);
        Assert.Equal(25d, summary.P50Milliseconds);
        Assert.Equal(85d, summary.P95Milliseconds);
        Assert.Equal(7, summary.Up);
        Assert.Equal(1, summary.Down);
        Assert.Equal(1, summary.Unknown);
        var overview = Assert.Single((await store.ListAsync(11, new(), default)).Items);
        Assert.Equal(8 * 100d / 9, overview.Availability24Hours);
        Assert.Equal(90d, overview.Coverage24Hours);
        var restricted = Assert.Single((await store.ListAsync(11, new(), default, historySensors: [])).Items);
        Assert.Null(restricted.Availability24Hours);
        Assert.Null(restricted.Coverage24Hours);
        Assert.Null(restricted.MonitoringFault);

        var page = await store.HistoryAsync(11, sensor.SensorId, from, to, null, 5, default);
        Assert.NotNull(page.BeforeOrdinal);
        var older = await store.HistoryAsync(11, sensor.SensorId, from, to, page.BeforeOrdinal, 10, default);
        var samples = page.Items.Concat(older.Items).ToArray();
        Assert.Contains(samples, row => row.Trigger == SensorTrigger.Manual);
        var ids = samples.Select(row => row.PollId).ToArray();
        Assert.Equal(10, ids.Distinct().Count());
        Assert.Contains(first.PollId, ids);
        Assert.DoesNotContain(exclusiveEnd.PollId, ids);
        var earlyBucket = await store.HistoryAsync(11, sensor.SensorId, buckets[0].FromUtc, buckets[0].ToExclusiveUtc, null, 5, default);
        Assert.Equal(5, earlyBucket.Items.Count);
        Assert.Contains(earlyBucket.Items, row => row.PollId == first.PollId);

        var beforeHistory = from.AddHours(-1);
        var empty = Assert.Single(await store.AvailabilityAsync(11, sensor.SensorId, beforeHistory.AddDays(-30), beforeHistory, 1, default));
        Assert.Null(empty.CoveragePercent);
        Assert.Null(empty.LatestDurationMilliseconds);
        await Assert.ThrowsAsync<SensorValidationException>(() => store.AvailabilityAsync(11, sensor.SensorId, from.AddDays(-30).AddSeconds(-1), from, 1, default));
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
        // Older Clients commit presence without sending a sensor capability frame.
        Assert.True(await db.ClientConnectionOwners.AnyAsync(row => row.Active && row.AgentId == client.AgentId));
        Assert.False(await store.SupportsClientSensorAsync(11, client.AgentId, SensorKind.Http, default));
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
        Assert.False(await store.CompleteAsync(lease with { TenantId = 12 }, success, clock.Now, default));
        Assert.False(await store.CompleteAsync(lease with { Source = new(SensorSourceKind.Client, Guid.NewGuid()) }, success, clock.Now, default));
        Assert.False(await store.CompleteAsync(lease with { ClientConnectionId = Guid.NewGuid() }, success, clock.Now, default));
        Assert.False(await store.CompleteAsync(lease with { ClientEpoch = owner.Epoch + 1 }, success, clock.Now, default));
        Assert.True(await store.CompleteAsync(lease, success, clock.Now, default));
        Assert.False(await store.CompleteAsync(lease, success, clock.Now, default));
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
        Assert.Equal(SensorFailure.ExecutorUnavailable, state.MonitoringFault);
        Assert.Equal(SensorOutcome.Up, state.LastKnownOutcome);
        Assert.True(await store.SupportsClientSensorAsync(11, client.AgentId, SensorKind.Http, default));

        now = DateTimeOffset.UtcNow;
        var reconnected = await ownerStore.ReserveAsync(new(client, Guid.NewGuid(), Guid.NewGuid(), 0, now,
            now.AddSeconds(30), now.AddMinutes(10), new("older-client", ["presence"], null)), default);
        var next = Assert.IsType<Reservation>(reconnected.Reservation).Owner;
        Assert.Equal(OwnershipDisposition.Accepted,
            (await ownerStore.CommitAsync(reconnected.Reservation!, new(next, 1, DateTimeOffset.UtcNow), default)).Disposition);
        Assert.False(await store.SupportsClientSensorAsync(11, client.AgentId, SensorKind.Http, default));
        clock.Now = DateTimeOffset.UtcNow;
        Assert.True(await store.AnnounceClientAsync(11, client.AgentId, next.Epoch, next.ConnectionId,
            SensorLimits.Capability(SensorKind.Tcp), "fixture", default));
        Assert.True(await store.SupportsClientSensorAsync(11, client.AgentId, SensorKind.Tcp, default));
        Assert.False(await store.SupportsClientSensorAsync(11, client.AgentId, SensorKind.Http, default));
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
        var receipt = new MonitoringIncidentReceiptDto("fixture-incident", "INC-ABC-DEF-GHJ", "https://support.example.test/incidents/fixture");
        var flowRun = Guid.NewGuid();
        Assert.True(await monitoring.CompleteOutboxAsync(new(lease, MonitoringOutboxStatus.Completed,
            new(flowRun, MonitoringFlowOutcomeKind.PartiallySucceeded, clock.Now, Receipt: receipt)
            {
                ActionResults = new(2, 1, 1, 0)
            }), default));
        var linked = Assert.Single(await starter.ActiveAlertsAsync(11, definition.SensorId, includeFlow: true, default));
        Assert.Equal(raised.OccurrenceId, linked.OccurrenceId);
        Assert.Equal(SensorValidation.DefaultConditionId, linked.ConditionId);
        Assert.Equal(flowRun, linked.FlowRunId);
        Assert.Equal(receipt.TrackingNumber, linked.TrackingNumber);
        Assert.Equal(receipt.IncidentUrl, linked.IncidentUrl);
        var replacement = Guid.NewGuid();
        var edited = await starter.UpdateAsync(11, definition.SensorId, new(definition.Revision, settings with
        {
            Conditions = [settings.Conditions.Single() with { PublishedFlowVersionId = replacement }]
        }), new("fixture-editor", null), default);
        var repaired = await starter.RebindAsync(11, definition.SensorId, edited.Revision, new("other-probe-owner", null), false, default);
        clock.Now = Assert.Single((await starter.ListAsync(11, new(), default)).Items).NextPollUtc!.Value;
        await Poll(failed);
        var retained = Assert.Single(await starter.ActiveAlertsAsync(11, repaired.SensorId, includeFlow: true, default));
        Assert.Equal(raised.OccurrenceId, retained.OccurrenceId);
        Assert.Equal(receipt.TrackingNumber, retained.TrackingNumber);
        Assert.Single(await setup.MonitoringFlowOutbox.ToArrayAsync());
        await Poll(succeeded);
        await Poll(SensorProbeRunner.Unknown(SensorFailure.ExecutorUnavailable));
        await Poll(succeeded);
        Assert.Null((await monitoring.LoadSeriesAsync(key, default))!.Occurrence!.EndedAtUtc);
        await Poll(succeeded);
        Assert.Equal(MonitoringClosureDisposition.Recovered, (await monitoring.LoadSeriesAsync(key, default))!.Occurrence!.ClosureDisposition);
        Assert.Empty(await starter.ActiveAlertsAsync(11, definition.SensorId, includeFlow: true, default));
        await Poll(failed);
        await Poll(failed);
        await Poll(failed);
        var later = Assert.Single(await starter.ActiveAlertsAsync(11, definition.SensorId, includeFlow: true, default));
        Assert.NotEqual(raised.OccurrenceId, later.OccurrenceId);
        var newRule = (await monitoring.LoadSeriesAsync(key, default))!.Occurrence!.PinnedRule;
        Assert.Equal(replacement, newRule.PublishedFlowVersionId);
        Assert.Equal(Operator.PrincipalId, newRule.ExecutionPrincipalId);
        Assert.Null(later.TrackingNumber);
        Assert.Null(later.IncidentUrl);
        Assert.Equal(2, await setup.MonitoringFlowOutbox.CountAsync());
    }

    [Fact]
    [Trait("category", "manual-integration")]
    public async Task Bounded_scheduler_drains_a_synchronized_burst_and_fences_reassigned_work()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = await DatabaseAsync();
        var clock = new FixtureClock();
        await using var setup = new OrchestratorDbContext(options);
        var starter = new SensorStore(setup, clock);
        var budget = new SensorPollBudget(8, 4, 2, 4, 8);
        const int count = 64;
        var settings = new SensorSettings("Burst", new(SensorSourceKind.Server), new TcpSensorTarget("probe.example.test", 443));
        for (var index = 0; index < count; index++)
            await starter.CreateAsync(11 + index % 2, settings with
            {
                Name = $"Probe {index}", Target = new TcpSensorTarget($"probe-{index % 8}.example.test", 443)
            }, Operator, ct);

        // Align only the first due slot to simulate a restart with outstanding work.
        await setup.Sensors.ExecuteUpdateAsync(update => update.SetProperty(row => row.NextSlotUtc, clock.Now), ct);
        setup.ChangeTracker.Clear();
        async Task<SensorPollLease[]> ClaimAsync()
        {
            await using var replica = new OrchestratorDbContext(options);
            return await new SensorStore(replica, clock).AdmitDueAsync(budget, ct);
        }
        var success = new SensorProbeResult(SensorOutcome.Up, SensorFailure.None, new(TotalMilliseconds: 5, ConnectMilliseconds: 4));
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var started = System.Diagnostics.Stopwatch.StartNew();
        var cpu = process.TotalProcessorTime;
        var seen = new HashSet<Guid>();
        var peak = 0;
        while (seen.Count < count)
        {
            var leases = (await Task.WhenAll(ClaimAsync(), ClaimAsync())).SelectMany(batch => batch).ToList();
            Assert.NotEmpty(leases);
            var more = await ClaimAsync();
            leases.AddRange(more);
            var active = await setup.SensorPolls.AsNoTracking().Where(row => row.CompletedAtUtc == null).ToListAsync(ct);
            Assert.Equal(leases.Count, active.Count);
            Assert.InRange(active.Count, 1, budget.Global);
            Assert.All(active.GroupBy(row => row.TenantId), group => Assert.True(group.Count() <= budget.PerTenant));
            Assert.All(active.GroupBy(row => row.TargetLabel), group => Assert.True(group.Count() <= budget.PerTarget));
            peak = Math.Max(peak, active.Count);
            if (active.Count == budget.Global) Assert.Empty(await ClaimAsync());
            foreach (var lease in leases)
            {
                Assert.True(seen.Add(lease.SensorId));
                await using var db = new OrchestratorDbContext(options);
                Assert.True(await new SensorStore(db, clock).CompleteAsync(lease, success, clock.Now, ct));
            }
        }
        started.Stop();
        process.Refresh();
        Assert.Equal(budget.Global, peak);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Durable scheduler, {seen.Count} samples, {peak} active, {started.Elapsed.TotalSeconds:F3} s, " +
            $"{seen.Count / started.Elapsed.TotalSeconds:F2} samples/s, test process CPU {(process.TotalProcessorTime - cpu).TotalSeconds:F3} s, " +
            $"peak working set {process.PeakWorkingSet64} bytes.");
        Assert.Equal(count, await setup.SensorPolls.CountAsync(row => row.Trigger == SensorTrigger.Scheduled && row.CompletedAtUtc != null, ct));
        var sensor = await setup.Sensors.AsNoTracking().FirstAsync(row => row.TenantId == 11, ct);
        Assert.True(await starter.RequestRunAsync(11, sensor.SensorId, sensor.Revision, Operator, ct));
        Assert.False(await starter.RequestRunAsync(11, sensor.SensorId, sensor.Revision, Operator, ct));
        var manual = Assert.Single(await ClaimAsync());
        Assert.Equal(SensorTrigger.Manual, (await setup.SensorPolls.AsNoTracking().SingleAsync(row => row.PollId == manual.PollId, ct)).Trigger);
        Assert.Equal(sensor.NextSlotUtc, (await setup.Sensors.AsNoTracking().SingleAsync(row => row.SensorId == sensor.SensorId, ct)).NextSlotUtc);
        await starter.UpdateAsync(11, sensor.SensorId, new(sensor.Revision, settings with
        {
            Source = new(SensorSourceKind.Client, Guid.NewGuid())
        }), Operator, ct);
        Assert.False(await starter.CompleteAsync(manual, success, clock.Now, ct));

        // Exhaust the Server slots at the next tick, then let outstanding deadlines expire.
        clock.Now = sensor.NextSlotUtc!.Value;
        var occupied = await ClaimAsync();
        Assert.Equal(budget.ServerSlots, occupied.Length);
        var paused = occupied[0];
        await starter.SetEnabledAsync(paused.TenantId, paused.SensorId, paused.Revision, false, Operator, ct);
        Assert.False(await starter.CompleteAsync(paused, success, clock.Now, ct));
        clock.Now = clock.Now.AddSeconds(30);
        Assert.Empty(await ClaimAsync());
        Assert.True(await setup.SensorScheduleGaps.AnyAsync(ct));
        Assert.False(await starter.CompleteAsync(occupied[1], success, clock.Now, ct));
        Assert.False(await setup.Jobs.AnyAsync(ct));
        Assert.False(await setup.JobRuns.AnyAsync(ct));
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
