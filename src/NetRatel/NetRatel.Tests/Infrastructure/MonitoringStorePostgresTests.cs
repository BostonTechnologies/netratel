using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Akka.Actor;
using Akka.Hosting;
using NetRatel.Akka.Hosting;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Akka.Monitoring;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Notifications;
using NetRatel.Application.Presence;
using NetRatel.Application.Telemetry;
using NetRatel.Infrastructure.Notifications;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class MonitoringStorePostgresTests(PostgreSqlPersistenceFixture fixture)
{
    [Fact]
    public async Task Scoped_alert_queries_enforce_current_client_scope_before_returning_counts_and_events()
    {
        await using var rig = await CreateRigAsync();
        await FireAsync(rig);
        var tenant = rig.Client.TenantId;
        var query = new MonitoringQueryDto(tenant, View: MonitoringView.All, MaximumCount: 1);
        var granted = new MonitoringResourceFilter([rig.Client.AgentId], []);
        var excluded = new MonitoringResourceFilter([Guid.NewGuid()], []);
        var store = (MonitoringStore)rig.Store;
        var series = await store.ReadTenantSeriesAsync(query, null, default, granted);
        series.MatchingCount.Should().Be(1);
        Assert.Equal(rig.Client.AgentId, Assert.Single(series.Items).Series.AgentId);
        series.NextCursor.Should().BeNull();
        (await store.ReadTenantSeriesAsync(query, null, default, excluded)).MatchingCount.Should().Be(0);
        (await store.ReadTenantEventsAsync(query, null, default, granted)).Items.Should().ContainSingle();
        var withheld = await store.ReadTenantEventsAsync(query, null, default, excluded);
        withheld.MatchingCount.Should().Be(0);
        withheld.Items.Should().BeEmpty();
        withheld.Audits.Should().BeEmpty();
    }

    [Fact]
    public async Task New_occurrence_atomically_pins_authoritative_tenant_identity_into_outbox_and_never_renames_it_on_retry()
    {
        await using var rig = await CreateRigAsync(flow: true);
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Tenants.Add(new() { Id = rig.Client.TenantId, Name = "Example tenant" });
            db.Tenants.Add(new() { Id = rig.Client.TenantId + 1, Name = "Other tenant" });
            var agent = await db.Agents.SingleAsync();
            agent.Name = "backup-01"; agent.FriendlyName = "Example backup";
            agent.DeviceInfoJson = "{\"hostName\":\"backup-01\"}";
            await db.SaveChangesAsync();
        }
        await FireAsync(rig);
        var original = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        var pinned = original.Occurrence!.Presentation!;
        pinned.TenantName.Should().Be("Example tenant"); pinned.ClientName.Should().Be("Example backup");
        pinned.Hostname.Should().Be("backup-01"); pinned.Details.Should().NotContain("Other tenant");
        var before = JsonSerializer.Serialize(pinned);
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var agent = await db.Agents.SingleAsync(); agent.Name = "renamed"; agent.FriendlyName = "Renamed backup";
            (await db.Tenants.SingleAsync(x => x.Id == rig.Client.TenantId)).Name = "Renamed tenant";
            await db.SaveChangesAsync();
            var intent = JsonSerializer.Deserialize<MonitoringOutboxIntent>((await db.MonitoringFlowOutbox.SingleAsync()).IntentJson)!;
            JsonSerializer.Serialize(intent.Presentation).Should().Be(before);
        }
        var acknowledged = await rig.Store.OperateOccurrenceAsync(new(rig.Key, original.Occurrence.OccurrenceId, Guid.NewGuid(), "Investigating",
            original.StateRevision, 1, original.OperatorRevision), clear: false, default);
        acknowledged.Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        JsonSerializer.Serialize(acknowledged.State!.Occurrence!.Presentation).Should().Be(before);
        (await rig.Store.ReadTenantEventsAsync(rig.Client.TenantId, 20, null, default)).Items
            .Should().OnlyContain(item => item.Presentation == pinned);
        var lease = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Single();
        JsonSerializer.Serialize(lease.Intent.Presentation).Should().Be(before);
    }

    /// <summary>Real provider persistence with deterministic unit clocks; this is not the physical DriveInfo stimulus proof.</summary>
    [Fact]
    public async Task Genuine_disk_collection_marker_survives_provider_restart_and_cached_frames_cannot_complete_or_rearm_hold()
    {
        await using var rig = await CreateRigAsync();
        var rule = rig.Rule with
        {
            RuleId = Guid.NewGuid(), Name = "genuine disk collections", BreachHold = TimeSpan.FromSeconds(30),
            RecoveryHold = TimeSpan.FromSeconds(30), FreshnessBudget = TimeSpan.FromMinutes(1),
            Condition = new(MonitoringMetricKind.DiskFreeSpace, MonitoringNumericUnit.Bytes, 200, 500, null, null, [],
                new([], ["/snap/*", "/cache/*"], [], []))
        };
        (await rig.Provider.GetRequiredService<IMonitoringConfigurationStore>().SaveRuleAsync(
            new(rule, 1, Guid.NewGuid(), "disk sample regression"), default)).Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        var configurations = rig.Provider.GetRequiredService<IMonitoringConfigurationStore>();
        var persistedRule = (await configurations.GetAsync(rule.TenantId, default)).Rules.Single(item => item.RuleId == rule.RuleId);
        persistedRule.Condition.DiskPolicy!.ExcludeMounts.Should().Equal("/cache/*", "/snap/*");
        MonitoringContractValidator.EvaluationFingerprint(persistedRule).Should().Be(MonitoringContractValidator.EvaluationFingerprint(rule));
        var key = new MonitoringSeriesKey(rig.Client.TenantId, rule.RuleId, rig.Client.AgentId, "disk:/");
        var state = rig.Evaluator.CreateInitial(key, rule);
        MonitoringObservationDto Sample(ulong sequence, MonitoringDiskCollectionStamp stamp) =>
            new(key, new(rig.Fence.ConnectionEpoch, sequence), rig.Fence.EvidenceStreamId,
                stamp.CollectedAtUtc, rig.Time.GetUtcNow(), true, true, 100, DiskCollection: stamp);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var firstStamp = new MonitoringDiskCollectionStamp(Guid.NewGuid(), rig.Time.GetUtcNow(), new string('A', 64));
        var first = rig.Evaluator.Evaluate(state, rule, Sample(1, firstStamp), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        first.State.Phase.Should().Be(MonitoringPhase.Pending);
        (await rig.Store.CommitAsync(new(first, 2, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        var copied = rig.Evaluator.Evaluate(first.State, rule, Sample(2, firstStamp), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        copied.State.LatestEvidence.Should().Be(first.State.LatestEvidence);
        copied.State.WindowStartedAtUtc.Should().Be(first.State.WindowStartedAtUtc);
        copied.State.WindowStartedObservedAtUtc.Should().Be(first.State.WindowStartedObservedAtUtc);
        copied.Events.Should().BeEmpty(); copied.Outbox.Should().BeEmpty();
        // Another replica is holding a configuration read fence. Updating an existing
        // series without history/capacity effects must not require exclusive tenant access.
        await using (var peer = new Npgsql.NpgsqlConnection(rig.Connection))
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await peer.OpenAsync(budget.Token);
            await using var read = await peer.BeginTransactionAsync(budget.Token);
            await using var fence = new Npgsql.NpgsqlCommand(
                """SELECT "Revision" FROM "MonitoringTenantConfigurations" WHERE "TenantId"=@tenant FOR SHARE""", peer, read);
            fence.Parameters.AddWithValue("tenant", rig.Client.TenantId);
            Assert.NotNull(await fence.ExecuteScalarAsync(budget.Token));
            (await rig.Store.CommitAsync(new(copied, 2, rig.Fence), budget.Token)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        }

        await using var restarted = CreateProvider(rig.Connection, rig.Directory, rig.Time);
        var store = restarted.GetRequiredService<IMonitoringStore>();
        var durable = (await store.LoadSeriesAsync(key, default))!;
        durable.LastDiskCollection.Should().Be(firstStamp);
        durable.LatestEvidence.Should().Be(first.State.LatestEvidence);
        durable.WindowStartedObservedAtUtc.Should().Be(first.State.WindowStartedObservedAtUtc);
        durable.Cursor!.Sequence.Should().Be(2);
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        var secondStamp = new MonitoringDiskCollectionStamp(Guid.NewGuid(), rig.Time.GetUtcNow(), new string('B', 64));
        var raised = rig.Evaluator.Evaluate(durable, rule, Sample(3, secondStamp), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        raised.State.Phase.Should().Be(MonitoringPhase.Firing); raised.Events.Should().ContainSingle();
        (await store.CommitAsync(new(raised, 2, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        var occurrence = raised.State.Occurrence!.OccurrenceId;
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var cleared = rig.Evaluator.Clear(raised.State, rule, Guid.NewGuid(), "cached samples must not rearm");
        (await store.CommitAsync(new(cleared, 2), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        durable = (await store.LoadSeriesAsync(key, default))!;
        durable.LastDiskCollection.Should().Be(secondStamp);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        var afterClear = rig.Evaluator.Evaluate(durable, rule, Sample(4, secondStamp), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        afterClear.State.Phase.Should().Be(MonitoringPhase.Cleared);
        afterClear.State.EvidenceQuality.Should().Be(MonitoringEvidenceQuality.Unknown);
        afterClear.State.Occurrence!.OccurrenceId.Should().Be(occurrence);
        afterClear.State.WindowStartedAtUtc.Should().BeNull();
        afterClear.Events.Should().BeEmpty(); afterClear.Outbox.Should().BeEmpty();
        (await store.CommitAsync(new(afterClear, 2, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        await using var scope = restarted.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        (await db.MonitoringOccurrences.CountAsync(row => row.RuleId == rule.RuleId)).Should().Be(1);
        (await db.MonitoringEvents.CountAsync(row => row.OccurrenceId == occurrence)).Should().Be(2);
        var oldPinnedEvidence = JsonSerializer.Serialize(durable.Occurrence!.RaisedEvidence);
        var policyEdit = persistedRule with { Revision = 2, EvaluationRevision = 2,
            Condition = persistedRule.Condition with { DiskPolicy = new([], ["/snap/*", "/cache/*", "/scratch/*"], [], []) } };
        Func<Task> noReset = async () => await configurations.SaveRuleAsync(new(policyEdit, 2, Guid.NewGuid(), "edit disk exclusions"), default);
        await noReset.Should().ThrowAsync<ArgumentException>();
        (await configurations.SaveRuleAsync(new(policyEdit, 2, Guid.NewGuid(), "edit disk exclusions",
            MonitoringConditionResetPolicy.SuspendOccurrenceAndRequireNewWindow), default)).Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        var reset = (await store.LoadSeriesAsync(key, default))!;
        reset.EvaluationRevision.Should().Be(2);
        reset.WindowStartedAtUtc.Should().BeNull();
        JsonSerializer.Serialize(reset.Occurrence!.RaisedEvidence).Should().Be(oldPinnedEvidence);
        reset.Occurrence.PinnedRule.Condition.DiskPolicy!.ExcludeMounts.Should().NotContain("/scratch/*");
    }

    [Fact]
    public async Task Migration_and_concurrent_episode_commit_have_one_atomic_winner_and_scoped_history()
    {
        await using var rig = await CreateRigAsync(flow: true);
        await using (var scope = rig.Provider.CreateAsyncScope())
            scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.HasPendingModelChanges().Should().BeFalse();
        var initial = rig.Evaluator.CreateInitial(rig.Key, rig.Rule);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var first = rig.Evaluator.Evaluate(initial, rig.Rule, rig.Observation(1), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        (await rig.Store.CommitAsync(new(first, 1, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var raised = rig.Evaluator.Evaluate(first.State, rig.Rule, rig.Observation(2), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        var outcomes = await Task.WhenAll(rig.Store.CommitAsync(new(raised, 1, rig.Fence), default), rig.Store.CommitAsync(new(raised, 1, rig.Fence), default));
        outcomes.Count(result => result.Disposition == MonitoringStoreWriteDisposition.Stored).Should().Be(1);
        outcomes.Count(result => result.Disposition == MonitoringStoreWriteDisposition.Conflict).Should().Be(1);
        await using var scope2 = rig.Provider.CreateAsyncScope();
        var db = scope2.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        (await db.MonitoringOccurrences.CountAsync()).Should().Be(1);
        (await db.MonitoringEvents.CountAsync()).Should().Be(1);
        (await db.MonitoringFlowOutbox.CountAsync()).Should().Be(1);
        var mirror = await db.OutboxMessages.SingleAsync();
        mirror.Id.Should().Be(raised.Events.Single().EventId);
        mirror.Type.Should().StartWith(MonitoringLimits.NotificationEventPrefix);
        (await rig.Store.ReadTenantEventsAsync(rig.Client.TenantId + 1, 20, null, default)).Items.Should().BeEmpty();
        (await rig.Store.ReadTenantSummaryAsync(rig.Client.TenantId, default)).ActiveOccurrences.Should().Be(1);
        var acknowledgement = rig.Evaluator.Acknowledge(raised.State, rig.Rule, Guid.NewGuid());
        (await rig.Store.CommitAsync(new(acknowledgement, 0), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Conflict);
        (await db.MonitoringAudits.CountAsync()).Should().Be(1, "only the configuration audit exists after a rejected mutation");
    }

    [Fact]
    public async Task Lease_reclaim_preserves_action_identity_and_rejects_stale_worker_completion()
    {
        await using var rig = await CreateRigAsync(flow: true);
        var firing = await FireAsync(rig);
        var first = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 10, TimeSpan.FromSeconds(1)), default)).Single();
        rig.Time.Advance(TimeSpan.FromSeconds(2));
        await using var restarted = CreateProvider(rig.Connection, rig.Directory, rig.Time);
        var store = restarted.GetRequiredService<IMonitoringStore>();
        var second = (await store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 10, TimeSpan.FromMinutes(1)), default)).Single();
        second.OutboxId.Should().Be(first.OutboxId);
        second.Intent.StableFlowDispatchKey.Should().Be(first.Intent.StableFlowDispatchKey);
        second.LeaseFence.Should().BeGreaterThan(first.LeaseFence);
        var outcome = new MonitoringFlowOutcomeDto(Guid.NewGuid(), MonitoringFlowOutcomeKind.Succeeded, rig.Time.GetUtcNow());
        (await store.CompleteOutboxAsync(new(first, MonitoringOutboxStatus.Completed, outcome), default)).Should().BeFalse();
        (await store.CompleteOutboxAsync(new(second, MonitoringOutboxStatus.Completed, outcome), default)).Should().BeTrue();
        (await store.CompleteOutboxAsync(new(second, MonitoringOutboxStatus.Completed, outcome), default)).Should().BeFalse();
        var state = await store.LoadSeriesAsync(rig.Key, default);
        state!.Occurrence!.OccurrenceId.Should().Be(firing.Occurrence!.OccurrenceId);
        state.Occurrence.FlowOutcome.Should().Be(outcome);
        (await store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 10, TimeSpan.FromMinutes(1)), default)).Should().BeEmpty();
    }

    private sealed class DelayedMonitoringRegion(IActorRef actor) : IRequiredActor<ClientMonitoringRegion>
    {
        public IActorRef ActorRef => actor;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IActorRef> GetAsync(CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return actor;
        }
    }

    [Fact]
    public async Task Registration_commits_before_actor_delay_and_survives_lost_ack_and_late_close()
    {
        await using var rig = await CreateRigAsync();
        var ct = TestContext.Current.CancellationToken;
        var system = ActorSystem.Create("evidence-reconnect");
        var region = new DelayedMonitoringRegion(system.ActorOf(ClientMonitoringRouterActor.Props(rig.Store,
            rig.Provider.GetRequiredService<IMonitoringConfigurationStore>(), rig.Directory, rig.Time)));
        var runtime = new AkkaMonitoringRuntime(region, rig.Store, TimeSpan.FromSeconds(3));
        try
        {
            var next = (await runtime.ReserveEvidenceRegistrationAsync(rig.Client, rig.Fence.ConnectionId,
                rig.Fence.ConnectionEpoch, Guid.NewGuid(), ct))!;
            rig.Directory.Current = next;
            var begin = runtime.BeginEvidenceStreamAsync(next, ct);
            await region.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(begin.IsCompleted);
            rig.Time.Advance(TimeSpan.FromSeconds(6));
            region.Resume.SetResult();
            Assert.Equal(MonitoringInputDisposition.Accepted, (await begin).Disposition);
            Assert.Equal(MonitoringInputDisposition.StaleEvidence, (await runtime.EndEvidenceStreamAsync(rig.Fence, ct)).Disposition);
            var sample = rig.Telemetry(1) with { Fence = next };
            Assert.Equal(MonitoringInputDisposition.Accepted, (await runtime.RecordTelemetryAsync(sample, ct)).Disposition);
            var committed = Assert.Single(await rig.Store.LoadClientAsync(rig.Client, ct));
            Assert.Equal(MonitoringInputDisposition.Duplicate, (await runtime.RecordTelemetryAsync(sample, ct)).Disposition);
            Assert.Equal(committed.StateRevision, Assert.Single(await rig.Store.LoadClientAsync(rig.Client, ct)).StateRevision);
            // One missing sequence is a gap. No old frame is replayed to fill it.
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            var last = await runtime.RecordTelemetryAsync(rig.Telemetry(3) with { Fence = next }, ct);
            Assert.Equal(MonitoringInputDisposition.Accepted, last.Disposition);
            Assert.Equal(3UL, Assert.Single(await rig.Store.LoadClientAsync(rig.Client, ct)).Cursor!.Sequence);

            // Loss without a close. A surviving API has its own actors and uses the
            // shared database to admit a new epoch, whose sequence starts at one.
            await system.Terminate();
            await rig.ReconnectCommittedOwnerAsync(beginStream: false);
            var survivor = ActorSystem.Create("evidence-survivor");
            try
            {
                var ready = new DelayedMonitoringRegion(survivor.ActorOf(ClientMonitoringRouterActor.Props(rig.Store,
                    rig.Provider.GetRequiredService<IMonitoringConfigurationStore>(), rig.Directory, rig.Time)));
                ready.Resume.SetResult();
                var replacement = new AkkaMonitoringRuntime(ready, rig.Store, TimeSpan.FromSeconds(3));
                Assert.Equal(MonitoringInputDisposition.Accepted, (await replacement.BeginEvidenceStreamAsync(rig.Fence, ct)).Disposition);
                Assert.Equal(MonitoringInputDisposition.StaleEvidence, (await replacement.EndEvidenceStreamAsync(next, ct)).Disposition);
                Assert.Equal(MonitoringInputDisposition.StaleEvidence, (await replacement.RecordTelemetryAsync(sample, ct)).Disposition);
                Assert.Equal(MonitoringInputDisposition.Accepted, (await replacement.RecordTelemetryAsync(rig.Telemetry(1), ct)).Disposition);
                Assert.Equal(rig.Observation(1).Cursor, Assert.Single(await rig.Store.LoadClientAsync(rig.Client, ct)).Cursor);
            }
            finally { await survivor.Terminate(); }
        }
        finally { region.Resume.TrySetResult(); await system.Terminate(); }
    }

    [Fact]
    public async Task Old_delayed_begin_cannot_overwrite_new_same_epoch_registration_and_old_end_is_rejected()
    {
        await using var rig = await CreateRigAsync();
        var old = (await rig.Store.ReserveEvidenceRegistrationAsync(rig.Client, rig.Fence.ConnectionId,
            rig.Fence.ConnectionEpoch, Guid.NewGuid(), default))!;
        // The old process has reserved its ordinal but its physical Begin is delayed. A genuinely independent directory models replica B.
        var otherDirectory = new TestMonitoringDirectory { Client = rig.Client };
        await using var otherProvider = CreateProvider(rig.Connection, otherDirectory, rig.Time);
        var other = otherProvider.GetRequiredService<IMonitoringStore>();
        var current = (await other.ReserveEvidenceRegistrationAsync(rig.Client, rig.Fence.ConnectionId,
            rig.Fence.ConnectionEpoch, Guid.NewGuid(), default))!;
        current.RegistrationOrdinal.Should().BeGreaterThan(old.RegistrationOrdinal);
        otherDirectory.Current = current;
        (await other.BeginEvidenceStreamAsync(current, default)).Should().BeTrue();
        rig.Directory.Current = old;
        (await rig.Store.BeginEvidenceStreamAsync(old, default)).Should().BeFalse();
        (await rig.Store.EndEvidenceStreamAsync(old, default)).Should().BeFalse();
        (await other.BeginEvidenceStreamAsync(current, default)).Should().BeTrue();
        var state = rig.Evaluator.CreateInitial(rig.Key, rig.Rule);
        var invalid = rig.Evaluator.Evaluate(state, rig.Rule, rig.Observation(1) with { EvidenceStreamId = old.EvidenceStreamId },
            rig.Fence.ConnectionEpoch, old.EvidenceStreamId, []);
        (await rig.Store.CommitAsync(new(invalid, 1, old), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.StaleEvidence);
    }

    [Fact]
    public async Task Pending_registration_cancelled_before_Begin_commit_preserves_old_durable_stream_and_ingress()
    {
        await using var rig = await CreateRigAsync();
        var pending = (await rig.Store.ReserveEvidenceRegistrationAsync(rig.Client, rig.Fence.ConnectionId,
            rig.Fence.ConnectionEpoch, Guid.NewGuid(), default))!;
        rig.Directory.Current = pending;
        await using var blocker = new Npgsql.NpgsqlConnection(rig.Connection); await blocker.OpenAsync();
        await using var held = await blocker.BeginTransactionAsync();
        await using (var command = new Npgsql.NpgsqlCommand("SELECT * FROM \"MonitoringEvidenceStreams\" WHERE \"TenantId\"=@tenant AND \"AgentId\"=@agent FOR UPDATE", blocker, held))
        {
            command.Parameters.AddWithValue("tenant", rig.Client.TenantId); command.Parameters.AddWithValue("agent", rig.Client.AgentId);
            await using var read = await command.ExecuteReaderAsync(); (await read.ReadAsync()).Should().BeTrue();
        }
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cancel = new CancellationTokenSource();
        var begin = rig.Store.BeginEvidenceStreamAsync(pending, cancel.Token);
        try
        {
            await using var observer = new Npgsql.NpgsqlConnection(rig.Connection); await observer.OpenAsync(budget.Token);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            while (true)
            {
                await using var command = new Npgsql.NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname=@database AND cardinality(pg_blocking_pids(pid))>0 AND query LIKE '%MonitoringEvidenceStreams%')", observer);
                command.Parameters.AddWithValue("database", observer.Database);
                if ((bool)(await command.ExecuteScalarAsync(budget.Token))!) break;
                begin.IsCompleted.Should().BeFalse(); await timer.WaitForNextTickAsync(budget.Token);
            }
            await using var inspect = rig.Provider.CreateAsyncScope();
            var row = await inspect.ServiceProvider.GetRequiredService<OrchestratorDbContext>().MonitoringEvidenceStreams.AsNoTracking().SingleAsync(budget.Token);
            row.Active.Should().BeTrue(); row.EvidenceStreamId.Should().Be(rig.Fence.EvidenceStreamId);
            row.CommittedRegistrationOrdinal.Should().Be(rig.Fence.RegistrationOrdinal);
            cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await begin);
        }
        finally
        {
            cancel.Cancel(); await held.RollbackAsync();
            try { await begin; } catch (OperationCanceledException) { cancel.IsCancellationRequested.Should().BeTrue(); }
        }
        (await rig.Store.EndEvidenceStreamAsync(pending, default)).Should().BeFalse();
        var initial = rig.Evaluator.CreateInitial(rig.Key, rig.Rule);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var admitted = rig.Evaluator.Evaluate(initial, rig.Rule, rig.Observation(1), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        (await rig.Store.CommitAsync(new(admitted, 1, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New_epoch_fences_old_ingress_and_preserves_only_durably_admitted_occurrences(bool legacy)
    {
        await using var rig = await CreateRigAsync(flow: true);
        var firing = await FireAsync(rig);
        if (legacy) await UseLegacyOutboxIntentsAsync(rig.Provider);
        var ownership = rig.Provider.GetRequiredService<IClientConnectionEpochStore>();
        var candidate = (await ownership.ReserveAsync(new(rig.Client, Guid.NewGuid(), Guid.NewGuid(), 0,
            rig.Time.GetUtcNow(), rig.Time.GetUtcNow().AddSeconds(30), rig.Time.GetUtcNow().AddMinutes(10),
            new("replacement", [], null)), default)).Reservation!;
        candidate.Owner.Epoch.Should().BeGreaterThan(rig.Fence.ConnectionEpoch);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var old = rig.Evaluator.Evaluate(firing, rig.Rule, rig.Observation(3), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        (await rig.Store.CommitAsync(new(old, 1, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored,
            "reservation alone must not fence a valid committed owner");
        var eligible = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 10, TimeSpan.FromSeconds(1)), default)).Single();
        eligible.Intent.OccurrenceId.Should().Be(firing.Occurrence!.OccurrenceId);
        (await ownership.CommitAsync(candidate, new(candidate.Owner, 1, rig.Time.GetUtcNow()), default)).Disposition.Should().Be(OwnershipDisposition.Accepted);
        rig.Time.Advance(TimeSpan.FromSeconds(2));
        var after = rig.Evaluator.Evaluate(old.State, rig.Rule, rig.Observation(4), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        (await rig.Store.CommitAsync(new(after, 1, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.StaleEvidence);
        var retried = await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 10, TimeSpan.FromMinutes(1)), default);
        if (legacy) retried.Should().BeEmpty();
        else retried.Single().Intent.Should().BeEquivalentTo(eligible.Intent);
        (await rig.Store.LoadSeriesAsync(rig.Key, default))!.Cursor!.Sequence.Should().Be(3);
    }

    [Fact]
    public async Task Legacy_notification_reads_and_mutations_cannot_touch_monitoring_mirror_or_episode()
    {
        await using var rig = await CreateRigAsync();
        var firing = await FireAsync(rig);
        await using var scope = rig.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var service = new NetRatelNotificationService(db, new NetRatelNotificationDisplaySanitizer(new TestDisplayNames()));
        var eventId = firing.Occurrence!.RaisedEventId;
        (await service.GetByIdAsync(eventId, "foreign-audit-reader", default)).Should().BeNull();
        (await service.GetSummaryAsync("foreign-audit-reader", default)).TotalCount.Should().Be(0);
        (await service.GetUnreadErrorsAsync("foreign-audit-reader", 100, default)).Should().BeEmpty();
        (await service.MarkReadAsync("foreign-audit-reader", [eventId], default)).Should().Be(0);
        Func<Task> retry = () => service.RetryAsync(eventId, default);
        Func<Task> disable = () => service.DisableAsync(eventId, default);
        await retry.Should().ThrowAsync<InvalidOperationException>();
        await disable.Should().ThrowAsync<InvalidOperationException>();
        (await db.OutboxReadReceipts.CountAsync()).Should().Be(0);
        (await rig.Store.LoadSeriesAsync(rig.Key, default))!.Occurrence!.EndedAtUtc.Should().BeNull();
        (await db.OutboxMessages.SingleAsync()).Status.Should().Be(OutboxStatuses.Published);
    }

    [Fact]
    public async Task Retention_preserves_latest_closed_occurrence_and_next_sample_remains_accepted()
    {
        await using var rig = await CreateRigAsync();
        var firing = await FireAsync(rig);
        var clear = rig.Evaluator.Clear(firing, rig.Rule, Guid.NewGuid(), "manual validation");
        (await rig.Store.CommitAsync(new(clear, 1), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        rig.Time.Advance(MonitoringLimits.HistoryRetention + TimeSpan.FromDays(1));
        await rig.ReconnectCommittedOwnerAsync();
        // Configuration audit invokes cleanup after the horizon, even while no new occurrence is raised.
        var renamed = rig.Rule with { Revision = 2, Name = "renamed after retention" };
        (await rig.Provider.GetRequiredService<IMonitoringConfigurationStore>().SaveRuleAsync(new(renamed, 1, Guid.NewGuid(), "rename"), default)).Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        var current = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        var next = rig.Evaluator.Evaluate(current, renamed, rig.Observation(3) with { Complete = false }, rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        (await rig.Store.CommitAsync(new(next, 2, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        await using var scope = rig.Provider.CreateAsyncScope();
        var history = await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().MonitoringOccurrences.SingleAsync();
        history.OccurrenceId.Should().Be(firing.Occurrence!.OccurrenceId);
        history.EndedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Occurrence_operator_commit_uses_new_telemetry_committed_before_its_lock_without_retrying_a_stale_write()
    {
        await using var rig = await CreateRigAsync();
        await FireAsync(rig);
        var drawer = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        var pause = new PauseConfigurationInsert();
        await using var otherApiProcess = CreateProvider(rig.Connection, rig.Directory, rig.Time, pause);
        var otherStore = otherApiProcess.GetRequiredService<IMonitoringStore>();
        var command = new MonitoringOperatorCommand(rig.Key, drawer.Occurrence!.OccurrenceId, Guid.NewGuid(),
            "Read the latest locked occurrence", drawer.StateRevision, 1, drawer.OperatorRevision, "Beta operator");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var operation = otherStore.OperateOccurrenceAsync(command, false, timeout.Token);
        try
        {
            await pause.Entered.Task.WaitAsync(timeout.Token);
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            var sample = rig.Evaluator.Evaluate(drawer, rig.Rule, rig.Observation(3), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
            (await rig.Store.CommitAsync(new(sample, 1, rig.Fence), timeout.Token)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
            pause.Resume.TrySetResult();
            var acknowledged = await operation;
            acknowledged.Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
            acknowledged.State!.Cursor!.Sequence.Should().Be(3);
            acknowledged.State.Occurrence!.AcknowledgedBy.Should().Be(command.OperatorId);
            acknowledged.State.StateRevision.Should().Be(sample.State.StateRevision + 1);
            (await otherStore.OperateOccurrenceAsync(command, false, timeout.Token)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
            (await rig.Store.ReadTenantEventsAsync(rig.Client.TenantId, 20, null, timeout.Token)).Items
                .Should().ContainSingle(item => item.Kind == MonitoringEventKind.AlertAcknowledged && item.Reason == command.Reason);
        }
        finally { pause.Resume.TrySetResult(); }
    }

    [Fact]
    public async Task Operator_actions_follow_the_same_occurrence_while_samples_continue_and_keep_one_durable_reason()
    {
        await using var rig = await CreateRigAsync();
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var agent = await db.Agents.SingleAsync();
            agent.Name = "Beta.3 controlled client";
            agent.DeviceInfoJson = "{\"hostName\":\"beta3-host\",\"reportedAddress\":\"192.0.2.17\"}";
            await db.SaveChangesAsync();
        }
        var system = ActorSystem.Create("monitoring-operator-" + Guid.NewGuid().ToString("N"));
        try
        {
            var actor = system.ActorOf(ClientMonitoringRouterActor.Props(rig.Store,
                rig.Provider.GetRequiredService<IMonitoringConfigurationStore>(), rig.Directory, rig.Time));
            await actor.Ask<MonitoringInputResult>(new BeginMonitoringStream(rig.Fence));
            for (ulong sequence = 1; sequence <= 3; sequence++)
            {
                rig.Time.Advance(TimeSpan.FromSeconds(1));
                (await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(sequence))))
                    .Disposition.Should().Be(MonitoringInputDisposition.Accepted);
            }
            var drawer = (await actor.Ask<ImmutableArray<MonitoringSeriesState>>(new GetClientMonitoring(rig.Client))).Single();
            drawer.Phase.Should().Be(MonitoringPhase.Firing);
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(4)));
            var operatorId = Guid.NewGuid();
            var command = new MonitoringOperatorCommand(rig.Key, drawer.Occurrence!.OccurrenceId, operatorId,
                "Investigating the controlled test", drawer.StateRevision, 1, drawer.OperatorRevision, "Beta operator");
            var acknowledged = await actor.Ask<MonitoringStoreWriteResult>(new AcknowledgeMonitoringOccurrence(command));
            acknowledged.Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
            acknowledged.State!.Phase.Should().Be(MonitoringPhase.Firing);
            acknowledged.State.Occurrence!.AcknowledgedBy.Should().Be(operatorId);
            acknowledged.State.StateRevision.Should().BeGreaterThan(drawer.StateRevision);
            (await actor.Ask<MonitoringStoreWriteResult>(new AcknowledgeMonitoringOccurrence(command))).Disposition
                .Should().Be(MonitoringStoreWriteDisposition.Stored);
            var history = await rig.Store.ReadTenantEventsAsync(rig.Client.TenantId, 20, null, default);
            var acknowledgement = history.Items.Single(item => item.Kind == MonitoringEventKind.AlertAcknowledged);
            acknowledgement.OperatorId.Should().Be(operatorId);
            acknowledgement.OperatorDisplayName.Should().Be("Beta operator");
            acknowledgement.Reason.Should().Be(command.Reason);
            acknowledgement.ClientIdentity!.DisplayName.Should().Be("Beta.3 controlled client");
            acknowledgement.ClientIdentity.ReportedAddress.Should().Be("192.0.2.17");
            history.Audits.Should().ContainSingle(item => item.Action == "save_rule");
            (await actor.Ask<MonitoringStoreWriteResult>(new ClearMonitoringOccurrence(command))).Code.Should().Be("monitoring_operator_conflict");
            var clearDrawer = acknowledged.State;
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(5)));
            var clear = command with { Reason = "Controlled test complete", ExpectedStateRevision = clearDrawer.StateRevision,
                ExpectedOperatorRevision = clearDrawer.OperatorRevision };
            var proposedResolution = Guid.NewGuid();
            var guardedStore = rig.Provider.GetRequiredService<MonitoringStore>();
            Task<string?> StageResolution(OrchestratorDbContext db, MonitoringRuleDto rule, bool allowed)
            {
                rule.RuleId.Should().Be(rig.Rule.RuleId);
                db.FlowAudits.Add(new()
                {
                    Id = proposedResolution, TenantId = clear.Series.TenantId, FlowId = clear.OccurrenceId, Revision = 1,
                    ActorId = operatorId.ToString("D"), Operation = "fixture-delivery-discard", AtUtc = rig.Time.GetUtcNow()
                });
                return Task.FromResult(allowed ? null : "rearm-duplicate-risk");
            }
            var blocked = await guardedStore.ClearDeliveryOccurrenceAsync(clear,
                (db, rule, _) => StageResolution(db, rule, false), default);
            blocked.Code.Should().Be("rearm-duplicate-risk");
            blocked.State!.Occurrence!.EndedAtUtc.Should().BeNull();
            await using (var auditScope = rig.Provider.CreateAsyncScope())
                (await auditScope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().FlowAudits
                    .AnyAsync(row => row.Id == proposedResolution)).Should().BeFalse();
            var cleared = await guardedStore.ClearDeliveryOccurrenceAsync(clear,
                (db, rule, _) => StageResolution(db, rule, true), default);
            cleared.Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
            await using (var auditScope = rig.Provider.CreateAsyncScope())
                (await auditScope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().FlowAudits
                    .CountAsync(row => row.Id == proposedResolution)).Should().Be(1);
            cleared.State!.Phase.Should().Be(MonitoringPhase.Cleared);
            (await actor.Ask<MonitoringStoreWriteResult>(new ClearMonitoringOccurrence(clear))).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
            (await actor.Ask<MonitoringStoreWriteResult>(new AcknowledgeMonitoringOccurrence(command))).Code.Should().Be("monitoring_occurrence_closed");
            await using (var rename = rig.Provider.CreateAsyncScope())
            {
                var db = rename.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                (await db.Agents.SingleAsync()).Name = "Renamed controlled client";
                await db.SaveChangesAsync();
            }
            for (ulong sequence = 6; sequence <= 7; sequence++)
            {
                rig.Time.Advance(TimeSpan.FromSeconds(1));
                await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(sequence)));
            }
            var next = (await actor.Ask<ImmutableArray<MonitoringSeriesState>>(new GetClientMonitoring(rig.Client))).Single();
            next.Phase.Should().Be(MonitoringPhase.Firing);
            next.Occurrence!.OccurrenceId.Should().NotBe(drawer.Occurrence.OccurrenceId);
            next.Occurrence.ClientIdentity!.DisplayName.Should().Be("Renamed controlled client");
            (await rig.Store.ReadTenantEventsAsync(rig.Client.TenantId, 20, null, default)).Items
                .Single(item => item.Kind == MonitoringEventKind.AlertAcknowledged).ClientIdentity!.DisplayName.Should().Be("Beta.3 controlled client");
            (await actor.Ask<MonitoringStoreWriteResult>(new AcknowledgeMonitoringOccurrence(command))).Code.Should().Be("monitoring_occurrence_replaced");
            (await rig.Store.ReadTenantEventsAsync(rig.Client.TenantId, 20, null, default)).Items
                .Count(item => item.Kind == MonitoringEventKind.AlertCleared).Should().Be(1);
            var configuration = rig.Provider.GetRequiredService<IMonitoringConfigurationStore>();
            (await configuration.DeleteRuleAsync(new(rig.Client.TenantId, rig.Rule.RuleId, 1, operatorId, "Clean up controlled test", "Beta operator"), default))
                .Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        }
        finally { await system.Terminate(); }
    }

    [Fact]
    public async Task Real_actor_restart_resets_pending_continuity_preserves_firing_episode_and_requires_new_window()
    {
        await using var rig = await CreateRigAsync();
        var system = ActorSystem.Create("monitoring-pg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var actor = system.ActorOf(ClientMonitoringRouterActor.Props(rig.Store, rig.Provider.GetRequiredService<IMonitoringConfigurationStore>(), rig.Directory, rig.Time));
            (await actor.Ask<MonitoringInputResult>(new BeginMonitoringStream(rig.Fence))).Disposition.Should().Be(MonitoringInputDisposition.Accepted);
            (await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(1)))).Disposition.Should().Be(MonitoringInputDisposition.Accepted);
            (await actor.Ask<ImmutableArray<MonitoringSeriesState>>(new GetClientMonitoring(rig.Client))).Single().EvidenceQuality.Should().Be(MonitoringEvidenceQuality.Unknown);
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            (await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(2)))).Disposition.Should().Be(MonitoringInputDisposition.Accepted);
            (await actor.Ask<ImmutableArray<MonitoringSeriesState>>(new GetClientMonitoring(rig.Client))).Single().Phase.Should().Be(MonitoringPhase.Pending);
            await actor.GracefulStop(TimeSpan.FromSeconds(3));
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            actor = system.ActorOf(ClientMonitoringRouterActor.Props(rig.Store, rig.Provider.GetRequiredService<IMonitoringConfigurationStore>(), rig.Directory, rig.Time));
            var afterRestart = (await actor.Ask<ImmutableArray<MonitoringSeriesState>>(new GetClientMonitoring(rig.Client))).Single();
            afterRestart.EvidenceQuality.Should().Be(MonitoringEvidenceQuality.Unknown);
            afterRestart.Occurrence.Should().BeNull();
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            (await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(3)))).Disposition.Should().Be(MonitoringInputDisposition.Accepted);
            var pending = (await actor.Ask<ImmutableArray<MonitoringSeriesState>>(new GetClientMonitoring(rig.Client))).Single();
            pending.Phase.Should().Be(MonitoringPhase.Pending); pending.Occurrence.Should().BeNull();
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            (await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(4)))).Disposition.Should().Be(MonitoringInputDisposition.Accepted);
            var firing = (await actor.Ask<ImmutableArray<MonitoringSeriesState>>(new GetClientMonitoring(rig.Client))).Single();
            firing.Phase.Should().Be(MonitoringPhase.Firing);
            await actor.GracefulStop(TimeSpan.FromSeconds(3));
            actor = system.ActorOf(ClientMonitoringRouterActor.Props(rig.Store, rig.Provider.GetRequiredService<IMonitoringConfigurationStore>(), rig.Directory, rig.Time));
            var restarted = (await actor.Ask<ImmutableArray<MonitoringSeriesState>>(new GetClientMonitoring(rig.Client))).Single();
            restarted.EvidenceQuality.Should().Be(MonitoringEvidenceQuality.Unknown);
            restarted.Occurrence!.OccurrenceId.Should().Be(firing.Occurrence!.OccurrenceId);
            (await rig.Store.ReadTenantEventsAsync(rig.Client.TenantId, 20, null, default)).Items.Count(item => item.Kind == MonitoringEventKind.AlertRaised).Should().Be(1);
        }
        finally { await system.Terminate(); }
    }

    [Fact]
    public async Task Disable_and_bypass_changes_are_atomic_with_active_episode_and_unstarted_actions()
    {
        await using var rig = await CreateRigAsync(flow: true);
        await FireAsync(rig);
        var now = rig.Time.GetUtcNow();
        var startsAt = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        var bypass = new MonitoringBypassDto(Guid.NewGuid(), rig.Client.TenantId, rig.Rule.RuleId, null, null, Guid.NewGuid(),
            "maintenance", startsAt, startsAt.AddMinutes(1));
        var configurations = rig.Provider.GetRequiredService<IMonitoringConfigurationStore>();
        (await configurations.SaveBypassAsync(new(bypass, 1), default)).Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        (await rig.Store.LoadSeriesAsync(rig.Key, default))!.Suppressed.Should().BeTrue();
        (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 10, TimeSpan.FromMinutes(1)), default)).Should().BeEmpty();
        (await configurations.SaveRuleAsync(new(rig.Rule with { Revision = 2, Enabled = false }, 2, Guid.NewGuid(), "disable"), default)).Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        var state = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        state.Phase.Should().Be(MonitoringPhase.Suspended);
        state.Occurrence!.ClosureDisposition.Should().Be(MonitoringClosureDisposition.RuleDisabled);
        await using var scope = rig.Provider.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().MonitoringFlowOutbox.SingleAsync()).Status.Should().Be(MonitoringOutboxStatus.Cancelled);
    }

    [Fact]
    public async Task Full_query_precedes_paging_and_cursor_roundtrips_maximum_escaped_unicode_keys()
    {
        await using var rig = await CreateRigAsync();
        // Keep a non-microsecond-aligned instant whose JSON timestamp rounds upward.
        // A binary Npgsql clock parameter would truncate it and make every fresh row Unknown.
        rig.Time.Advance(TimeSpan.FromTicks(17 - rig.Time.GetUtcNow().Ticks % TimeSpan.TicksPerMicrosecond));
        var raised = await FireAsync(rig);
        var now = rig.Time.GetUtcNow();
        var maximumKey = "disk:/a/" + new string('中', 168) + new string('\\', 168) + new string('"', 168);
        maximumKey.Length.Should().Be(MonitoringLimits.MaximumResourceKeyLength);
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.MonitoringSeries.ExecuteDeleteAsync();
            var agent = await db.Agents.SingleAsync(row => row.Id == rig.Client.AgentId);
            agent.FriendlyName = "synthetic-backup";
            agent.DeviceInfoJson = "legacy malformed metadata remains searchable";
            for (var index = 0; index < 185; index++)
            {
                var healthy = index < 50;
                var key = rig.Key with { ResourceKey = index == 0 ? maximumKey : $"disk:/{(healthy ? "b" : "z")}-{index:D3}" };
                var state = raised with
                {
                    Series = key, Phase = healthy ? MonitoringPhase.Healthy : MonitoringPhase.Firing,
                    EvidenceQuality = index == 50 ? MonitoringEvidenceQuality.Unknown : MonitoringEvidenceQuality.Fresh,
                    LatestEvidence = index switch
                    {
                        1 => raised.LatestEvidence! with { ObservedAtUtc = now.AddMinutes(-6) },
                        2 => raised.LatestEvidence! with { ReceivedAtUtc = now.AddMinutes(-6) },
                        3 => raised.LatestEvidence! with { ObservedAtUtc = now.AddMinutes(1) },
                        4 => raised.LatestEvidence! with { Classification = MonitoringClassification.Unknown },
                        _ => raised.LatestEvidence
                    },
                    Occurrence = healthy ? null : raised.Occurrence! with
                    {
                        OccurrenceId = Guid.NewGuid(), RaisedEventId = Guid.NewGuid(),
                        PinnedRule = rig.Rule with { Name = "Synthetic disk rule" }
                    }
                };
                db.MonitoringSeries.Add(Record(state));
            }
            await db.SaveChangesAsync();
            var identity = await NetRatel.API.Services.Monitoring.MonitoringIdentityProjection.ReadAsync(db,
                rig.Client.TenantId, [rig.Client.AgentId], default);
            identity.Single().DisplayName.Should().Be("synthetic-backup");
        }
        var unfiltered = await rig.Store.ReadTenantSeriesAsync(rig.Client.TenantId, 50, null, default);
        unfiltered.Items.Should().HaveCount(50).And.OnlyContain(row => row.Phase == MonitoringPhase.Healthy);
        var one = new MonitoringQueryDto(rig.Client.TenantId, MaximumCount: 1);
        var first = await rig.Store.ReadTenantSeriesAsync(one, null, default);
        first.Items.Single().Series.ResourceKey.Should().Be(maximumKey);
        first.NextCursor!.Length.Should().BeGreaterThan(256).And.BeLessThanOrEqualTo(MonitoringQueryLimits.MaximumCursorLength);
        var next = await rig.Store.ReadTenantSeriesAsync(one, first.NextCursor, default);
        next.Items.Single().Series.Should().NotBe(first.Items.Single().Series);
        foreach (var size in new[] { 20, 50, 100 })
        {
            var query = new MonitoringQueryDto(rig.Client.TenantId, MonitoringView.Firing, rig.Client.AgentId, MonitoringSeverity.Warning,
                " SYNTHETIC ", now.AddMinutes(-1), now.AddMinutes(1), MaximumCount: size);
            var seen = new HashSet<MonitoringSeriesKey>();
            string? cursor = null;
            do
            {
                var page = await rig.Store.ReadTenantSeriesAsync(query, cursor, default);
                page.MatchingCount.Should().Be(135);
                page.Items.Should().HaveCount(Math.Min(size, 135 - seen.Count));
                foreach (var item in page.Items) seen.Add(item.Series).Should().BeTrue();
                cursor = page.NextCursor;
            } while (cursor is not null);
            seen.Should().HaveCount(135);
        }
        var firing = await rig.Store.ReadTenantSeriesAsync(new(rig.Client.TenantId, MonitoringView.Firing, MaximumCount: 20), null, default);
        firing.Items.Should().Contain(row => row.EvidenceQuality == MonitoringEvidenceQuality.Unknown);
        (await rig.Store.ReadTenantSeriesAsync(new(rig.Client.TenantId, MonitoringView.Unknown), null, default)).MatchingCount.Should().Be(5,
            "Unknown includes current observed/received freshness and future timestamps without removing Firing lifecycle matches");
        var textMatch = await rig.Store.ReadTenantSeriesAsync(new(rig.Client.TenantId, Text: "synthetic-backup", MaximumCount: 1), null, default);
        textMatch.MatchingCount.Should().Be(185, "friendly directory names match before paging, including malformed legacy metadata");
        (await rig.Store.ReadTenantSeriesAsync(new(rig.Client.TenantId, FromUtc: now.AddMinutes(-1), MaximumCount: 1), null, default)).MatchingCount.Should().Be(135);
        (await rig.Store.ReadTenantSeriesAsync(new(rig.Client.TenantId, Text: "no-synthetic-match"), null, default)).Items.Should().BeEmpty();
        foreach (var query in new[] { one with { TenantId = rig.Client.TenantId + 1 }, one with { MaximumCount = 20 }, one with { View = MonitoringView.Firing } })
        {
            Func<Task> foreign = async () => await rig.Store.ReadTenantSeriesAsync(query, first.NextCursor, default);
            await foreign.Should().ThrowAsync<ArgumentException>().WithMessage("monitoring_cursor_context_mismatch");
        }
        Func<Task> wrongEndpoint = async () => await rig.Store.ReadTenantEventsAsync(one, first.NextCursor, default);
        await wrongEndpoint.Should().ThrowAsync<ArgumentException>().WithMessage("monitoring_cursor_context_mismatch");
        Func<Task> malformed = async () => await rig.Store.ReadTenantSeriesAsync(one, "%invalid%", default);
        await malformed.Should().ThrowAsync<ArgumentException>();
        var legacy = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"TenantId\":80}"));
        Func<Task> restart = async () => await rig.Store.ReadTenantSeriesAsync(one, legacy, default);
        await restart.Should().ThrowAsync<ArgumentException>().WithMessage("monitoring_cursor_restart_required");

        var offlineKey = MonitoringOfflinePresentation.Series(rig.Client.TenantId, rig.Rule.RuleId);
        var offline = raised with { Series = offlineKey, OfflineAgentIds = [rig.Client.AgentId],
            LatestEvidence = raised.LatestEvidence! with { OfflineSummary = new(1, 1, "synthetic-backup", false) } };
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.MonitoringSeries.Add(Record(offline)); await db.SaveChangesAsync();
        }
        var clientPage = await rig.Store.ReadTenantSeriesAsync(new(rig.Client.TenantId, MonitoringView.Firing, rig.Client.AgentId, MaximumCount: 200), null, default);
        clientPage.Items.Should().HaveCount(136).And.Contain(row => row.Series == offlineKey);

        MonitoringSeriesRecord Record(MonitoringSeriesState state) => new()
        {
            TenantId = state.Series.TenantId, RuleId = state.Series.RuleId, AgentId = state.Series.AgentId, ResourceKey = state.Series.ResourceKey,
            StateRevision = state.StateRevision, Phase = state.Phase, EvidenceQuality = state.EvidenceQuality,
            ActiveOccurrenceId = state.Occurrence?.OccurrenceId, LatestOccurrenceId = state.Occurrence?.OccurrenceId,
            StateJson = JsonSerializer.Serialize(state), UpdatedAtUtc = now
        };
    }

    [Fact]
    public async Task History_filters_apply_before_event_audit_union_and_pin_offline_client_membership()
    {
        await using var rig = await CreateRigAsync();
        var firing = await FireAsync(rig);
        var now = rig.Time.GetUtcNow();
        var offlineKey = MonitoringOfflinePresentation.Series(rig.Client.TenantId, rig.Rule.RuleId);
        var occurrence = firing.Occurrence! with { OccurrenceId = Guid.NewGuid(), RaisedEventId = Guid.NewGuid() };
        var legacy = new MonitoringEventIntent(occurrence.RaisedEventId, MonitoringEventKind.AlertRaised, offlineKey,
            occurrence.OccurrenceId, now, rig.Rule, firing.LatestEvidence!);
        var pinned = legacy with { EventId = Guid.NewGuid(), Kind = MonitoringEventKind.AlertAcknowledged, OfflineAgentIds = [rig.Client.AgentId] };
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.MonitoringOccurrences.Add(new() { OccurrenceId = occurrence.OccurrenceId, TenantId = rig.Client.TenantId,
                RuleId = rig.Rule.RuleId, AgentId = Guid.Empty, ResourceKey = offlineKey.ResourceKey,
                RaisedEventId = occurrence.RaisedEventId, RaisedAtUtc = now, OccurrenceJson = JsonSerializer.Serialize(occurrence) });
            foreach (var item in new[] { legacy, pinned }) db.MonitoringEvents.Add(new() { EventId = item.EventId,
                OccurrenceId = item.OccurrenceId, TenantId = rig.Client.TenantId, AtUtc = now, EventJson = JsonSerializer.Serialize(item) });
            await db.SaveChangesAsync();
        }
        var query = new MonitoringQueryDto(rig.Client.TenantId, ClientId: rig.Client.AgentId, Severity: MonitoringSeverity.Warning,
            Text: "HIGH CPU", FromUtc: now.AddMinutes(-1), ToExclusiveUtc: now.AddMinutes(1), MaximumCount: 1);
        var first = await rig.Store.ReadTenantEventsAsync(query, null, default);
        first.MatchingCount.Should().Be(2);
        first.Audits.Should().BeEmpty();
        var next = await rig.Store.ReadTenantEventsAsync(query, first.NextCursor, default);
        next.NextCursor.Should().BeNull();
        first.Items.Concat(next.Items).Select(item => item.EventId).Should().BeEquivalentTo(new[] { firing.Occurrence!.RaisedEventId, pinned.EventId });
        var all = await rig.Store.ReadTenantEventsAsync(new(rig.Client.TenantId), null, default);
        all.Items.Should().HaveCount(3);
        all.Audits.Should().NotBeEmpty("non-series configuration audits remain in unfiltered immutable History");
        all.MatchingCount.Should().Be(all.Items.Length + all.Audits.Length);
        (await rig.Store.ReadTenantEventsAsync(new(rig.Client.TenantId, Severity: MonitoringSeverity.Critical), null, default)).MatchingCount.Should().Be(0);
        Func<Task> wrongQuery = async () => await rig.Store.ReadTenantEventsAsync(query with { Text = "other" }, first.NextCursor, default);
        await wrongQuery.Should().ThrowAsync<ArgumentException>().WithMessage("monitoring_cursor_context_mismatch");
    }

    [Fact]
    public async Task Byte_budgeted_tenant_pages_have_lossless_continuation_for_large_pinned_rules()
    {
        await using var rig = await CreateRigAsync();
        var firing = await FireAsync(rig);
        var largeRule = rig.Rule with { Targets = new(MonitoringTargetMode.Selected, Enumerable.Range(0, 4096).Select(_ => Guid.NewGuid()).ToImmutableArray(), []) };
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            for (var index = 0; index < 35; index++)
            {
                var key = rig.Key with { AgentId = Guid.NewGuid() };
                var occurrence = firing.Occurrence! with { OccurrenceId = Guid.NewGuid(), RaisedEventId = Guid.NewGuid(), PinnedRule = largeRule };
                var state = firing with { Series = key, Occurrence = occurrence };
                db.MonitoringSeries.Add(new() { TenantId = key.TenantId, AgentId = key.AgentId, RuleId = key.RuleId, ResourceKey = key.ResourceKey,
                    StateRevision = state.StateRevision, Phase = state.Phase, EvidenceQuality = state.EvidenceQuality, ActiveOccurrenceId = occurrence.OccurrenceId,
                    LatestOccurrenceId = occurrence.OccurrenceId, StateJson = JsonSerializer.Serialize(state), UpdatedAtUtc = rig.Time.GetUtcNow() });
                db.MonitoringOccurrences.Add(new() { OccurrenceId = occurrence.OccurrenceId, TenantId = key.TenantId, AgentId = key.AgentId, RuleId = key.RuleId, ResourceKey = key.ResourceKey,
                    RaisedEventId = occurrence.RaisedEventId, RaisedAtUtc = occurrence.RaisedAtUtc, OccurrenceJson = JsonSerializer.Serialize(occurrence) });
                var intent = new MonitoringEventIntent(occurrence.RaisedEventId, MonitoringEventKind.AlertRaised, key, occurrence.OccurrenceId, rig.Time.GetUtcNow(), largeRule, occurrence.RaisedEvidence);
                db.MonitoringEvents.Add(new() { EventId = intent.EventId, OccurrenceId = intent.OccurrenceId, TenantId = key.TenantId, AtUtc = intent.AtUtc, EventJson = JsonSerializer.Serialize(intent) });
            }
            await db.SaveChangesAsync();
        }
        var page = await rig.Store.ReadTenantSeriesAsync(rig.Client.TenantId, 200, null, default);
        page.NextCursor.Should().NotBeNull(); JsonSerializer.SerializeToUtf8Bytes(page).Length.Should().BeLessThan(4 * 1024 * 1024);
        var second = await rig.Store.ReadTenantSeriesAsync(rig.Client.TenantId, 200, page.NextCursor, default);
        page.Items.Concat(second.Items).Select(state => state.Series).Distinct().Count().Should().Be(36);
        var events = await rig.Store.ReadTenantEventsAsync(rig.Client.TenantId, 200, null, default);
        events.NextCursor.Should().NotBeNull(); JsonSerializer.SerializeToUtf8Bytes(events).Length.Should().BeLessThan(4 * 1024 * 1024);
        var nextEvents = await rig.Store.ReadTenantEventsAsync(rig.Client.TenantId, 200, events.NextCursor, default);
        events.Items.Concat(nextEvents.Items).Select(item => item.EventId).Distinct().Count().Should().Be(36);
        Func<Task> foreignCursor = async () => await rig.Store.ReadTenantSeriesAsync(rig.Client.TenantId + 1, 200, page.NextCursor, default);
        await foreignCursor.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Configuration_reconciliation_crosses_batches_atomically_and_store_rejects_foreign_group_members()
    {
        await using var rig = await CreateRigAsync();
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            for (var index = 0; index < 65; index++)
            {
                var agent = Guid.NewGuid(); var key = rig.Key with { AgentId = agent };
                var state = rig.Evaluator.CreateInitial(key, rig.Rule) with { StateRevision = 1 };
                db.MonitoringSeries.Add(new() { TenantId = key.TenantId, AgentId = agent, RuleId = key.RuleId, ResourceKey = key.ResourceKey,
                    StateRevision = state.StateRevision, Phase = state.Phase, EvidenceQuality = state.EvidenceQuality, StateJson = JsonSerializer.Serialize(state), UpdatedAtUtc = rig.Time.GetUtcNow() });
            }
            await db.SaveChangesAsync();
        }
        var configurations = rig.Provider.GetRequiredService<IMonitoringConfigurationStore>();
        var renamed = rig.Rule with { Revision = 2, Name = "batched rename" };
        (await configurations.SaveRuleAsync(new(renamed, 1, Guid.NewGuid(), "rename"), default)).Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        var after = await configurations.GetAsync(rig.Client.TenantId, default);
        after.Revision.Should().Be(2); after.Rules.Single().Name.Should().Be("batched rename");
        await using var verify = rig.Provider.CreateAsyncScope();
        var db2 = verify.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        (await db2.MonitoringSeries.CountAsync(row => row.Phase == MonitoringPhase.Suspended || row.Phase == MonitoringPhase.NotApplicable)).Should().Be(65);
        var foreign = new MonitoringGroupDto(rig.Client.TenantId, Guid.NewGuid(), 1, "foreign", [Guid.NewGuid()]);
        Func<Task> save = () => configurations.SaveGroupAsync(new(foreign, 2, Guid.NewGuid(), "group"), default);
        await save.Should().ThrowAsync<ArgumentException>();
        (await configurations.GetAsync(rig.Client.TenantId, default)).Revision.Should().Be(2);
    }

    [Fact]
    public async Task Missing_pinned_flow_and_exhausted_safe_retries_are_terminal_without_inventing_run_ids()
    {
        await using var rig = await CreateRigAsync(flow: true);
        await FireAsync(rig);
        ((TestPublishedFlows)rig.Provider.GetRequiredService<IMonitoringPublishedFlowProvider>()).Available = false;
        (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Should().BeEmpty();
        var state = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        state.Occurrence!.FlowDispatchDisposition.Should().Be(MonitoringFlowDispatchDisposition.Failed);
        state.Occurrence.FlowOutcome!.FlowRunId.Should().BeNull();
        state.Occurrence.FlowOutcome.Code.Should().Be("published_flow_unavailable");
        await using var retries = await CreateRigAsync(flow: true);
        await FireAsync(retries);
        for (var attempt = 1; attempt <= MonitoringLimits.MaximumOutboxAttempts; attempt++)
        {
            var lease = (await retries.Store.ClaimOutboxAsync(new(retries.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Single();
            lease.Attempt.Should().Be(attempt);
            (await retries.Store.CompleteOutboxAsync(new(lease, MonitoringOutboxStatus.Pending, Code: "capacity"), default)).Should().BeTrue();
            await AdvanceSafeRetryBackoffWithHeartbeatsAsync(retries, TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, attempt))));
            if (attempt < MonitoringLimits.MaximumOutboxAttempts)
            {
                var current = (await retries.Store.LoadSeriesAsync(retries.Key, default))!;
                var result = retries.Evaluator.Evaluate(current, retries.Rule, retries.Observation((ulong)attempt + 2), retries.Fence.ConnectionEpoch, retries.Fence.EvidenceStreamId, []);
                await retries.Store.CommitAsync(new(result, 1, retries.Fence), default);
            }
        }
        (await retries.Store.ClaimOutboxAsync(new(retries.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Should().BeEmpty();
        (await retries.Store.LoadSeriesAsync(retries.Key, default))!.Occurrence!.FlowOutcome!.Code.Should().Be("attempt_limit");
    }

    [Fact]
    public async Task Actor_rejects_unbounded_backlog_and_failed_persistence_before_returning_accepted_state()
    {
        await using var rig = await CreateRigAsync();
        var control = new ControlSeriesWrite();
        await using var provider = CreateProvider(rig.Connection, rig.Directory, rig.Time, control);
        var system = ActorSystem.Create("monitoring-bounds-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = provider.GetRequiredService<IMonitoringStore>();
            var actor = system.ActorOf(ClientMonitoringRouterActor.Props(store, provider.GetRequiredService<IMonitoringConfigurationStore>(), rig.Directory, rig.Time, maximumClients: 1));
            control.FailNext = true;
            (await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(1)))).Disposition.Should().Be(MonitoringInputDisposition.PersistenceUnavailable);
            (await rig.Store.LoadClientAsync(rig.Client, default)).Should().BeEmpty();
            control.Pause = true;
            var first = actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(1)), TimeSpan.FromSeconds(15));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await control.Entered.Task.WaitAsync(timeout.Token);
            var queued = Enumerable.Range(2, ClientMonitoringRouterActor.MaximumOutstandingPerClient - 1).Select(index =>
                actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry((ulong)index)), TimeSpan.FromSeconds(15))).ToArray();
            try
            {
                (await actor.Ask<MonitoringRouteDiagnostics>(new GetMonitoringRouteDiagnostics())).OutstandingRequests.Should().Be(16);
                (await actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(rig.Telemetry(100)))).Disposition.Should().Be(MonitoringInputDisposition.CapacityExceeded);
                var other = rig.Fence with { Client = new(rig.Client.TenantId + 1, rig.Client.AgentId) };
                (await actor.Ask<MonitoringInputResult>(new BeginMonitoringStream(other))).Disposition.Should().Be(MonitoringInputDisposition.CapacityExceeded);
            }
            finally { control.Pause = false; control.Resume.TrySetResult(); }
            (await first).Disposition.Should().Be(MonitoringInputDisposition.Accepted);
            (await Task.WhenAll(queued)).Should().OnlyContain(result => result.Disposition == MonitoringInputDisposition.Accepted);
        }
        finally { control.Pause = false; control.Resume.TrySetResult(); await system.Terminate(); }
    }

    [Fact]
    public async Task PostgreSql_microsecond_lease_roundtrip_completes_with_submicrosecond_clock_ticks()
    {
        await using var rig = await CreateRigAsync(flow: true);
        rig.Time.Advance(TimeSpan.FromTicks(7));
        await FireAsync(rig);
        var lease = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1) + TimeSpan.FromTicks(3)), default)).Single();
        (lease.LeaseExpiresAtUtc.UtcTicks % 10).Should().Be(0);
        var outcome = new MonitoringFlowOutcomeDto(Guid.NewGuid(), MonitoringFlowOutcomeKind.Succeeded, rig.Time.GetUtcNow());
        (await rig.Store.CompleteOutboxAsync(new(lease, MonitoringOutboxStatus.Completed, outcome), default)).Should().BeTrue();
    }

    [Fact]
    public async Task Durable_known_run_survives_clear_offline_restart_and_reconciles_only_exact_historical_episode()
    {
        await using var rig = await CreateRigAsync(flow: true);
        var first = await FireAsync(rig);
        var lease = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Single();
        var runId = Guid.NewGuid();
        (await rig.Store.MarkOutboxHandedOffAsync(lease, runId, default)).Should().BeTrue();
        (await rig.Store.MarkOutboxHandedOffAsync(lease, runId, default)).Should().BeTrue();
        (await rig.Store.MarkOutboxHandedOffAsync(lease, Guid.NewGuid(), default)).Should().BeFalse();
        (await rig.Store.CompleteOutboxAsync(new(lease, MonitoringOutboxStatus.Pending, Code: "flow_running"), default)).Should().BeTrue();
        rig.Time.Advance(TimeSpan.FromSeconds(2));
        var cleared = rig.Evaluator.Clear(first, rig.Rule, Guid.NewGuid(), "clear while flow runs");
        await rig.Store.CommitAsync(new(cleared, 1), default);
        rig.Directory.Current = null;
        await using var restarted = CreateProvider(rig.Connection, rig.Directory, rig.Time);
        var store = restarted.GetRequiredService<IMonitoringStore>();
        var recovery = (await store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Single();
        recovery.FlowRunId.Should().Be(runId); recovery.OutboxId.Should().Be(lease.OutboxId);
        recovery.Attempt.Should().Be(lease.Attempt, "polling a known run never consumes a dispatch retry or creates a new run");
        var uncertain = new MonitoringFlowOutcomeDto(runId, MonitoringFlowOutcomeKind.DeliveryUnknown, rig.Time.GetUtcNow(), "flow_running");
        (await store.CompleteOutboxAsync(new(recovery, MonitoringOutboxStatus.DeliveryUnknown, uncertain), default)).Should().BeTrue();
        var receipts = await store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 10, default);
        receipts.Should().ContainSingle();
        (await store.ListUnsettledFlowRunsAsync(rig.Client.TenantId + 1, 10, default)).Should().BeEmpty();
        var receipt = receipts.Single();
        rig.Directory.Current = rig.Fence;
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var current = (await store.LoadSeriesAsync(rig.Key, default))!;
        var pending = rig.Evaluator.Evaluate(current, rig.Rule, rig.Observation(3), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        await store.CommitAsync(new(pending, 1, rig.Fence), default);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var next = rig.Evaluator.Evaluate(pending.State, rig.Rule, rig.Observation(4), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        await store.CommitAsync(new(next, 1, rig.Fence), default);
        rig.Directory.Current = null;
        var outcome = new MonitoringFlowOutcomeDto(runId, MonitoringFlowOutcomeKind.Succeeded, rig.Time.GetUtcNow());
        var forged = receipt with { Intent = receipt.Intent with { EventId = Guid.NewGuid() } };
        (await store.ReconcileOutboxOutcomeAsync(forged, outcome, default)).Should().BeFalse();
        (await store.ReconcileOutboxOutcomeAsync(receipt, outcome, default)).Should().BeTrue();
        (await store.ReconcileOutboxOutcomeAsync(receipt, outcome, default)).Should().BeTrue();
        var latest = (await store.LoadSeriesAsync(rig.Key, default))!;
        latest.Occurrence!.OccurrenceId.Should().Be(next.State.Occurrence!.OccurrenceId);
        latest.Occurrence.FlowOutcome.Should().BeNull();
        await using var scope = restarted.CreateAsyncScope();
        var historical = await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().MonitoringOccurrences.SingleAsync(row => row.OccurrenceId == first.Occurrence!.OccurrenceId);
        JsonSerializer.Deserialize<MonitoringOccurrenceDto>(historical.OccurrenceJson)!.FlowOutcome.Should().Be(outcome);
        (await store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 10, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Expired_handoff_lease_cannot_attach_a_run_after_worker_fence_changes()
    {
        await using var rig = await CreateRigAsync(flow: true);
        await FireAsync(rig);
        var old = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromSeconds(1)), default)).Single();
        rig.Time.Advance(old.LeaseExpiresAtUtc.AddSeconds(1) - rig.Time.GetUtcNow());
        var current = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Single();
        (await rig.Store.MarkOutboxHandedOffAsync(old, Guid.NewGuid(), default)).Should().BeFalse();
        var runId = Guid.NewGuid();
        (await rig.Store.MarkOutboxHandedOffAsync(current, runId, default)).Should().BeTrue();
        (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 10, default)).Single().FlowRunId.Should().Be(runId);
    }

    [Fact]
    public async Task Clear_after_flow_enqueue_but_before_handoff_marker_keeps_lookup_only_unknown_receipt()
    {
        await using var rig = await CreateRigAsync(flow: true);
        var firing = await FireAsync(rig);
        var lease = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromSeconds(1)), default)).Single();
        // The real flow store accepted a run, then the worker died before MarkHandedOff. No new run may be dispatched by this receipt.
        var persistedRunId = Guid.NewGuid();
        await rig.Store.CommitAsync(new(rig.Evaluator.Clear(firing, rig.Rule, Guid.NewGuid(), "clear during lost handoff"), 1), default);
        rig.Time.Advance(TimeSpan.FromSeconds(2)); rig.Directory.Current = null;
        (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Should().BeEmpty();
        var receipt = (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 10, default)).Single();
        receipt.OutboxId.Should().Be(lease.OutboxId); receipt.FlowRunId.Should().BeNull();
        var unknown = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        unknown.Phase.Should().Be(MonitoringPhase.Cleared);
        unknown.Occurrence!.FlowOutcome!.Outcome.Should().Be(MonitoringFlowOutcomeKind.DeliveryUnknown);
        unknown.Occurrence.FlowOutcome.FlowRunId.Should().BeNull();
        (await rig.Store.MarkOutboxHandedOffAsync(lease, persistedRunId, default)).Should().BeFalse();
        var terminal = new MonitoringFlowOutcomeDto(persistedRunId, MonitoringFlowOutcomeKind.Succeeded, rig.Time.GetUtcNow());
        var forged = receipt with { Intent = receipt.Intent with { PublishedFlowVersionId = Guid.NewGuid() } };
        (await rig.Store.ReconcileOutboxOutcomeAsync(forged, terminal, default)).Should().BeFalse();
        (await rig.Store.ReconcileOutboxOutcomeAsync(receipt, terminal, default)).Should().BeTrue();
        var final = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        final.Phase.Should().Be(MonitoringPhase.Cleared); final.Occurrence!.FlowOutcome.Should().Be(terminal);
        (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 10, default)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Known_run_pending_age_expires_to_unknown_with_real_identity_and_lookup_only_reconciliation(bool legacy)
    {
        await using var rig = await CreateRigAsync(flow: true);
        var firing = await FireAsync(rig);
        if (legacy) await UseLegacyOutboxIntentsAsync(rig.Provider);
        var lease = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Single();
        var runId = Guid.NewGuid();
        (await rig.Store.MarkOutboxHandedOffAsync(lease, runId, default)).Should().BeTrue();
        (await rig.Store.CompleteOutboxAsync(new(lease, MonitoringOutboxStatus.Pending, Code: "flow_running"), default)).Should().BeTrue();
        await rig.Store.CommitAsync(new(rig.Evaluator.Clear(firing, rig.Rule, Guid.NewGuid(), "clear during pending flow"), 1), default);
        rig.Directory.Current = null;
        rig.Time.Advance((legacy ? TimeSpan.FromMinutes(15) : FlowLimits.MaximumRetryAge) + TimeSpan.FromMinutes(1));
        (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Should().BeEmpty();
        var unknown = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        unknown.Phase.Should().Be(MonitoringPhase.Cleared);
        unknown.Occurrence!.FlowOutcome!.Outcome.Should().Be(MonitoringFlowOutcomeKind.DeliveryUnknown);
        unknown.Occurrence.FlowOutcome.FlowRunId.Should().Be(runId);
        unknown.Occurrence.FlowOutcome.Code.Should().Be("handed_off_outcome_unknown");
        var receipt = (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 10, default)).Single();
        receipt.OutboxId.Should().Be(lease.OutboxId); receipt.FlowRunId.Should().Be(runId);
        (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Should().BeEmpty();
        var outcome = new MonitoringFlowOutcomeDto(runId, MonitoringFlowOutcomeKind.Succeeded, rig.Time.GetUtcNow());
        (await rig.Store.CompleteOutboxAsync(new(lease, MonitoringOutboxStatus.Completed, outcome), default)).Should().BeFalse();
        (await rig.Store.ReconcileOutboxOutcomeAsync(receipt, outcome, default)).Should().BeTrue();
        (await rig.Store.LoadSeriesAsync(rig.Key, default))!.Occurrence!.FlowOutcome.Should().Be(outcome);
        (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 10, default)).Should().BeEmpty();
    }

    internal static async Task UseLegacyOutboxIntentsAsync(IServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        foreach (var row in await db.MonitoringFlowOutbox.ToArrayAsync())
        {
            var legacy = JsonNode.Parse(row.IntentJson)!.AsObject();
            Assert.True(legacy.Remove(nameof(MonitoringOutboxIntent.EvidenceAdmission)));
            row.IntentJson = legacy.ToJsonString();
        }
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Exhausted_pending_completion_after_a_new_episode_preserves_unknown_historical_delivery()
    {
        await using var rig = await CreateRigAsync(flow: true);
        var first = await FireAsync(rig);
        // Earlier safe retries are covered separately; recover the durable last permitted attempt here.
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var row = await db.MonitoringFlowOutbox.SingleAsync(item => item.OccurrenceId == first.Occurrence!.OccurrenceId);
            row.Attempts = MonitoringLimits.MaximumOutboxAttempts - 1;
            await db.SaveChangesAsync();
        }
        var lease = (await rig.Store.ClaimOutboxAsync(new(rig.Client.TenantId, Guid.NewGuid(), 1, TimeSpan.FromMinutes(1)), default)).Single();
        lease.Attempt.Should().Be(MonitoringLimits.MaximumOutboxAttempts);
        var cleared = rig.Evaluator.Clear(first, rig.Rule, Guid.NewGuid(), "clear while last handoff completes");
        await rig.Store.CommitAsync(new(cleared, 1), default);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var pending = rig.Evaluator.Evaluate(cleared.State, rig.Rule, rig.Observation(3), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        await rig.Store.CommitAsync(new(pending, 1, rig.Fence), default);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var next = rig.Evaluator.Evaluate(pending.State, rig.Rule, rig.Observation(4), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        await rig.Store.CommitAsync(new(next, 1, rig.Fence), default);
        (await rig.Store.CompleteOutboxAsync(new(lease, MonitoringOutboxStatus.Pending, Code: "capacity"), default)).Should().BeTrue();
        var latest = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        latest.Occurrence!.OccurrenceId.Should().Be(next.State.Occurrence!.OccurrenceId);
        latest.Occurrence.FlowOutcome.Should().BeNull();
        var receipt = (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 10, default)).Single();
        receipt.OutboxId.Should().Be(lease.OutboxId); receipt.FlowRunId.Should().BeNull();
        await using var verify = rig.Provider.CreateAsyncScope();
        var history = await verify.ServiceProvider.GetRequiredService<OrchestratorDbContext>().MonitoringOccurrences.SingleAsync(row => row.OccurrenceId == first.Occurrence!.OccurrenceId);
        var outcome = JsonSerializer.Deserialize<MonitoringOccurrenceDto>(history.OccurrenceJson)!.FlowOutcome!;
        outcome.Outcome.Should().Be(MonitoringFlowOutcomeKind.DeliveryUnknown);
        outcome.Code.Should().Be("attempt_limit");
    }

    [Fact]
    public async Task Optimized_point_eligibility_is_exact_tenant_and_excludes_revoked_deleted_or_superseded_agents()
    {
        await using var rig = await CreateRigAsync();
        var eligibility = rig.Provider.GetRequiredService<IMonitoringAgentEligibility>();
        (await eligibility.IsEligibleAsync(rig.Client, default)).Should().BeTrue();
        (await eligibility.IsEligibleAsync(new(rig.Client.TenantId + 1, rig.Client.AgentId), default)).Should().BeFalse();
        (await eligibility.IsEligibleAsync(default, default)).Should().BeFalse();
        await using var scope = rig.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var agent = await db.Agents.SingleAsync(row => row.Id == rig.Client.AgentId);
        agent.RevokedAtUtc = rig.Time.GetUtcNow(); await db.SaveChangesAsync();
        (await eligibility.IsEligibleAsync(rig.Client, default)).Should().BeFalse();
        agent.RevokedAtUtc = null; agent.DeletedAtUtc = rig.Time.GetUtcNow(); await db.SaveChangesAsync();
        (await eligibility.IsEligibleAsync(rig.Client, default)).Should().BeFalse();
        agent.DeletedAtUtc = null; agent.SupersededAtUtc = rig.Time.GetUtcNow(); await db.SaveChangesAsync();
        (await eligibility.IsEligibleAsync(rig.Client, default)).Should().BeFalse();
        agent.SupersededAtUtc = null; agent.IsEnabled = false; await db.SaveChangesAsync();
        (await eligibility.IsEligibleAsync(rig.Client, default)).Should().BeFalse();
        agent.IsEnabled = true; agent.Status = AgentStatus.Disabled; await db.SaveChangesAsync();
        (await eligibility.IsEligibleAsync(rig.Client, default)).Should().BeFalse();
    }

    private async Task<Rig> CreateRigAsync(bool flow = false)
    {
        var connection = await fixture.CreateOrchestratorDatabaseAsync();
        var time = new MonitoringTestTime(); var directory = new TestMonitoringDirectory();
        var provider = CreateProvider(connection, directory, time);
        var client = new ClientKey(80, Guid.NewGuid());
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Agents.Add(new() { Id = client.AgentId, TenantId = client.TenantId, CreatedAtUtc = time.GetUtcNow() });
            await db.SaveChangesAsync();
        }
        time.ResetToSystem();
        directory.Client = client;
        var ownership = provider.GetRequiredService<IClientConnectionEpochStore>();
        var request = new AdmissionRequest(client, Guid.NewGuid(), Guid.NewGuid(), 0, time.GetUtcNow(),
            time.GetUtcNow().AddSeconds(30), time.GetUtcNow().AddMinutes(10), new("monitoring-provider", ["presence"], null));
        var reservation = (await ownership.ReserveAsync(request, default)).Reservation!;
        (await ownership.CommitAsync(reservation, new(reservation.Owner, 1, time.GetUtcNow()), default)).Disposition.Should().Be(OwnershipDisposition.Accepted);
        var fence = (await provider.GetRequiredService<IMonitoringStore>().ReserveEvidenceRegistrationAsync(client,
            reservation.Owner.ConnectionId, reservation.Owner.Epoch, Guid.NewGuid(), default))!;
        directory.Current = fence;
        var rule = new MonitoringRuleDto(client.TenantId, Guid.NewGuid(), 1, 1, "high CPU", true, MonitoringSeverity.Warning,
            new(MonitoringTargetMode.Selected, [client.AgentId], []), new(MonitoringMetricKind.CpuUsagePercent, MonitoringNumericUnit.Percent, 80, 70, null, null, []),
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5), flow ? Guid.NewGuid() : null, flow ? "operator:monitoring" : null);
        await provider.GetRequiredService<IMonitoringConfigurationStore>().SaveRuleAsync(new(rule, 0, Guid.NewGuid(), "initial rule"), default);
        var store = provider.GetRequiredService<IMonitoringStore>();
        (await store.BeginEvidenceStreamAsync(fence, default)).Should().BeTrue();
        return new(connection, provider, directory, time, client, fence, rule, store);
    }
    private static ServiceProvider CreateProvider(string connection, TestMonitoringDirectory directory, MonitoringTestTime time, DbCommandInterceptor? interceptor = null) =>
        new ServiceCollection().AddDbContext<OrchestratorDbContext>(options =>
        { options.UseNpgsql(connection); if (interceptor is not null) options.AddInterceptors(interceptor); })
        .AddSingleton<TimeProvider>(time)
        .AddSingleton(new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10)))
        .AddSingleton<IMonitoringClientDirectory>(directory).AddSingleton<IMonitoringPublishedFlowProvider, TestPublishedFlows>()
        .AddNetRatelClientServicesPersistence().AddNetRatelMonitoringPersistence().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    private static async Task<MonitoringSeriesState> FireAsync(Rig rig)
    {
        var initial = rig.Evaluator.CreateInitial(rig.Key, rig.Rule);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var pending = rig.Evaluator.Evaluate(initial, rig.Rule, rig.Observation(1), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        pending.State.Phase.Should().Be(MonitoringPhase.Pending);
        (await rig.Store.CommitAsync(new(pending, 1, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var firing = rig.Evaluator.Evaluate(pending.State, rig.Rule, rig.Observation(2), rig.Fence.ConnectionEpoch, rig.Fence.EvidenceStreamId, []);
        firing.State.Phase.Should().Be(MonitoringPhase.Firing);
        (await rig.Store.CommitAsync(new(firing, 1, rig.Fence), default)).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        return firing.State;
    }
    private static async Task AdvanceSafeRetryBackoffWithHeartbeatsAsync(Rig rig, TimeSpan backoff)
    {
        // Only the safe-retry exhaustion fixture stays online during its original
        // backoff. Negative expiry cases continue to advance directly without it.
        var ownership = rig.Provider.GetRequiredService<IClientConnectionEpochStore>();
        var original = await ownership.GetCurrentAsync(rig.Client, default)
            ?? throw new InvalidOperationException("The retry fixture has no committed owner.");
        original.Owner.ConnectionId.Should().Be(rig.Fence.ConnectionId);
        original.Owner.Epoch.Should().Be(rig.Fence.ConnectionEpoch);
        original.AcceptanceGuardAtUtc.Should().NotBeNull();
        var current = original;
        while (backoff > TimeSpan.Zero)
        {
            var elapsed = backoff > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : backoff;
            rig.Time.Advance(elapsed);
            var sequence = checked(current.Sequence + 1);
            var renewed = await ownership.RecordHeartbeatAsync(new(original.Owner, sequence, rig.Time.GetUtcNow()), default);
            renewed.Disposition.Should().Be(OwnershipDisposition.Accepted);
            current = await ownership.GetCurrentAsync(rig.Client, default)
                ?? throw new InvalidOperationException("The retry fixture lost its committed owner.");
            current.Owner.Should().Be(original.Owner);
            current.Sequence.Should().Be(sequence);
            current.AcceptanceGuardAtUtc.Should().Be(original.AcceptanceGuardAtUtc);
            current.AuthenticationExpiresAtUtc.Should().Be(original.AuthenticationExpiresAtUtc);
            current.IsEffective(rig.Time.GetUtcNow()).Should().BeTrue();
            backoff -= elapsed;
        }
    }
    private sealed record Rig(string Connection, ServiceProvider Provider, TestMonitoringDirectory Directory, MonitoringTestTime Time,
        ClientKey Client, MonitoringEvidenceFence InitialFence, MonitoringRuleDto Rule, IMonitoringStore Store) : IAsyncDisposable
    {
        public MonitoringEvidenceFence Fence { get; private set; } = InitialFence;
        public MonitoringSeriesEvaluator Evaluator { get; } = new(Time);
        public async Task ReconnectCommittedOwnerAsync(bool beginStream = true)
        {
            var store = Provider.GetRequiredService<IClientConnectionEpochStore>(); var now = Time.GetUtcNow();
            var reservation = (await store.ReserveAsync(new(Client, Guid.NewGuid(), Guid.NewGuid(), 0, now,
                now.AddSeconds(30), now.AddMinutes(10), new("retention-reconnect", [], null)), default)).Reservation!;
            (await store.CommitAsync(reservation, new(reservation.Owner, 1, now), default)).Disposition.Should().Be(OwnershipDisposition.Accepted);
            Fence = (await Store.ReserveEvidenceRegistrationAsync(Client, reservation.Owner.ConnectionId, reservation.Owner.Epoch,
                Guid.NewGuid(), default))!;
            Directory.Current = Fence;
            if (beginStream) (await Store.BeginEvidenceStreamAsync(Fence, default)).Should().BeTrue();
        }
        public MonitoringSeriesKey Key => new(Client.TenantId, Rule.RuleId, Client.AgentId, "cpu");
        public MonitoringObservationDto Observation(ulong sequence) => new(Key, new(Fence.ConnectionEpoch, sequence), Fence.EvidenceStreamId, Time.GetUtcNow(), Time.GetUtcNow(), true, true, 95);
        public MonitoringTelemetryInput Telemetry(ulong sequence) => new(Fence, new(Client, Fence.ConnectionEpoch, sequence, Time.GetUtcNow(), Time.GetUtcNow(), new(95, null, null), null, [], [], null, IsAuthoritative: true));
        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }
    private sealed class MonitoringTestTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public void ResetToSystem() => _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
    private sealed class TestMonitoringDirectory : IMonitoringClientDirectory
    {
        public ClientKey Client { get; set; }
        public MonitoringEvidenceFence? Current { get; set; }
        public Task<bool> IsPresentedEvidenceAsync(MonitoringEvidenceFence fence, CancellationToken ct) => Task.FromResult(fence == Current);
        public Task<MonitoringEvidenceFence?> GetCurrentEvidenceAsync(ClientKey client, CancellationToken ct) => Task.FromResult(client == Client ? Current : null);
        public Task<ImmutableArray<Guid>> GetEligibleAgentsAsync(int tenant, CancellationToken ct) => Task.FromResult(tenant == Client.TenantId ? ImmutableArray.Create(Client.AgentId) : []);
    }
    private sealed class TestPublishedFlows : IMonitoringPublishedFlowProvider
    {
        public bool Available { get; set; } = true;
        public Task<bool> IsPublishedAsync(int tenant, Guid flow, CancellationToken ct) => Task.FromResult(Available);
        public Task<ImmutableArray<MonitoringPublishedFlowDto>> ListPublishedAsync(int tenant, int count, CancellationToken ct) => Task.FromResult(ImmutableArray<MonitoringPublishedFlowDto>.Empty);
    }
    private sealed class TestDisplayNames : IClientDisplayNameResolver
    {
        public IReadOnlyDictionary<string, string> ResolveDisplayNames(IEnumerable<string> clientIdentities) => new Dictionary<string, string>();
    }
    private sealed class PauseConfigurationInsert : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"MonitoringTenantConfigurations\"", StringComparison.Ordinal))
            {
                Entered.TrySetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
    private sealed class ControlSeriesWrite : DbCommandInterceptor
    {
        public bool FailNext { get; set; }
        public bool Pause { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"MonitoringSeries\"", StringComparison.Ordinal))
            {
                if (FailNext) { FailNext = false; throw new IOException("durability unavailable"); }
                if (Pause) { Entered.TrySetResult(); await Resume.Task.WaitAsync(cancellationToken); }
            }
            return result;
        }
    }
}
