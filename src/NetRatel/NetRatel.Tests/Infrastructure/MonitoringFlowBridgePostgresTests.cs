using System.Collections.Immutable;
using System.Text.Json;
using Akka.Actor;
using AutomationTrace.Contracts;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Infrastructure.ServiceIdentity;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NetRatel.API.Services.Monitoring;
using NetRatel.Akka.Monitoring;
using NetRatel.Application.Flows;
using NetRatel.Application.Netclaw;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Presence;
using NetRatel.Application.Telemetry;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Netclaw;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Netclaw;
using NetRatel.Tests.Netclaw;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Tests.Flows;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

public sealed class MonitoringFlowBridgePostgresTests(PostgreSqlPersistenceFixture postgres)
    : IClassFixture<PostgreSqlPersistenceFixture>
{
    [Theory]
    [InlineData(null, FlowAiResultStatus.DeliveryUnknown)]
    [InlineData("completed", FlowAiResultStatus.DeliveryUnknown)]
    [InlineData("interrupted", FlowAiResultStatus.Failed)]
    public async Task Native_terminal_without_success_evidence_never_stages_a_completed_ai_flow_result(string? outcome, FlowAiResultStatus expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var rig = await Rig.CreateAsync(postgres, withAi: true);
        await rig.FireAsync();
        Assert.True(await rig.Bridge.ProcessLeaseAsync(await rig.ClaimAsync(), deadline.Token));
        Assert.True(await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync(deadline.Token));
        var worker = rig.Provider.GetRequiredService<NetclawInvestigationWorker>();
        await worker.StartAsync(deadline.Token);
        try
        {
            var sent = await rig.Daemon.Sent.Reader.ReadAsync(deadline.Token);
            await rig.Daemon.EmitAsync(JsonSerializer.SerializeToElement(new { type = "turn_completed", sessionId = sent.SessionId, turnOutcome = outcome }));
            await using var scope = rig.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            // Missing output keeps its healthy receiver attached. Synchronize on the
            // committed business disposition rather than requiring transport closure.
            using var resultPoll = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            while (!await db.Set<AiInvestigationTurnResultRecord>().AnyAsync(deadline.Token))
                Assert.True(await resultPoll.WaitForNextTickAsync(deadline.Token));
            var result = await db.Set<AiInvestigationTurnResultRecord>().AsNoTracking().SingleAsync(deadline.Token);
            Assert.Equal(expected, JsonSerializer.Deserialize<FlowAiResultDto>(result.ResultJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Status);
            if (expected == FlowAiResultStatus.DeliveryUnknown)
            {
                Assert.Equal(InvestigationState.DeliveryUnknown, (await db.AiInvestigations.AsNoTracking().SingleAsync(deadline.Token)).State);
                Assert.Single(await db.AiInvestigationEvents.Where(x => x.Type == "missing_output").ToListAsync(deadline.Token));
                Assert.False(rig.Daemon.TurnClosed.Reader.TryRead(out _));
                await rig.Daemon.EmitAsync("text", "Delayed synthetic evidence; no system changes.");
                await rig.Daemon.TurnClosed.Reader.ReadAsync(deadline.Token);
                var retained = await db.Set<AiInvestigationTurnResultRecord>().AsNoTracking().SingleAsync(deadline.Token);
                Assert.Equal(result.ResultJson, retained.ResultJson);
                Assert.Equal(InvestigationState.Idle, (await db.AiInvestigations.AsNoTracking().SingleAsync(deadline.Token)).State);
            }
            Assert.Equal(1, rig.Daemon.Sends);
            Assert.Equal(0, rig.Dispatcher.Sends);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Automated_ai_flow_sends_pinned_context_waits_through_approval_and_delivers_one_completed_enriched_incident()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var rig = await Rig.CreateAsync(postgres, withAi: true);
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var library = scope.ServiceProvider.GetRequiredService<PromptLibraryService>();
            await library.UpdateAsync(17, rig.OptionalPromptId, new("Hypervisor storage", null, "New optional guidance for a future publication.", 1), rig.Authority.PrincipalId, deadline.Token);
            await library.ArchiveAsync(17, rig.OptionalPromptId, new(2, 1), rig.Authority.PrincipalId, deadline.Token);
        }
        await rig.FireAsync(); var handoff = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(handoff, deadline.Token)).Should().BeTrue();
        var processor = rig.Provider.GetRequiredService<FlowRunProcessor>();
        (await processor.ProcessOneAsync(deadline.Token)).Should().BeTrue();
        var admitted = (await rig.Definitions.GetRunsAsync(17, rig.Version.FlowId, deadline.Token)).Single();
        admitted.Status.Should().Be(FlowRunStatus.WaitingForAi); rig.Dispatcher.Sends.Should().Be(0); rig.Daemon.Sends.Should().Be(0);
        await using (var scope = rig.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<PromptLibraryService>().UpdateAsync(17, rig.DefaultPromptId,
                new("Tenant default", null, "Changed default for future investigations.", 1), rig.Authority.PrincipalId, deadline.Token);
        var worker = rig.Provider.GetRequiredService<NetclawInvestigationWorker>();
        await worker.StartAsync(deadline.Token);
        try
        {
            var sent = await rig.Daemon.Sent.Reader.ReadAsync(deadline.Token);
            sent.Text.Should().Contain("Keep the original alert and request approval for changes.")
                .And.Contain("Use read-only hypervisor storage checks and escalate with evidence.")
                .And.NotContain("Changed default for future investigations.").And.NotContain("New optional guidance for a future publication.");
            Guid investigation;
            await using (var scope = rig.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                var row = await db.AiInvestigations.AsNoTracking().SingleAsync(deadline.Token); investigation = row.Id;
                row.Automated.Should().BeTrue(); row.ActiveMessageId.Should().Be(handoff.Intent.EventId);
                var context = await db.Set<AiInvestigationContextRecord>().AsNoTracking().SingleAsync(deadline.Token);
                context.Request.Should().Be(sent.Text); context.SendAttemptedAtUtc.Should().NotBeNull();
                (await db.Set<AiInvestigationTurnResultRecord>().CountAsync(deadline.Token)).Should().Be(0);
            }
            rig.Clock.Advance(TimeSpan.FromSeconds(5)); (await processor.ProcessOneAsync(deadline.Token)).Should().BeTrue();
            (await rig.Definitions.GetRunByIdAsync(17, admitted.Id, deadline.Token))!.Run.Status.Should().Be(FlowRunStatus.WaitingForAi);
            rig.Dispatcher.Sends.Should().Be(0); rig.Daemon.Sends.Should().Be(1);
            await rig.Daemon.EmitAsync(JsonSerializer.SerializeToElement(new { type = "tool_interaction", sessionId = sent.SessionId,
                callId = "approval-1", toolName = "readOnlyStorageProbe", interactionOptions = new[] { new { key = "deny" }, new { key = "approve_once" } } }));
            await WaitForApprovalAsync();
            rig.Clock.Advance(TimeSpan.FromSeconds(5)); (await processor.ProcessOneAsync(deadline.Token)).Should().BeTrue();
            (await rig.Definitions.GetRunByIdAsync(17, admitted.Id, deadline.Token))!.Run.Status.Should().Be(FlowRunStatus.AwaitingApproval);
            rig.Dispatcher.Sends.Should().Be(0);
            await using (var scope = rig.Provider.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<InvestigationStore>();
                var message = await store.AcceptApprovalAsync(17, investigation, "approval-1", "deny", rig.Authority.PrincipalId, deadline.Token);
                await worker.RespondAsync(17, investigation, message, "approval-1", "deny", rig.Authority.PrincipalId, rig.Authority.IntegrationCredentialId, deadline.Token);
            }
            await rig.Daemon.EmitAsync("text", "Storage evidence identifies a full volume. No system changes were made.");
            await rig.Daemon.EmitAsync("turn_completed"); await rig.Daemon.TurnClosed.Reader.ReadAsync(deadline.Token);
            await using (var scope = rig.Provider.CreateAsyncScope())
            {
                var result = await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Set<AiInvestigationTurnResultRecord>().AsNoTracking().SingleAsync(deadline.Token);
                var discovery = JsonSerializer.Deserialize<FlowAiResultDto>(result.ResultJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                discovery.Status.Should().Be(FlowAiResultStatus.Completed); discovery.MessageId.Should().Be(handoff.Intent.EventId);
                discovery.FlowRunId.Should().Be(admitted.Id); discovery.FlowVersionId.Should().Be(rig.Version.Id);
            }
            rig.Clock.Advance(TimeSpan.FromSeconds(5));
            await using var restarted = rig.NewProvider();
            (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync(deadline.Token)).Should().BeTrue();
            var completed = (await rig.Definitions.GetRunByIdAsync(17, admitted.Id, deadline.Token))!;
            completed.Run.Status.Should().Be(FlowRunStatus.Succeeded); completed.Actions.Should().HaveCount(2);
            rig.Dispatcher.Sends.Should().Be(1); rig.Daemon.Sends.Should().Be(1);
            rig.Dispatcher.LastRequest!.Fields.Description.Should().Contain("Measured: 95%").And.Contain("AI investigation")
                .And.Contain("Storage evidence identifies a full volume.").And.Contain($"/ai/ops?tenantId=17&investigation={investigation:D}");
            rig.Dispatcher.LastRequest.Event.Data!.NumericValue.Should().Be(95);
            rig.Dispatcher.LastRequest.Event.Data.AgentId.Should().Be(rig.Client.AgentId);
            rig.Dispatcher.LastRequest.Event.EventId.Should().Be(handoff.Intent.EventId);
            rig.Dispatcher.LastRequest.Event.OccurrenceId.Should().Be(handoff.Intent.OccurrenceId);
            rig.Dispatcher.LastRequest.SourceInstanceId.Should().NotBeEmpty();
            var frozen = rig.Dispatcher.LastRequest;
            var frozenBytes = JsonSerializer.Serialize(frozen);
            await rig.Daemon.EmitAsync("turn_completed"); // Late duplicate completion is from a retired exact turn.
            (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync(deadline.Token)).Should().BeFalse();
            rig.Dispatcher.LastRequest.Should().Be(frozen); rig.Dispatcher.Sends.Should().Be(1);
            JsonSerializer.Serialize(rig.Dispatcher.LastRequest).Should().Be(frozenBytes);
        }
        finally { await worker.StopAsync(default); }

        async Task WaitForApprovalAsync()
        {
            while (true)
            {
                await using var scope = rig.Provider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                if (await db.AiInvestigations.AsNoTracking().AnyAsync(x => x.State == InvestigationState.AwaitingApproval, deadline.Token)) return;
                await Task.Delay(10, deadline.Token);
            }
        }
    }

    [Fact]
    public async Task Grouped_offline_scan_dispatches_without_telemetry_or_live_owner_and_survives_replica_restart()
    {
        await using var rig = await Rig.CreateAsync(postgres);
        var extra = Enumerable.Range(1, 12).Select(index => new Agent
        {
            Id = Guid.NewGuid(), TenantId = rig.Client.TenantId, Name = $"Factory-{index:D2}", CreatedAtUtc = rig.Clock.GetUtcNow()
        }).ToArray();
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Agents.AddRange(extra);
            await db.SaveChangesAsync();
        }
        var members = extra.Select(agent => agent.Id).Prepend(rig.Client.AgentId).ToImmutableArray();
        var group = new MonitoringGroupDto(rig.Client.TenantId, Guid.NewGuid(), 1, "Factory site", members);
        (await rig.Configuration.SaveGroupAsync(new(group, 1, Guid.Parse(rig.Authority.PrincipalId), "Monitor factory site"), default))
            .Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        var rule = rig.Rule with { Revision = 2, EvaluationRevision = 2, AlertIfOffline = true, OfflineGraceSeconds = 1,
            Targets = new(MonitoringTargetMode.Selected, [], [group.GroupId]) };
        (await rig.Configuration.SaveRuleAsync(new(rule, 2, Guid.Parse(rig.Authority.PrincipalId), "Enable grouped offline alert",
            MonitoringConditionResetPolicy.SuspendOccurrenceAndRequireNewWindow), default)).Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        var fence = rig.Evidence.Current!;
        (await rig.Store.EndEvidenceStreamAsync(fence, default)).Should().BeTrue();
        await rig.Provider.GetRequiredService<IClientConnectionEpochStore>().RetireAsync(
            new(rig.Client, fence.ConnectionId, fence.ConnectionEpoch), RetirementReason.ExplicitClose, null, default);
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var removed = await db.Agents.SingleAsync(agent => agent.Id == extra[0].Id);
            removed.DeletedAtUtc = rig.Clock.GetUtcNow();
            db.ClientOffboardingOperations.Add(new()
            {
                Id = Guid.NewGuid(), TenantId = rig.Client.TenantId, AgentId = extra[1].Id, State = ClientOffboardingState.Requested,
                ConnectionId = Guid.NewGuid(), ConnectionEpoch = 1, CreatedAtUtc = rig.Clock.GetUtcNow(), UpdatedAtUtc = rig.Clock.GetUtcNow(),
                StartDeadlineUtc = rig.Clock.GetUtcNow().AddMinutes(1), ReceiptExpiresAtUtc = rig.Clock.GetUtcNow().AddDays(1)
            });
            await db.SaveChangesAsync();
        }
        // The effective clock also observes PostgreSQL time. Anchor the simulated
        // observation intervals after the setup and database migrations finish.
        rig.Clock.ResetToSystem();
        await rig.Store.EvaluateOfflineAsync(rig.Client.TenantId, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.Store.EvaluateOfflineAsync(rig.Client.TenantId, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await using var restarted = rig.NewProvider();
        var other = restarted.GetRequiredService<IMonitoringStore>();
        await Task.WhenAll(rig.Store.EvaluateOfflineAsync(rig.Client.TenantId, default), other.EvaluateOfflineAsync(rig.Client.TenantId, default));
        var key = MonitoringOfflinePresentation.Series(rig.Client.TenantId, rule.RuleId);
        var state = (await other.LoadSeriesAsync(key, default))!;
        state.Phase.Should().Be(MonitoringPhase.Firing);
        state.OfflineAgentIds.Should().HaveCount(11).And.NotContain(extra[0].Id).And.NotContain(extra[1].Id);
        state.LatestEvidence!.OfflineSummary!.OfflineCount.Should().Be(11);
        state.LatestEvidence.OfflineSummary.ClientNames.Should().BeEmpty();
        (await other.ReadTenantSummaryAsync(rig.Client.TenantId, default)).OfflineClients.Should().Be(11);
        var occurrence = state.Occurrence!.OccurrenceId;
        var lease = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(lease, default)).Should().BeTrue();
        var run = (await rig.Definitions.GetRunsAsync(rig.Client.TenantId, rig.Version.FlowId)).Should()
            .ContainSingle("the grouped offline handoff must persist a flow run").Which;
        run.Status.Should().Be(FlowRunStatus.Queued, "successful lease completion must represent an admitted outage");
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        rig.Dispatcher.Sends.Should().Be(1);
        rig.Dispatcher.LastRequest!.Event.Data.OfflineSummary!.Summary.Should().Be("11 clients are offline.");
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await other.EvaluateOfflineAsync(rig.Client.TenantId, default);
        (await other.LoadSeriesAsync(key, default))!.Occurrence!.OccurrenceId.Should().Be(occurrence);
        await rig.AssertOneEffectAsync();
    }

    [Fact]
    public async Task Unchanged_save_and_layout_only_publication_keep_the_active_version()
    {
        await using var rig = await Rig.CreateAsync(postgres);
        var tenant = rig.Client.TenantId;
        var definition = (await rig.Definitions.GetAsync(tenant, rig.Version.FlowId))!;
        var unchanged = await rig.Definitions.SaveDraftAsync(tenant, definition.Id,
            new(definition.Revision, definition.Name, definition.Draft), rig.Authority.PrincipalId);
        unchanged.Definition!.Revision.Should().Be(definition.Revision);

        var layout = definition.Draft with { Viewport = new(1.5), Nodes = definition.Draft.Nodes.Select(node =>
            node with { Position = new(node.Position.X + 25, node.Position.Y) }).ToArray() };
        var saved = (await rig.Definitions.SaveDraftAsync(tenant, definition.Id,
            new(definition.Revision, definition.Name, layout), rig.Authority.PrincipalId)).Definition!;
        saved.Revision.Should().Be(definition.Revision + 1);
        var publish = await rig.Definitions.PublishAsync(tenant, definition.Id, new(saved.Revision), rig.Authority);
        publish.Version!.Id.Should().Be(rig.Version.Id);
        (await rig.Definitions.GetAsync(tenant, definition.Id))!.Draft.Viewport.Should().Be(layout.Viewport);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Active_publication_moves_following_rules_while_legacy_pins_keep_their_version(bool followActive)
    {
        await using var rig = await Rig.CreateAsync(postgres);
        var tenant = rig.Client.TenantId;
        var definition = (await rig.Definitions.GetAsync(tenant, rig.Version.FlowId))!;
        if (followActive)
        {
            var rule = rig.Rule with { Revision = 2, FollowActiveFlowId = definition.Id, PublishedFlowVersionId = null };
            var review = new MonitoringRuleSaveRequest(rule, 1, Guid.Parse(rig.Authority.PrincipalId), "Follow approved publication");
            await Assert.ThrowsAsync<MonitoringActiveFlowConflictException>(() => rig.Configuration.SaveRuleAsync(
                review with { ExpectedActiveFlowVersionId = Guid.NewGuid() }, default));
            var stored = await rig.Configuration.SaveRuleAsync(review with { ExpectedActiveFlowVersionId = rig.Version.Id }, default);
            stored.Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
        }

        var changed = definition.Draft with { Nodes = definition.Draft.Nodes.Select(node => node.Mapping is { } mapping
            ? node with { Mapping = mapping with { TitleTemplate = "Updated alert" } } : node).ToArray() };
        var saved = await rig.Definitions.SaveDraftAsync(tenant, definition.Id,
            new(definition.Revision, definition.Name, changed), rig.Authority.PrincipalId);
        Assert.Equal(FlowWriteDisposition.Stored, saved.Disposition);
        var published = await rig.Definitions.PublishAsync(tenant, definition.Id, new(saved.Definition!.Revision), rig.Authority);
        Assert.Equal(FlowWriteDisposition.Stored, published.Disposition);
        var version = published.Version!;
        version.Id.Should().NotBe(rig.Version.Id);
        var occurrence = (await rig.FireAsync()).Occurrence!;
        occurrence.PinnedRule.PublishedFlowVersionId.Should().Be(followActive ? version.Id : rig.Version.Id);
        var lease = await rig.ClaimAsync();
        Assert.Equal(occurrence.PinnedRule.PublishedFlowVersionId, lease.Intent.PublishedFlowVersionId);
        lease.Intent.PinnedRule.ExecutionCredentialId.Should().Be(rig.Authority.IntegrationCredentialId);
        var laterDraft = await rig.Definitions.SaveDraftAsync(tenant, definition.Id,
            new((await rig.Definitions.GetAsync(tenant, definition.Id))!.Revision, definition.Name, definition.Draft), rig.Authority.PrincipalId);
        var later = await rig.Definitions.PublishAsync(tenant, definition.Id, new(laterDraft.Definition!.Revision), rig.Authority);
        Assert.Equal(FlowWriteDisposition.Stored, later.Disposition);
        Assert.NotEqual(version.Id, later.Version!.Id);
        Assert.True(await rig.Bridge.ProcessLeaseAsync(lease, default));
        var run = Assert.Single(await rig.Definitions.GetRunsAsync(tenant, definition.Id));
        Assert.Equal(lease.Intent.PublishedFlowVersionId, run.FlowVersionId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Admitted_occurrence_survives_monitoring_stream_disconnect_before_delivery(bool handedOff)
    {
        await using var rig = await Rig.CreateAsync(postgres);
        var firing = await rig.FireAsync();
        if (handedOff) (await rig.Bridge.ProcessLeaseAsync(await rig.ClaimAsync(), default)).Should().BeTrue();
        (await rig.Store.EndEvidenceStreamAsync(rig.Evidence.Current!, default)).Should().BeTrue();
        if (!handedOff) (await rig.Bridge.ProcessLeaseAsync(await rig.ClaimAsync(), default)).Should().BeTrue();

        await using var successor = rig.NewProvider();
        (await successor.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        rig.Dispatcher.Sends.Should().Be(1);
        rig.Dispatcher.LastRequest!.Event.EventId.Should().Be(firing.Occurrence!.RaisedEventId);
    }

    [Fact]
    public async Task Recovered_occurrence_with_a_lost_handoff_response_reuses_the_original_run()
    {
        await using var rig = await Rig.CreateAsync(postgres);
        var firing = await rig.FireAsync();
        await rig.RecordAsync(4, 60);
        await rig.RecordAsync(5, 60);
        var recovered = (await rig.Store.LoadSeriesAsync(rig.Key, default))!.Occurrence!;
        Assert.Equal(MonitoringClosureDisposition.Recovered, recovered.ClosureDisposition);
        Assert.Equal(firing.Occurrence!.OccurrenceId, recovered.OccurrenceId);

        rig.Ingress.LoseNextEnqueueReply = true;
        Assert.True(await rig.Bridge.ProcessLeaseAsync(await rig.ClaimAsync(), default));
        var original = Assert.Single(await rig.Definitions.GetRunsAsync(rig.Client.TenantId, rig.Version.FlowId));
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(await rig.Bridge.ProcessLeaseAsync(await rig.ClaimAsync(), default));
        Assert.Equal(2, rig.Ingress.Enqueues);
        Assert.Equal(original.Id, Assert.Single(await rig.Definitions.GetRunsAsync(rig.Client.TenantId, rig.Version.FlowId)).Id);
        Assert.True(await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync());
        Assert.Equal(1, rig.Dispatcher.Sends);
        Assert.Equal(original.EventId, rig.Dispatcher.LastRequest!.Event.EventId);
    }

    [Fact]
    public async Task AdmittedActorRaiseExecutesActualVeloxOnceAndPersistsMatchingIncidentReceipt()
    {
        await using var rig = await Rig.CreateAsync(postgres);
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var agent = await db.Agents.SingleAsync();
            agent.Name = "worker-01"; agent.FriendlyName = "Example worker";
            agent.DeviceInfoJson = "{\"hostName\":\"worker-01\"}";
            await db.SaveChangesAsync();
        }
        var firing = await rig.FireAsync();
        var lease = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(lease, default)).Should().BeTrue();
        rig.Ingress.Enqueues.Should().Be(1);
        var run = (await rig.Definitions.GetRunsAsync(rig.Client.TenantId, rig.Version.FlowId)).Single();
        run.Status.Should().Be(FlowRunStatus.Queued);
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        rig.Dispatcher.Sends.Should().Be(1);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        var receipt = (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 4, default)).Single();
        (await rig.Bridge.ReconcileReceiptAsync(receipt, default)).Should().BeTrue();
        var state = (await rig.Store.LoadSeriesAsync(rig.Key, default))!;
        state.Occurrence!.OccurrenceId.Should().Be(firing.Occurrence!.OccurrenceId);
        state.Occurrence.FlowOutcome!.FlowRunId.Should().Be(run.Id);
        state.Occurrence.FlowOutcome.Outcome.Should().Be(MonitoringFlowOutcomeKind.Succeeded);
        state.Occurrence.FlowOutcome.Receipt.Should().Be(new MonitoringIncidentReceiptDto("bridge-incident", "bridge-tracking", "https://fixture.example/incidents/bridge"));
        rig.Dispatcher.LastRequest!.Event.Authority.Should().Be(rig.Authority);
        rig.Dispatcher.LastRequest.Event.Data!.ClientName.Should().Be("Example worker");
        rig.Dispatcher.LastRequest.Fields.Title.Should().Contain("worker-01").And.NotContain(rig.Client.AgentId.ToString("D"));
        rig.Dispatcher.LastRequest.Event.Data.AgentId.Should().Be(rig.Client.AgentId);
        rig.Dispatcher.LastRequest.Event.Data.NumericValue.Should().Be(95);
        rig.Dispatcher.LastRequest.Event.Data.Presentation.Should().Be(lease.Intent.Presentation);
        rig.Dispatcher.LastRequest.Event.EventId.Should().Be(lease.Intent.EventId);
        rig.Dispatcher.LastRequest.Event.OccurrenceId.Should().Be(lease.Intent.OccurrenceId);
        rig.Dispatcher.LastRequest.SourceInstanceId.Should().NotBeEmpty();
        rig.Dispatcher.LastRequest.IdempotencyKey.Should().NotBeNullOrEmpty();
        await rig.RecordAsync(4);
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse();
        await rig.AssertOneEffectAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedRunWithLostHandoffReceiptRecoversByLookupOnlyAcrossProviderRestart(bool knownMarker)
    {
        await using var rig = await Rig.CreateAsync(postgres);
        await rig.FireAsync();
        var lease = await rig.ClaimAsync();
        var admitted = await rig.Ingress.EnqueueAsync(MonitoringFlowEventFactory.Create(lease.Intent)!);
        admitted.Disposition.Should().Be(FlowIngressDisposition.Enqueued);
        if (knownMarker) (await rig.Store.MarkOutboxHandedOffAsync(lease, admitted.RunId!.Value, default)).Should().BeTrue();
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        var completed = (await rig.Ingress.GetOutcomeAsync(rig.Client.TenantId, admitted.RunId!.Value))!;
        completed.Status.Should().Be(FlowRunStatus.Succeeded);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        if (!knownMarker)
            (await rig.Store.CompleteOutboxAsync(new(lease, MonitoringOutboxStatus.DeliveryUnknown,
                new(null, MonitoringFlowOutcomeKind.DeliveryUnknown, rig.Clock.GetUtcNow(), "lost_handoff_marker"), "lost_handoff_marker"), default)).Should().BeTrue();
        // The known case crashes after recording its real run ID and before
        // releasing its lease. The unknown case lost that marker completely.
        await using var restarted = rig.NewProvider();
        var restartedIngress = restarted.GetRequiredService<CountingIngress>();
        var restartedStore = restarted.GetRequiredService<IMonitoringStore>();
        var receipt = (await restartedStore.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 4, default)).Single();
        receipt.FlowRunId.Should().Be(knownMarker ? admitted.RunId : null);
        (await restarted.GetRequiredService<MonitoringFlowOutboxProcessor>().ReconcileReceiptAsync(receipt, default)).Should().BeTrue();
        restartedIngress.Enqueues.Should().Be(0);
        restartedIngress.Finds.Should().Be(knownMarker ? 0 : 1);
        restartedIngress.Gets.Should().Be(knownMarker ? 1 : 0);
        var state = (await restartedStore.LoadSeriesAsync(rig.Key, default))!;
        state.Occurrence!.FlowOutcome!.FlowRunId.Should().Be(admitted.RunId);
        state.Occurrence.FlowOutcome.Receipt!.IncidentId.Should().Be("bridge-incident");
        state.Occurrence.FlowOutcome.OccurredAtUtc.Should().Be(rig.Clock.GetUtcNow());
        state.Occurrence.FlowOutcome.OccurredAtUtc.Should().BeAfter(completed.CompletedAtUtc!.Value);
        (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse();
        await rig.AssertOneEffectAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sensor_occurrence_executes_published_flow_and_reconciles_its_existing_receipt(bool unified)
    {
        await using var rig = await Rig.CreateAsync(postgres, unified: unified);

        async Task DeliverOnceAsync()
        {
            var lease = await rig.ClaimAsync();
            Assert.True(await rig.Bridge.ProcessLeaseAsync(lease, default));
            var processor = rig.Provider.GetRequiredService<FlowRunProcessor>();
            Assert.True(await processor.ProcessOneAsync());
            rig.Clock.Advance(TimeSpan.FromSeconds(5));
            var receipt = Assert.Single(await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 4, default));
            Assert.True(await rig.Bridge.ReconcileReceiptAsync(receipt, default));
            Assert.Empty(await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 4, default));
            Assert.False(await processor.ProcessOneAsync());
        }

        if (unified)
        {
            await rig.FireAsync();
            await DeliverOnceAsync();
            await rig.AssertOneEffectAsync();
            var cpu = rig.Dispatcher.LastRequest!.PresentationPayload!;
            Assert.Equal(FlowAlertRouteTests.Report(false), cpu.Presentation);
            Assert.Equal(95, cpu.Context.Monitoring!.MeasuredValue);
            Assert.Null(cpu.Context.Sensor);
        }
        var source = new SensorSource(SensorSourceKind.Server);
        var condition = new SensorCondition(Guid.NewGuid(), "Availability", PublishedFlowVersionId: rig.Version.Id);
        var settings = new SensorSettings("Synthetic health", source, new HttpSensorTarget("https://health.example.test/"))
        {
            Conditions = [condition]
        };
        var budget = new SensorPollBudget(4, 2, 1, 2, 4);
        SensorDefinition definition;
        await using (var scope = rig.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var sensors = new SensorStore(db, rig.Clock, rig.Provider.GetRequiredService<MonitoringStore>());
            definition = await sensors.CreateAsync(rig.Client.TenantId, settings,
                new(rig.Authority.PrincipalId, rig.Authority.IntegrationCredentialId), default);
        }
        async Task ScheduledAsync(bool up)
        {
            await using var scope = rig.Provider.CreateAsyncScope();
            var sensors = new SensorStore(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(), rig.Clock,
                rig.Provider.GetRequiredService<MonitoringStore>());
            var next = Assert.Single((await sensors.ListAsync(definition.TenantId, new(), default)).Items).NextPollUtc!.Value;
            rig.Clock.Advance(next - rig.Clock.GetUtcNow());
            var due = Assert.Single(await sensors.AdmitDueAsync(budget, default));
            Assert.True(await sensors.CompleteAsync(due, up
                ? new(SensorOutcome.Up, SensorFailure.None, new(TotalMilliseconds: 10, HttpStatus: 200))
                : new(SensorOutcome.Down, SensorFailure.UnexpectedStatus, new(TotalMilliseconds: 12, HttpStatus: 503)), rig.Clock.GetUtcNow(), default));
        }
        for (var observation = 0; observation < 4; observation++) await ScheduledAsync(false);
        await DeliverOnceAsync();
        if (!unified) await rig.AssertOneEffectAsync();
        var key = SensorMonitoringRule.Key(definition.TenantId, new(definition.SensorId, condition.ConditionId, source));
        var occurrence = (await rig.Store.LoadSeriesAsync(key, default))!.Occurrence!;
        Assert.Equal(unified ? "bridge-incident-2" : "bridge-incident", occurrence.FlowOutcome?.Receipt?.IncidentId);
        Assert.Equal(definition.SensorId, rig.Dispatcher.LastRequest?.Event.Data?.Sensor?.Origin.SensorId);
        Assert.Null(rig.Dispatcher.LastRequest?.Event.Data?.Sensor?.Origin.Source.AgentId);
        if (!unified) return;
        var sensor = rig.Dispatcher.LastRequest!.PresentationPayload!;
        Assert.Equal(FlowAlertRouteTests.Report(true), sensor.Presentation);
        Assert.Equal(503, sensor.Context.Sensor!.HttpStatus);
        Assert.Null(sensor.Context.Monitoring);
        Assert.Contains(sensor.Context.Links, link => link.Kind == "sensor");
        Assert.DoesNotContain("health.example.test", JsonSerializer.Serialize(sensor.Context));
        Assert.Equal(2, rig.Dispatcher.Sends);
        for (var observation = 0; observation < 50; observation++) await ScheduledAsync(false);
        var continuing = (await rig.Store.LoadSeriesAsync(key, default))!.Occurrence!;
        Assert.Equal(occurrence.OccurrenceId, continuing.OccurrenceId);
        Assert.Equal(occurrence.FlowOutcome?.Receipt, continuing.FlowOutcome?.Receipt);
        Assert.Empty(await rig.Store.ClaimOutboxAsync(new(definition.TenantId, Guid.NewGuid(), 4, TimeSpan.FromMinutes(1)), default));
        for (var observation = 0; observation < condition.RecoveryCount; observation++) await ScheduledAsync(true);
        for (var observation = 0; observation < condition.BreachCount; observation++) await ScheduledAsync(false);
        await DeliverOnceAsync();
        Assert.Equal(3, rig.Dispatcher.Sends);
        Assert.NotEqual(occurrence.OccurrenceId, rig.Dispatcher.LastRequest.Event.OccurrenceId);
        var reopened = (await rig.Store.LoadSeriesAsync(key, default))!.Occurrence!;
        Assert.Equal(rig.Dispatcher.LastRequest.Event.OccurrenceId, reopened.OccurrenceId);
        Assert.Equal("bridge-incident-3", reopened.FlowOutcome?.Receipt?.IncidentId);
        await using var verification = rig.Provider.CreateAsyncScope();
        var retained = verification.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal(3, await retained.FlowActions.CountAsync(action => action.Status == FlowActionStatus.Succeeded));
        Assert.Equal(3, await retained.FlowRuns.CountAsync());
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("bypass")]
    [InlineData("principal")]
    [InlineData("credential")]
    [InlineData("credential-owner")]
    [InlineData("credential-expiry")]
    [InlineData("credential-grants")]
    public async Task RealCurrentClearBypassAndExecutionGrantsAreRecheckedAfterActionPreparation(string change)
    {
        await using var rig = await Rig.CreateAsync(postgres);
        var firing = await rig.FireAsync();
        var lease = await rig.ClaimAsync();
        await rig.Bridge.ProcessLeaseAsync(lease, default);
        rig.Dispatcher.BeforePrepare = async () =>
        {
            if (change == "clear")
            {
                var command = new MonitoringOperatorCommand(rig.Key, firing.Occurrence!.OccurrenceId,
                    Guid.Parse(rig.Authority.PrincipalId), "clear during connector preparation");
                (await rig.Actor.Ask<MonitoringStoreWriteResult>(new ClearMonitoringOccurrence(command))).Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
            }
            else if (change == "bypass")
            {
                var bypass = new MonitoringBypassDto(Guid.NewGuid(), rig.Client.TenantId, rig.Rule.RuleId, rig.Client.AgentId, "cpu",
                    Guid.Parse(rig.Authority.PrincipalId), "suppress during connector preparation", rig.Clock.GetUtcNow(), rig.Clock.GetUtcNow().AddMinutes(1));
                (await rig.Configuration.SaveBypassAsync(new(bypass, 1), default)).Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
            }
            else
            {
                await using var scope = rig.Provider.CreateAsyncScope();
                var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
                if (change == "principal")
                {
                    var roleId = await identity.PrincipalRoleAssignments.Where(row => row.PrincipalId == rig.Authority.PrincipalId)
                        .Select(row => row.RoleId).SingleAsync();
                    identity.AccessRolePermissions.Remove(await identity.AccessRolePermissions.SingleAsync(row => row.RoleId == roleId && row.Permission == NetRatelPermissions.FlowExecute));
                }
                else
                {
                    var credential = await identity.IntegrationCredentials.Include(item => item.Grants).SingleAsync();
                    if (change == "credential-owner")
                    {
                        var otherPrincipal = ApplicationPrincipal.CreateId();
                        identity.ApplicationPrincipals.Add(new() { Id = otherPrincipal });
                        credential.OwnerPrincipalId = otherPrincipal;
                    }
                    else if (change == "credential-expiry") credential.ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
                    else if (change == "credential-grants")
                        credential.Grants.Remove(credential.Grants.Single(grant => grant.Permission == NetRatelPermissions.FlowExecute));
                    else credential.RevokedAtUtc = DateTimeOffset.UtcNow;
                }
                await identity.SaveChangesAsync();
            }
        };
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        rig.Dispatcher.Preparations.Should().Be(1);
        rig.Dispatcher.Sends.Should().Be(0);
        var run = (await rig.Definitions.GetRunsAsync(rig.Client.TenantId, rig.Version.FlowId)).Single();
        run.Status.Should().Be(FlowRunStatus.Failed);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        var receipt = (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 4, default)).Single();
        (await rig.Bridge.ReconcileReceiptAsync(receipt, default)).Should().BeTrue();
        (await rig.Store.LoadSeriesAsync(rig.Key, default))!.Occurrence!.FlowOutcome!.FlowRunId.Should().Be(run.Id);
        await using var verify = rig.Provider.CreateAsyncScope();
        (await verify.ServiceProvider.GetRequiredService<OrchestratorDbContext>().FlowActions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task RepeatedUnknownReceiptObservationsPreserveHistoryAndLaterVerifiedSuccessReconciles()
    {
        await using var rig = await Rig.CreateAsync(postgres);
        await rig.FireAsync();
        var lease = await rig.ClaimAsync();
        var admitted = await rig.Ingress.EnqueueAsync(MonitoringFlowEventFactory.Create(lease.Intent)!);
        var runId = admitted.RunId!.Value;
        (await rig.Store.MarkOutboxHandedOffAsync(lease, runId, default)).Should().BeTrue();
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        // The remote effect and FlowRun succeeded, but its monitoring receipt
        // has not yet been verified after the handoff response was interrupted.
        var unknown = new MonitoringFlowOutcomeDto(runId, MonitoringFlowOutcomeKind.DeliveryUnknown,
            rig.Clock.GetUtcNow(), "receipt_verification_unknown");
        (await rig.Store.CompleteOutboxAsync(new(lease, MonitoringOutboxStatus.DeliveryUnknown,
            unknown, unknown.Code), default)).Should().BeTrue();
        var receipt = (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 4, default)).Single();
        var before = await CaptureAsync();
        for (var observation = 0; observation < 3; observation++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(5));
            (await rig.Store.ReconcileOutboxOutcomeAsync(receipt,
                unknown with { OccurredAtUtc = rig.Clock.GetUtcNow() }, default)).Should().BeTrue();
            (await CaptureAsync()).Should().Be(before);
        }
        foreach (var invalidTime in new[] { default(DateTimeOffset), rig.Clock.GetUtcNow().AddSeconds(1) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => rig.Store.ReconcileOutboxOutcomeAsync(receipt,
                unknown with { OccurredAtUtc = invalidTime }, default));
            (await CaptureAsync()).Should().Be(before);
        }

        (await rig.Bridge.ReconcileReceiptAsync(receipt, default)).Should().BeTrue();
        var after = await CaptureAsync();
        after.StateRevision.Should().Be(before.StateRevision + 1);
        after.LeaseFence.Should().Be(before.LeaseFence + 1);
        after.Status.Should().Be(MonitoringOutboxStatus.Completed);
        var outcome = (await rig.Store.LoadSeriesAsync(rig.Key, default))!.Occurrence!.FlowOutcome!;
        outcome.Outcome.Should().Be(MonitoringFlowOutcomeKind.Succeeded);
        outcome.FlowRunId.Should().Be(runId);
        outcome.Receipt.Should().Be(new MonitoringIncidentReceiptDto("bridge-incident", "bridge-tracking", "https://fixture.example/incidents/bridge"));
        rig.Ingress.Enqueues.Should().Be(1);
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse();
        await rig.AssertOneEffectAsync();

        async Task<DurableReceiptSnapshot> CaptureAsync()
        {
            await using var scope = rig.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var series = await db.MonitoringSeries.AsNoTracking().SingleAsync();
            var occurrence = await db.MonitoringOccurrences.AsNoTracking().SingleAsync();
            var outbox = await db.MonitoringFlowOutbox.AsNoTracking().SingleAsync();
            return new(series.StateRevision, series.StateJson, series.UpdatedAtUtc, occurrence.OccurrenceJson,
                outbox.LeaseFence, outbox.OutcomeJson, outbox.Status);
        }
    }

    [Fact]
    public async Task DisabledImmutablePinProducesItsRealFailedRunAndCannotResumeAfterEnable()
    {
        await using var rig = await Rig.CreateAsync(postgres);
        await rig.FireAsync();
        var definition = (await rig.Definitions.GetAsync(rig.Client.TenantId, rig.Version.FlowId))!;
        var disabled = (await rig.Definitions.SetEnabledAsync(rig.Client.TenantId, definition.Id, new(definition.Revision, false), rig.Authority.PrincipalId)).Definition!;
        (await rig.Provider.GetRequiredService<IMonitoringPublishedFlowProvider>().IsPublishedAsync(rig.Client.TenantId, rig.Version.Id, default)).Should().BeTrue();
        (await rig.Provider.GetRequiredService<IMonitoringPublishedFlowProvider>().ListPublishedAsync(rig.Client.TenantId, 200, default)).Should().BeEmpty();
        var lease = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(lease, default)).Should().BeTrue();
        var outcome = (await rig.Store.LoadSeriesAsync(rig.Key, default))!.Occurrence!.FlowOutcome!;
        outcome.FlowRunId.Should().NotBeNull(); outcome.Outcome.Should().Be(MonitoringFlowOutcomeKind.Failed);
        (await rig.Ingress.GetOutcomeAsync(rig.Client.TenantId, outcome.FlowRunId!.Value))!.Status.Should().Be(FlowRunStatus.Failed);
        await rig.Definitions.SetEnabledAsync(rig.Client.TenantId, definition.Id, new(disabled.Revision, true), rig.Authority.PrincipalId);
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse();
        rig.Dispatcher.Sends.Should().Be(0);
        (await rig.Definitions.GetRunsAsync(rig.Client.TenantId, rig.Version.FlowId)).Should().ContainSingle();
    }

    [Fact]
    public async Task ExactPersistedGuardDeniesForeignTenantAlteredEnvelopeAndClearDuringAuthorityAwait()
    {
        await using var rig = await Rig.CreateAsync(postgres);
        var firing = await rig.FireAsync(); var lease = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(lease, default)).Should().BeTrue();
        var input = MonitoringFlowEventFactory.Create(lease.Intent)!;
        await using var scope = rig.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var actual = scope.ServiceProvider.GetRequiredService<IFlowExecutionAuthorityVerifier>();
        var guard = new MonitoringFlowDispatchGuard(db, actual, rig.Clock);
        (await guard.CanDispatchAsync(input)).Allowed.Should().BeTrue();
        (await guard.CanDispatchAsync(input with { TenantId = input.TenantId + 1 })).Allowed.Should().BeFalse();
        (await guard.CanDispatchAsync(input with { Data = input.Data with { Resource = "foreign" } })).Allowed.Should().BeFalse();
        var pause = new PauseAuthority(actual);
        var delayed = new MonitoringFlowDispatchGuard(db, pause, rig.Clock);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var decision = delayed.CanDispatchAsync(input, budget.Token);
        await pause.Entered.Task.WaitAsync(budget.Token);
        try
        {
            var current = (await rig.Store.LoadSeriesAsync(rig.Key, budget.Token))!;
            var evaluator = new MonitoringSeriesEvaluator(rig.Clock);
            (await rig.Store.CommitAsync(new(evaluator.Clear(current, rig.Rule, Guid.NewGuid(), "clear during authority read"), 1), budget.Token))
                .Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
        }
        finally { pause.Resume.TrySetResult(); }
        (await decision).Allowed.Should().BeFalse();
        rig.Dispatcher.Sends.Should().Be(0);
        (await rig.Store.LoadSeriesAsync(rig.Key, budget.Token))!.Occurrence!.OccurrenceId.Should().Be(firing.Occurrence!.OccurrenceId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameScopedGuardDeniesEndedEvidenceForLegacyIntentsWithoutRetiringPresence(bool throughActor)
    {
        await using var rig = await Rig.CreateAsync(postgres);
        await rig.FireAsync();
        await rig.RemoveAdmissionProofAsync();
        var lease = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(lease, default)).Should().BeTrue();
        var input = MonitoringFlowEventFactory.Create(lease.Intent)!;
        var fence = rig.Evidence.Current!;
        await using var scope = rig.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var guard = new MonitoringFlowDispatchGuard(db,
            scope.ServiceProvider.GetRequiredService<IFlowExecutionAuthorityVerifier>(), rig.Clock);
        var originalRun = await db.FlowRuns.AsNoTracking().SingleAsync();
        var originalIntent = (await db.MonitoringFlowOutbox.AsNoTracking().SingleAsync()).IntentJson;
        (await guard.CanDispatchAsync(input)).Allowed.Should().BeTrue();

        if (throughActor)
            (await rig.Actor.Ask<MonitoringInputResult>(new EndMonitoringStream(fence))).Disposition
                .Should().Be(MonitoringInputDisposition.Accepted);
        else
            (await rig.Store.EndEvidenceStreamAsync(fence, default)).Should().BeTrue();

        var denied = await guard.CanDispatchAsync(input);
        denied.Allowed.Should().BeFalse();
        denied.Code.Should().Be("monitoring-evidence-unavailable");
        (await db.MonitoringEvidenceStreams.AsNoTracking().SingleAsync()).Active.Should().BeFalse();
        var owner = (await rig.Provider.GetRequiredService<IClientConnectionEpochStore>()
            .GetCurrentAsync(rig.Client, default))!;
        owner.Owner.Should().Be(new OwnerKey(rig.Client, fence.ConnectionId, fence.ConnectionEpoch));
        owner.IsEffective(rig.Clock.GetUtcNow()).Should().BeTrue();

        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        rig.Dispatcher.Preparations.Should().Be(0);
        rig.Dispatcher.Sends.Should().Be(0);
        rig.Ingress.Enqueues.Should().Be(1);
        var failedRun = await db.FlowRuns.AsNoTracking().SingleAsync();
        failedRun.Id.Should().Be(originalRun.Id);
        failedRun.Status.Should().Be(FlowRunStatus.Failed);
        failedRun.EventJson.Should().Be(originalRun.EventJson);
        failedRun.EventFingerprint.Should().Be(originalRun.EventFingerprint);
        (await db.MonitoringFlowOutbox.AsNoTracking().SingleAsync()).IntentJson.Should().Be(originalIntent);
        var action = await db.FlowActions.AsNoTracking().SingleAsync();
        action.Status.Should().Be(FlowActionStatus.Failed);
        action.PreparedJson.Should().BeNull();
        action.ReceiptJson.Should().BeNull();
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task SameScopedGuardDeniesTerminalOutboxAfterRealReceiptReconciliationAndPreservesV1History()
    {
        await using var rig = await Rig.CreateAsync(postgres);
        await rig.FireAsync();
        var lease = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(lease, default)).Should().BeTrue();
        var input = MonitoringFlowEventFactory.Create(lease.Intent)!;
        await using var scope = rig.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var guard = new MonitoringFlowDispatchGuard(db,
            scope.ServiceProvider.GetRequiredService<IFlowExecutionAuthorityVerifier>(), rig.Clock);
        (await guard.CanDispatchAsync(input)).Allowed.Should().BeTrue();
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        rig.Dispatcher.Sends.Should().Be(1);
        var originalHistory = await CaptureV1HistoryAsync();
        originalHistory.PreparedJson.Should().NotBeNull();
        originalHistory.ReceiptJson.Should().NotBeNull();
        (await db.FlowRuns.AsNoTracking().SingleAsync()).Status.Should().Be(FlowRunStatus.Succeeded);
        (await db.MonitoringFlowOutbox.AsNoTracking().SingleAsync()).Status.Should().Be(MonitoringOutboxStatus.Pending);

        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        var receipt = (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 4, default)).Single();
        receipt.FlowRunId.Should().Be(originalHistory.RunId);
        (await rig.Bridge.ReconcileReceiptAsync(receipt, default)).Should().BeTrue();
        var outbox = await db.MonitoringFlowOutbox.AsNoTracking().SingleAsync();
        outbox.Status.Should().Be(MonitoringOutboxStatus.Completed);
        outbox.FlowRunId.Should().Be(originalHistory.RunId);
        var outcome = (await rig.Store.LoadSeriesAsync(rig.Key, default))!.Occurrence!.FlowOutcome!;
        outcome.Outcome.Should().Be(MonitoringFlowOutcomeKind.Succeeded);
        outcome.FlowRunId.Should().Be(originalHistory.RunId);
        var persistedReceipt = JsonSerializer.Deserialize<FlowActionReceiptDto>(originalHistory.ReceiptJson!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        outcome.Receipt.Should().Be(new MonitoringIncidentReceiptDto(persistedReceipt.IncidentId,
            persistedReceipt.TrackingId, persistedReceipt.SafeLink));

        var denied = await guard.CanDispatchAsync(input);
        denied.Allowed.Should().BeFalse();
        denied.Code.Should().Be("monitoring-outbox-changed");
        (await CaptureV1HistoryAsync()).Should().Be(originalHistory);
        // Re-observing the genuine completed receipt cannot reopen the outbox or create another effect.
        (await rig.Bridge.ReconcileReceiptAsync(receipt, default)).Should().BeTrue();
        var deniedAgain = await guard.CanDispatchAsync(input);
        deniedAgain.Allowed.Should().BeFalse();
        deniedAgain.Code.Should().Be("monitoring-outbox-changed");
        (await CaptureV1HistoryAsync()).Should().Be(originalHistory);
        (await rig.Store.ListUnsettledFlowRunsAsync(rig.Client.TenantId, 4, default)).Should().BeEmpty();
        (await rig.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse();
        rig.Ingress.Enqueues.Should().Be(1);
        await rig.AssertOneEffectAsync();

        async Task<BridgeV1HistorySnapshot> CaptureV1HistoryAsync()
        {
            var run = await db.FlowRuns.AsNoTracking().SingleAsync();
            var action = await db.FlowActions.AsNoTracking().SingleAsync();
            var currentOutbox = await db.MonitoringFlowOutbox.AsNoTracking().SingleAsync();
            return new(run.Id, run.EventJson, run.EventFingerprint, currentOutbox.IntentJson,
                action.NodeId, action.IdempotencyKey, action.DraftJson, action.PreparedJson,
                action.ConnectorRevision, action.SemanticFingerprint, action.ReceiptJson);
        }
    }

    private sealed record BridgeV1HistorySnapshot(Guid RunId, string EventJson, string EventFingerprint, string IntentJson,
        Guid ActionNodeId, string IdempotencyKey, string DraftJson, string? PreparedJson,
        long? ConnectorRevision, string? SemanticFingerprint, string? ReceiptJson);

    [Theory]
    [InlineData("clear")]
    [InlineData("end")]
    [InlineData("owner-expiry")]
    public async Task DirectStartActionRechecksMonitoringAfterSuccessfulExternalReadinessWithoutMutatingV1Action(string change)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var rig = await Rig.CreateAsync(postgres);
        var firing = await rig.FireAsync();
        if (change != "clear") await rig.RemoveAdmissionProofAsync();
        var outboxLease = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(outboxLease, budget.Token)).Should().BeTrue();
        var store = rig.Provider.GetRequiredService<IFlowExecutionStore>();
        var lease = (await store.ClaimAsync(Guid.NewGuid(), budget.Token))!;
        lease.Should().NotBeNull();
        FlowIncidentActionDraft? draft = null;
        var captured = await rig.Provider.GetRequiredService<IFlowRuntimeAdapter>().ExecuteAsync(lease, (value, token) =>
        {
            token.ThrowIfCancellationRequested();
            draft = value;
            return Task.FromResult(new FlowIncidentActionResult(FlowIncidentActionResultKind.Failed, "capture-only"));
        }, budget.Token);
        captured.Status.Should().Be(FlowRunStatus.Failed);
        draft.Should().NotBeNull();
        var admitted = (await store.GetOrCreateActionAsync(lease, draft!, budget.Token))!;
        admitted.Status.Should().Be(FlowActionStatus.Pending);
        var preparation = await rig.Dispatcher.PrepareAsync(draft! with
            { ConnectorRevision = admitted.AdmittedConnectorRevision!.Value }, budget.Token);
        preparation.Status.Should().Be(FlowIncidentPreparationStatus.Ready);
        preparation.Action.Should().NotBeNull();
        (await store.SavePreparedActionAsync(lease, draft!.ActionNodeId, preparation.Action!, budget.Token)).Should().BeTrue();
        await using (var readiness = rig.Provider.CreateAsyncScope())
            (await readiness.ServiceProvider.GetRequiredService<IFlowDispatchGuard>()
                .CanDispatchAsync(lease.Event, budget.Token)).Allowed.Should().BeTrue();
        var original = await CaptureAsync();
        original.ActionStatus.Should().Be(FlowActionStatus.Pending);
        original.ActionAttempts.Should().Be(0);
        original.PreparedJson.Should().NotBeNull();
        original.ReceiptJson.Should().BeNull();
        var ownership = rig.Provider.GetRequiredService<IClientConnectionEpochStore>();
        var owner = (await ownership.GetCurrentAsync(rig.Client, budget.Token))!;
        owner.IsEffective(rig.Clock.GetUtcNow()).Should().BeTrue();
        if (change == "clear")
        {
            var command = new MonitoringOperatorCommand(rig.Key, firing.Occurrence!.OccurrenceId,
                Guid.Parse(rig.Authority.PrincipalId), "clear after successful external readiness");
            (await rig.Actor.Ask<MonitoringStoreWriteResult>(new ClearMonitoringOccurrence(command), TimeSpan.FromSeconds(30), budget.Token))
                .Disposition.Should().Be(MonitoringStoreWriteDisposition.Stored);
            var cleared = (await rig.Store.LoadSeriesAsync(rig.Key, budget.Token))!;
            cleared.Phase.Should().Be(MonitoringPhase.Cleared);
            cleared.Occurrence!.OccurrenceId.Should().Be(firing.Occurrence!.OccurrenceId);
        }
        else if (change == "end")
        {
            (await rig.Actor.Ask<MonitoringInputResult>(new EndMonitoringStream(rig.Evidence.Current!), TimeSpan.FromSeconds(30), budget.Token))
                .Disposition.Should().Be(MonitoringInputDisposition.Accepted);
        }
        else
        {
            change.Should().Be("owner-expiry");
            // Construct an expired persisted owner deadline in a fresh provider
            // scope without ending evidence, retiring the owner or expiring the Flow lease.
            await using var expiry = rig.Provider.CreateAsyncScope();
            var db = expiry.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var row = await db.ClientConnectionOwners.SingleAsync(item => item.TenantId == rig.Client.TenantId &&
                item.AgentId == rig.Client.AgentId && item.ConnectionId == owner.Owner.ConnectionId &&
                item.ConnectionEpoch == (long)owner.Owner.Epoch, budget.Token);
            var databaseNow = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"")
                .SingleAsync(budget.Token);
            row.PresenceExpiresAtUtc = databaseNow - TimeSpan.FromSeconds(1);
            await db.SaveChangesAsync(budget.Token);
        }
        var currentOwner = (await ownership.GetCurrentAsync(rig.Client, budget.Token))!;
        currentOwner.Owner.Should().Be(owner.Owner);
        currentOwner.IsEffective(rig.Clock.GetUtcNow()).Should().Be(change != "owner-expiry");
        await using (var current = rig.Provider.CreateAsyncScope())
        {
            var db = current.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var evidence = await db.MonitoringEvidenceStreams.AsNoTracking().SingleAsync(budget.Token);
            evidence.Active.Should().Be(change != "end");
            (await db.ClientConnectionOwners.AsNoTracking().SingleAsync(budget.Token)).Active.Should().BeTrue();
        }
        var beforeStart = await CaptureAsync();
        beforeStart.Should().Be(original);
        beforeStart.RunStatus.Should().Be(FlowRunStatus.Running);
        beforeStart.LeaseToken.Should().Be(lease.Token);
        beforeStart.LeaseOwner.Should().Be(lease.WorkerId);
        beforeStart.RunFence.Should().Be(lease.Fence);
        beforeStart.LeaseExpiresAtUtc.Should().Be(lease.ExpiresAtUtc);
        lease.ExpiresAtUtc.Should().BeAfter(rig.Clock.GetUtcNow());
        // Invoke the persistence boundary directly: repeating the worker's
        // external readiness check could hide a missing StartAction gate.
        var started = await store.StartActionAsync(lease, draft.ActionNodeId, budget.Token);
        if (started is { Status: FlowActionStatus.Dispatching, Request: { } request })
            await rig.Dispatcher.DispatchAsync(request, budget.Token);
        started.Should().BeNull();
        rig.Dispatcher.Sends.Should().Be(0);
        rig.Dispatcher.Preparations.Should().Be(1);
        rig.Ingress.Enqueues.Should().Be(1);
        (await CaptureAsync()).Should().Be(beforeStart);

        async Task<DirectStartActionV1Snapshot> CaptureAsync()
        {
            await using var scope = rig.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var run = await db.FlowRuns.AsNoTracking().SingleAsync(budget.Token);
            var version = await db.FlowVersions.AsNoTracking().SingleAsync(budget.Token);
            var action = await db.FlowActions.AsNoTracking().SingleAsync(budget.Token);
            var outbox = await db.MonitoringFlowOutbox.AsNoTracking().SingleAsync(budget.Token);
            var source = await db.FlowRuntimeIdentity.AsNoTracking().SingleAsync(budget.Token);
            return new(run.Id, run.EventJson, run.EventFingerprint, version.GraphJson, version.ConfigurationHash,
                source.SourceInstanceId, run.Status, run.Fence, run.LeaseToken, run.LeaseOwner, run.LeaseExpiresAtUtc,
                run.Attempts, outbox.IntentJson, action.NodeId, action.IdempotencyKey, action.DraftJson,
                action.PreparedJson, action.ConnectorRevision, action.SemanticFingerprint, action.ReceiptJson,
                action.Status, action.Attempts, action.LeaseFence, action.Code, action.NextAttemptAtUtc);
        }
    }

    private sealed record DirectStartActionV1Snapshot(Guid RunId, string EventJson, string EventFingerprint,
        string GraphJson, string ConfigurationHash, Guid SourceInstanceId, FlowRunStatus RunStatus, long RunFence,
        Guid? LeaseToken, Guid? LeaseOwner, DateTimeOffset? LeaseExpiresAtUtc, int RunAttempts, string IntentJson,
        Guid ActionNodeId, string IdempotencyKey, string DraftJson, string? PreparedJson, long? ConnectorRevision,
        string? SemanticFingerprint, string? ReceiptJson, FlowActionStatus ActionStatus, int ActionAttempts,
        long ActionLeaseFence, string? ActionCode, DateTimeOffset? ActionNextAttemptAtUtc);

    [Fact]
    public async Task DirectStartActionRejectsPostgresExpiredLeaseWithSlowInjectedClockAndLiveMonitoring()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var rig = await Rig.CreateAsync(postgres);
        await rig.FireAsync();
        var outboxLease = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(outboxLease, budget.Token)).Should().BeTrue();
        var store = rig.Provider.GetRequiredService<IFlowExecutionStore>();
        var lease = (await store.ClaimAsync(Guid.NewGuid(), budget.Token))!;
        lease.Should().NotBeNull();
        FlowIncidentActionDraft? draft = null;
        var captured = await rig.Provider.GetRequiredService<IFlowRuntimeAdapter>().ExecuteAsync(lease, (value, token) =>
        {
            token.ThrowIfCancellationRequested();
            draft = value;
            return Task.FromResult(new FlowIncidentActionResult(FlowIncidentActionResultKind.Failed, "capture-only"));
        }, budget.Token);
        captured.Status.Should().Be(FlowRunStatus.Failed);
        draft.Should().NotBeNull();
        var admitted = (await store.GetOrCreateActionAsync(lease, draft!, budget.Token))!;
        admitted.Status.Should().Be(FlowActionStatus.Pending);
        var preparation = await rig.Dispatcher.PrepareAsync(draft! with
            { ConnectorRevision = admitted.AdmittedConnectorRevision!.Value }, budget.Token);
        preparation.Status.Should().Be(FlowIncidentPreparationStatus.Ready);
        preparation.Action.Should().NotBeNull();
        (await store.SavePreparedActionAsync(lease, draft!.ActionNodeId, preparation.Action!, budget.Token)).Should().BeTrue();
        await using (var readiness = rig.Provider.CreateAsyncScope())
            (await readiness.ServiceProvider.GetRequiredService<IFlowDispatchGuard>()
                .CanDispatchAsync(lease.Event, budget.Token)).Allowed.Should().BeTrue();

        var fixedInjectedNow = rig.Clock.GetUtcNow();
        DateTimeOffset expiredDeadline;
        await using (var expiry = rig.Provider.CreateAsyncScope())
        {
            var db = expiry.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            using var pollBudget = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            pollBudget.CancelAfter(TimeSpan.FromSeconds(10));
            DateTimeOffset databaseNow;
            // Let the real database clock pass the fixed fixture clock without
            // making current evidence future-dated or changing owner deadlines.
            do
            {
                databaseNow = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"")
                    .SingleAsync(pollBudget.Token);
                if (databaseNow > fixedInjectedNow + TimeSpan.FromMilliseconds(500)) break;
                await Task.Delay(TimeSpan.FromMilliseconds(25), pollBudget.Token);
            } while (true);
            expiredDeadline = databaseNow - TimeSpan.FromMilliseconds(250);
            expiredDeadline.Should().BeAfter(fixedInjectedNow);
            expiredDeadline.Should().BeBefore(databaseNow);
            var run = await db.FlowRuns.SingleAsync(row => row.TenantId == lease.Event.TenantId && row.Id == lease.RunId, budget.Token);
            run.LeaseToken.Should().Be(lease.Token);
            run.LeaseOwner.Should().Be(lease.WorkerId);
            run.Fence.Should().Be(lease.Fence);
            run.LeaseExpiresAtUtc = expiredDeadline;
            await db.SaveChangesAsync(budget.Token);
        }
        lease = lease with { ExpiresAtUtc = expiredDeadline };
        rig.Clock.GetUtcNow().Should().Be(fixedInjectedNow);
        lease.ExpiresAtUtc.Should().BeAfter(rig.Clock.GetUtcNow());

        // Prove the owner/evidence/occurrence/outbox remain genuinely admissible
        // in a caller transaction; refusal must come from the Flow lease deadline.
        await using (var current = rig.Provider.CreateAsyncScope())
        {
            var db = current.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(budget.Token);
            (await current.ServiceProvider.GetRequiredService<IFlowExecutionAuthorityVerifier>()
                .AuthorizeAsync(lease.Event.TenantId, lease.Event.Authority, budget.Token)).Should().BeTrue();
            (await MonitoringStore.LockAndAdmitFlowAsync(db, lease.Event, lease.RunId, rig.Clock, budget.Token))
                .Allowed.Should().BeTrue();
            var databaseNow = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"")
                .SingleAsync(budget.Token);
            lease.ExpiresAtUtc.Should().BeBefore(databaseNow);
            (await db.MonitoringEvidenceStreams.AsNoTracking().SingleAsync(budget.Token)).Active.Should().BeTrue();
            (await db.ClientConnectionOwners.AsNoTracking().SingleAsync(budget.Token)).Active.Should().BeTrue();
            await transaction.RollbackAsync(budget.Token);
        }
        var beforeStart = await CaptureAsync();
        beforeStart.RunStatus.Should().Be(FlowRunStatus.Running);
        beforeStart.LeaseToken.Should().Be(lease.Token);
        beforeStart.LeaseOwner.Should().Be(lease.WorkerId);
        beforeStart.RunFence.Should().Be(lease.Fence);
        beforeStart.LeaseExpiresAtUtc.Should().Be(lease.ExpiresAtUtc);
        beforeStart.ActionStatus.Should().Be(FlowActionStatus.Pending);
        beforeStart.ActionAttempts.Should().Be(0);
        beforeStart.PreparedJson.Should().NotBeNull();
        beforeStart.ReceiptJson.Should().BeNull();
        var started = await store.StartActionAsync(lease, draft!.ActionNodeId, budget.Token);
        if (started is { Status: FlowActionStatus.Dispatching, Request: { } request })
            await rig.Dispatcher.DispatchAsync(request, budget.Token);
        started.Should().BeNull();
        rig.Dispatcher.Sends.Should().Be(0);
        rig.Dispatcher.Preparations.Should().Be(1);
        rig.Ingress.Enqueues.Should().Be(1);
        rig.Clock.GetUtcNow().Should().Be(fixedInjectedNow);
        (await CaptureAsync()).Should().Be(beforeStart);

        async Task<DirectStartActionV1Snapshot> CaptureAsync()
        {
            await using var scope = rig.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var run = await db.FlowRuns.AsNoTracking().SingleAsync(budget.Token);
            var version = await db.FlowVersions.AsNoTracking().SingleAsync(budget.Token);
            var action = await db.FlowActions.AsNoTracking().SingleAsync(budget.Token);
            var outbox = await db.MonitoringFlowOutbox.AsNoTracking().SingleAsync(budget.Token);
            var source = await db.FlowRuntimeIdentity.AsNoTracking().SingleAsync(budget.Token);
            return new(run.Id, run.EventJson, run.EventFingerprint, version.GraphJson, version.ConfigurationHash,
                source.SourceInstanceId, run.Status, run.Fence, run.LeaseToken, run.LeaseOwner, run.LeaseExpiresAtUtc,
                run.Attempts, outbox.IntentJson, action.NodeId, action.IdempotencyKey, action.DraftJson,
                action.PreparedJson, action.ConnectorRevision, action.SemanticFingerprint, action.ReceiptJson,
                action.Status, action.Attempts, action.LeaseFence, action.Code, action.NextAttemptAtUtc);
        }
    }

    [Fact]
    public async Task DirectStartActionRollsBackSavedDispatchingWhenOriginalOwnerDeadlineExpiresBeforeCommit()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var rig = await Rig.CreateAsync(postgres);
        await rig.FireAsync();
        await rig.RemoveAdmissionProofAsync();
        var outboxLease = await rig.ClaimAsync();
        (await rig.Bridge.ProcessLeaseAsync(outboxLease, budget.Token)).Should().BeTrue();
        var store = rig.Provider.GetRequiredService<IFlowExecutionStore>();
        var lease = (await store.ClaimAsync(Guid.NewGuid(), budget.Token))!;
        lease.Should().NotBeNull();
        FlowIncidentActionDraft? draft = null;
        var captured = await rig.Provider.GetRequiredService<IFlowRuntimeAdapter>().ExecuteAsync(lease, (value, token) =>
        {
            token.ThrowIfCancellationRequested();
            draft = value;
            return Task.FromResult(new FlowIncidentActionResult(FlowIncidentActionResultKind.Failed, "capture-only"));
        }, budget.Token);
        captured.Status.Should().Be(FlowRunStatus.Failed);
        draft.Should().NotBeNull();
        var admitted = (await store.GetOrCreateActionAsync(lease, draft!, budget.Token))!;
        admitted.Status.Should().Be(FlowActionStatus.Pending);
        var preparation = await rig.Dispatcher.PrepareAsync(draft! with
            { ConnectorRevision = admitted.AdmittedConnectorRevision!.Value }, budget.Token);
        preparation.Status.Should().Be(FlowIncidentPreparationStatus.Ready);
        preparation.Action.Should().NotBeNull();
        (await store.SavePreparedActionAsync(lease, draft!.ActionNodeId, preparation.Action!, budget.Token)).Should().BeTrue();
        var ownership = rig.Provider.GetRequiredService<IClientConnectionEpochStore>();
        var originalOwner = (await ownership.GetCurrentAsync(rig.Client, budget.Token))!;
        originalOwner.IsEffective(rig.Clock.GetUtcNow()).Should().BeTrue();
        originalOwner.PresenceExpiresAtUtc.Should().Be(originalOwner.LastReceivedAtUtc.AddSeconds(60));
        originalOwner.AuthenticationExpiresAtUtc.Should().Be(originalOwner.LastReceivedAtUtc.AddMinutes(10));
        var afterOriginalDeadline = originalOwner.PresenceExpiresAtUtc.AddTicks(TimeSpan.TicksPerMicrosecond);
        // FireAsync advanced the existing clock before the Flow lease was claimed:
        // the unmodified 60-second lease still outlives this original owner deadline.
        afterOriginalDeadline.Should().BeBefore(lease.ExpiresAtUtc);
        afterOriginalDeadline.Should().BeBefore(originalOwner.AuthenticationExpiresAtUtc);
        afterOriginalDeadline.Should().BeBefore(outboxLease.LeaseExpiresAtUtc);
        await using (var readiness = rig.Provider.CreateAsyncScope())
        {
            var db = readiness.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(budget.Token);
            (await readiness.ServiceProvider.GetRequiredService<IFlowTransactionAdmission>()
                .CanStartActionAsync(db, lease, budget.Token)).Allowed.Should().BeTrue();
            await transaction.RollbackAsync(budget.Token);
        }
        var original = await CaptureAsync();
        var pause = new PauseSavedDispatching(rig.Client.TenantId, lease.RunId, draft.ActionNodeId);
        await using var writer = rig.NewProvider(pause);
        var starting = writer.GetRequiredService<IFlowExecutionStore>()
            .StartActionAsync(lease, draft.ActionNodeId, budget.Token);
        try
        {
            await pause.Entered.Task.WaitAsync(budget.Token);
            pause.TransactionId.Should().NotBe(Guid.Empty);
            pause.SavedAttempts.Should().Be(1);
            starting.IsCompleted.Should().BeFalse();
            // A separate context sees only the committed Pending action while
            // the real SavedChangesAsync continuation still owns its transaction.
            (await CaptureAsync()).Should().Be(original);
            rig.Clock.Advance(afterOriginalDeadline - rig.Clock.GetUtcNow());
            rig.Clock.GetUtcNow().Should().Be(afterOriginalDeadline);
            lease.ExpiresAtUtc.Should().BeAfter(rig.Clock.GetUtcNow());
            outboxLease.LeaseExpiresAtUtc.Should().BeAfter(rig.Clock.GetUtcNow());
            originalOwner.AuthenticationExpiresAtUtc.Should().BeAfter(rig.Clock.GetUtcNow());
        }
        finally
        {
            pause.Resume.TrySetResult();
            // Observe the actual continuation before disposing its scoped provider,
            // including when an assertion above fails or the finite budget cancels.
            await starting;
        }
        var started = await starting;
        if (started is { Status: FlowActionStatus.Dispatching, Request: { } request })
            await rig.Dispatcher.DispatchAsync(request, budget.Token);
        started.Should().BeNull();
        pause.Calls.Should().Be(1);
        rig.Dispatcher.Preparations.Should().Be(1);
        rig.Dispatcher.Sends.Should().Be(0);
        rig.Ingress.Enqueues.Should().Be(1);
        (await CaptureAsync()).Should().Be(original);
        var currentOwner = (await ownership.GetCurrentAsync(rig.Client, budget.Token))!;
        currentOwner.Should().BeEquivalentTo(originalOwner with { Active = false });
        currentOwner.Active.Should().BeFalse();
        currentOwner.IsEffective(rig.Clock.GetUtcNow()).Should().BeFalse();
        await using (var current = rig.Provider.CreateAsyncScope())
        {
            var db = current.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var action = await db.FlowActions.AsNoTracking().SingleAsync(budget.Token);
            action.Status.Should().Be(FlowActionStatus.Pending);
            action.Attempts.Should().Be(0);
            action.ReceiptJson.Should().BeNull();
            (await db.MonitoringEvidenceStreams.AsNoTracking().SingleAsync(budget.Token)).Active.Should().BeTrue();
            (await db.ClientConnectionOwners.AsNoTracking().SingleAsync(budget.Token)).Active.Should().BeTrue();
            (await current.ServiceProvider.GetRequiredService<IFlowExecutionAuthorityVerifier>()
                .AuthorizeAsync(lease.Event.TenantId, lease.Event.Authority, budget.Token)).Should().BeTrue();
            await using var transaction = await db.Database.BeginTransactionAsync(budget.Token);
            var denial = await current.ServiceProvider.GetRequiredService<IFlowTransactionAdmission>()
                .CanStartActionAsync(db, lease, budget.Token);
            denial.Allowed.Should().BeFalse();
            denial.Code.Should().Be("monitoring-owner-unavailable");
            await transaction.RollbackAsync(budget.Token);
        }

        async Task<string> CaptureAsync()
        {
            await using var scope = rig.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            // Fresh independent reads compare all persisted scalar columns,
            // including original deadlines, run/action attempts and receipt/history.
            return JsonSerializer.Serialize(new
            {
                Definition = await db.FlowDefinitions.AsNoTracking().SingleAsync(budget.Token),
                Version = await db.FlowVersions.AsNoTracking().SingleAsync(budget.Token),
                Run = await db.FlowRuns.AsNoTracking().SingleAsync(budget.Token),
                Action = await db.FlowActions.AsNoTracking().SingleAsync(budget.Token),
                Source = await db.FlowRuntimeIdentity.AsNoTracking().SingleAsync(budget.Token),
                Outbox = await db.MonitoringFlowOutbox.AsNoTracking().SingleAsync(budget.Token),
                Series = await db.MonitoringSeries.AsNoTracking().SingleAsync(budget.Token),
                Event = await db.MonitoringEvents.AsNoTracking().SingleAsync(budget.Token),
                Occurrence = await db.MonitoringOccurrences.AsNoTracking().SingleAsync(budget.Token),
                Audits = await db.FlowAudits.AsNoTracking().OrderBy(row => row.Id).ToListAsync(budget.Token),
                Evidence = await db.MonitoringEvidenceStreams.AsNoTracking().SingleAsync(budget.Token),
                Owner = await db.ClientConnectionOwners.AsNoTracking().SingleAsync(budget.Token)
            });
        }
    }

    private sealed class PauseSavedDispatching(int tenantId, Guid runId, Guid nodeId) : SaveChangesInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Guid TransactionId { get; private set; }
        public int SavedAttempts { get; private set; }
        public int Calls { get; private set; }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not OrchestratorDbContext db ||
                !db.ChangeTracker.Entries<FlowActionRecord>().Any(entry => entry.Entity.TenantId == tenantId &&
                    entry.Entity.RunId == runId && entry.Entity.NodeId == nodeId &&
                    entry.Entity.Status == FlowActionStatus.Dispatching)) return result;
            var transaction = db.Database.CurrentTransaction;
            transaction.Should().NotBeNull();
            TransactionId = transaction!.TransactionId;
            result.Should().Be(1);
            // Read the actual row after PostgreSQL accepted UPDATE, within the
            // very same still-open transaction: an in-memory mutation is insufficient.
            var saved = await db.FlowActions.AsNoTracking().SingleAsync(row => row.TenantId == tenantId &&
                row.RunId == runId && row.NodeId == nodeId, cancellationToken);
            saved.Status.Should().Be(FlowActionStatus.Dispatching);
            saved.Attempts.Should().Be(1);
            saved.ReceiptJson.Should().BeNull();
            SavedAttempts = saved.Attempts;
            Calls++;
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class PauseAuthority(IFlowExecutionAuthorityVerifier actual) : IFlowExecutionAuthorityVerifier
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<bool> AuthorizeAsync(int tenant, FlowExecutionAuthorityDto authority, CancellationToken ct = default)
        {
            var authorized = await actual.AuthorizeAsync(tenant, authority, ct);
            Entered.TrySetResult(); await Resume.Task.WaitAsync(ct); return authorized;
        }
    }

    private sealed record DurableReceiptSnapshot(ulong StateRevision, string StateJson, DateTimeOffset UpdatedAtUtc,
        string OccurrenceJson, long LeaseFence, string? OutcomeJson, MonitoringOutboxStatus Status);

    private sealed class Rig : IAsyncDisposable
    {
        public required string Connection { get; init; }
        public bool WithAi { get; init; }
        public bool Unified { get; init; }
        public AutomatedInvestigationTestDaemon Daemon { get; } = new();
        public Guid DefaultPromptId { get; private set; }
        public Guid OptionalPromptId { get; private set; }
        private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();
        public Clock Clock { get; } = new();
        public ClientKey Client { get; } = new(17, Guid.NewGuid());
        public FlowExecutionAuthorityDto Authority { get; } = new(ApplicationPrincipal.CreateId(), ApplicationPrincipal.CreateId());
        public EvidenceSource Evidence { get; } = new();
        public Dispatcher Dispatcher { get; } = new();
        public ServiceProvider Provider { get; private set; } = null!;
        public ActorSystem System { get; private set; } = null!;
        public IActorRef Actor { get; private set; } = null!;
        public FlowVersionDto Version { get; private set; } = null!;
        public MonitoringRuleDto Rule { get; private set; } = null!;
        public IMonitoringStore Store => Provider.GetRequiredService<IMonitoringStore>();
        public IMonitoringConfigurationStore Configuration => Provider.GetRequiredService<IMonitoringConfigurationStore>();
        public IFlowDefinitionService Definitions => Provider.GetRequiredService<IFlowDefinitionService>();
        public CountingIngress Ingress => Provider.GetRequiredService<CountingIngress>();
        public MonitoringFlowOutboxProcessor Bridge => Provider.GetRequiredService<MonitoringFlowOutboxProcessor>();
        public MonitoringSeriesKey Key => new(Client.TenantId, Rule.RuleId, Client.AgentId, "cpu");

        public static async Task<Rig> CreateAsync(PostgreSqlPersistenceFixture postgres, bool withAi = false, bool unified = false)
        {
            var rig = new Rig { Connection = await postgres.CreateOrchestratorDatabaseAsync(), WithAi = withAi, Unified = unified };
            rig.Provider = rig.NewProvider();
            if (unified) rig.Dispatcher.Scopes = rig.Provider.GetRequiredService<IServiceScopeFactory>();
            await using (var scope = rig.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                db.Tenants.Add(new() { Id = rig.Client.TenantId, Name = "Bridge tenant" });
                db.Agents.Add(new() { Id = rig.Client.AgentId, TenantId = rig.Client.TenantId, CreatedAtUtc = rig.Clock.GetUtcNow() });
                db.RatelDeskConnectors.Add(new() { TenantId = rig.Client.TenantId, Id = FlowTestData.ConnectorId, Revision = 1,
                    RowVersion = 1, OwnerPrincipalId = rig.Authority.PrincipalId, ConfigurationJson = "{}" });
                await db.SaveChangesAsync();
                var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
                await identity.Database.MigrateAsync();
                identity.ApplicationPrincipals.Add(new() { Id = rig.Authority.PrincipalId });
                var role = new AccessRole { Name = "Exact tenant flow execution" };
                role.Permissions.Add(new() { RoleId = role.Id, Permission = NetRatelPermissions.FlowRead });
                role.Permissions.Add(new() { RoleId = role.Id, Permission = NetRatelPermissions.FlowExecute });
                if (withAi)
                    foreach (var permission in new[] { NetRatelPermissions.TelemetryRead, NetRatelPermissions.SecretUse, NetRatelPermissions.MonitoringRead, NetRatelPermissions.ClientManagement })
                        role.Permissions.Add(new() { RoleId = role.Id, Permission = permission });
                identity.AccessRoles.Add(role);
                identity.PrincipalRoleAssignments.Add(new() { PrincipalId = rig.Authority.PrincipalId, RoleId = role.Id, TenantId = rig.Client.TenantId });
                identity.IntegrationCredentials.Add(new()
                {
                    Id = rig.Authority.IntegrationCredentialId!, PublicId = "bridge-fixture-public-id",
                    OwnerPrincipalId = rig.Authority.PrincipalId, Name = "Pinned bridge credential", Purpose = IntegrationCredentialPurpose.Api,
                    TokenPrefix = "nrt_ic_fixture", SecretHash = "deterministic-test-only", ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(2),
                    Grants = [new() { CredentialId = rig.Authority.IntegrationCredentialId!, TenantId = rig.Client.TenantId, Permission = NetRatelPermissions.FlowRead },
                        new() { CredentialId = rig.Authority.IntegrationCredentialId!, TenantId = rig.Client.TenantId, Permission = NetRatelPermissions.FlowExecute }]
                });
                if (withAi)
                {
                    var credential = identity.IntegrationCredentials.Local.Single();
                    foreach (var permission in new[] { NetRatelPermissions.TelemetryRead, NetRatelPermissions.SecretUse, NetRatelPermissions.MonitoringRead, NetRatelPermissions.ClientManagement })
                        credential.Grants.Add(new() { CredentialId = credential.Id, TenantId = rig.Client.TenantId, Permission = permission });
                }
                await identity.SaveChangesAsync();
            }
            FlowGraphDto graph = FlowTestData.Graph();
            if (unified)
            {
                var both = FlowAlertRouteTests.Reviewed(shared: true);
                graph = both with { Nodes = both.Nodes.Select(node => node with { SupportGroup = null }).ToArray() };
            }
            if (withAi)
            {
                await using var scope = rig.Provider.CreateAsyncScope();
                var profile = scope.ServiceProvider.GetRequiredService<NetclawProfileService>();
                var paired = await profile.PairAsync(17, new("https://netclaw.example", "test-code"), rig.Authority.PrincipalId, default);
                paired.Success.Should().BeTrue();
                var connection = await profile.GetAsync(17);
                var library = scope.ServiceProvider.GetRequiredService<PromptLibraryService>();
                var tenantDefault = await library.CreateAsync(17, new("Tenant default", null, "Keep the original alert and request approval for changes."), rig.Authority.PrincipalId);
                rig.DefaultPromptId = tenantDefault.Summary.Id;
                await library.SetDefaultAsync(17, new(rig.DefaultPromptId, 0, 1));
                var optional = await library.CreateAsync(17, new("Hypervisor storage", "Read-only storage checks", "Use read-only hypervisor storage checks and escalate with evidence."), rig.Authority.PrincipalId);
                rig.OptionalPromptId = optional.Summary.Id;
                graph = FlowTestData.AiGraph();
                graph = graph with { Nodes = graph.Nodes.Select(node => node.Kind == FlowNodeKind.InvestigateWithAi
                    ? node with { ConnectorId = connection.Id, ConnectorRevision = connection.Revision,
                        AiSettings = new() { OptionalPrompts = [new(rig.OptionalPromptId, 1)] } } : node).ToArray() };
            }
            var flow = (await rig.Definitions.CreateAsync(rig.Client.TenantId, new("Actual bridge flow"), rig.Authority.PrincipalId)).Definition!;
            var draft = (await rig.Definitions.SaveDraftAsync(rig.Client.TenantId, flow.Id,
                new(flow.Revision, flow.Name, graph), rig.Authority.PrincipalId)).Definition!;
            var published = await rig.Definitions.PublishAsync(rig.Client.TenantId, flow.Id, new(draft.Revision), rig.Authority);
            published.Disposition.Should().Be(FlowWriteDisposition.Stored); rig.Version = published.Version!;
            rig.Clock.ResetToSystem();
            var ownership = rig.Provider.GetRequiredService<IClientConnectionEpochStore>();
            var now = rig.Clock.GetUtcNow();
            var reservation = (await ownership.ReserveAsync(new(rig.Client, Guid.NewGuid(), Guid.NewGuid(), 0, now,
                now.AddSeconds(30), now.AddMinutes(10), new("bridge-provider", ["presence"], null)), default)).Reservation!;
            (await ownership.CommitAsync(reservation, new(reservation.Owner, 1, rig.Clock.GetUtcNow()), default)).Disposition.Should().Be(OwnershipDisposition.Accepted);
            rig.Rule = new(rig.Client.TenantId, Guid.NewGuid(), 1, 1, "Bridge CPU threshold", true, MonitoringSeverity.Critical,
                new(MonitoringTargetMode.Selected, [rig.Client.AgentId], []),
                new(MonitoringMetricKind.CpuUsagePercent, MonitoringNumericUnit.Percent, 90, 75, null, null, []),
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5), rig.Version.Id,
                rig.Authority.PrincipalId, rig.Authority.IntegrationCredentialId);
            (await rig.Configuration.SaveRuleAsync(new(rig.Rule, 0, Guid.Parse(rig.Authority.PrincipalId), "Configure actual bridge proof"), default)).Disposition.Should().Be(MonitoringConfigurationWriteDisposition.Stored);
            rig.System = ActorSystem.Create("bridge-pg-" + Guid.NewGuid().ToString("N"));
            rig.Actor = rig.System.ActorOf(ClientMonitoringRouterActor.Props(rig.Store, rig.Configuration,
                rig.Provider.GetRequiredService<IMonitoringClientDirectory>(), rig.Clock));
            // The registration lease runs against PostgreSQL time. Set up the rule and actor before reserving it.
            rig.Evidence.Current = (await rig.Store.ReserveEvidenceRegistrationAsync(rig.Client, reservation.Owner.ConnectionId,
                reservation.Owner.Epoch, Guid.NewGuid(), default))!;
            (await rig.Actor.Ask<MonitoringInputResult>(new BeginMonitoringStream(rig.Evidence.Current))).Disposition.Should().Be(MonitoringInputDisposition.Accepted);
            return rig;
        }

        public ServiceProvider NewProvider(IInterceptor? interceptor = null)
        {
            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton(new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10)));
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddDbContext<OrchestratorDbContext>(options =>
            {
                options.UseNpgsql(Connection);
                if (interceptor is not null) options.AddInterceptors(interceptor);
            });
            services.AddDbContext<NetRatelIdentityDbContext>(options => options.UseNpgsql(Connection));
            services.AddScoped<IEffectiveAccessService, EffectiveAccessService>();
            services.AddSingleton(Evidence);
            services.AddSingleton<IMonitoringClientDirectory, Directory>();
            services.AddNetRatelClientServicesPersistence().AddNetRatelMonitoringPersistence().AddNetRatelFlows();
            if (WithAi)
            {
                services.AddSingleton(protection);
                services.AddSingleton<INetclawPairingService>(Daemon);
                services.AddSingleton<IAiAssistantChatClientFactory>(Daemon);
                services.AddScoped<NetclawProfileService>(); services.AddScoped<NetclawAuthority>(); services.AddScoped<InvestigationStore>();
                services.AddScoped<PromptLibraryService>(); services.AddScoped<IPromptLibraryService>(provider => provider.GetRequiredService<PromptLibraryService>());
                services.AddScoped<NetclawFlowConnector>(); services.AddSingleton<NetclawInvestigationWorker>();
                services.AddScoped<IFlowConnectorCatalog, AiCatalog>();
            }
            else services.AddSingleton<IFlowConnectorCatalog, Catalog>();
            if (Unified) RatelDeskConnectorReadinessTests.AddAlertReports(services, Client.TenantId);
            services.AddSingleton<IFlowIncidentActionDispatcher>(Dispatcher);
            services.AddMonitoringFlowBridge();
            services.AddSingleton<CountingIngress>(provider => new(provider.GetRequiredService<FlowPersistenceService>()));
            services.Replace(ServiceDescriptor.Singleton<IFlowEventIngress>(provider => provider.GetRequiredService<CountingIngress>()));
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        }

        public async Task<MonitoringSeriesState> FireAsync()
        {
            for (ulong sequence = 1; sequence <= 3; sequence++) await RecordAsync(sequence);
            var state = (await Store.LoadSeriesAsync(Key, default))!;
            state.Phase.Should().Be(MonitoringPhase.Firing);
            return state;
        }
        public async Task RecordAsync(ulong sequence, double usage = 95)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            var fence = Evidence.Current!;
            var telemetry = new MonitoringTelemetryInput(fence, new(Client, fence.ConnectionEpoch, sequence,
                Clock.GetUtcNow(), Clock.GetUtcNow(), new(usage, null, null), null, [], [], null, IsAuthoritative: true));
            (await Actor.Ask<MonitoringInputResult>(new RecordMonitoringTelemetry(telemetry))).Disposition.Should().Be(MonitoringInputDisposition.Accepted);
        }
        public async Task<MonitoringOutboxLease> ClaimAsync() =>
            (await Store.ClaimOutboxAsync(new(Client.TenantId, Guid.NewGuid(), 4, TimeSpan.FromMinutes(1)), default)).Single();

        public Task RemoveAdmissionProofAsync() => MonitoringStorePostgresTests.UseLegacyOutboxIntentsAsync(Provider);
        public async Task AssertOneEffectAsync()
        {
            await using var scope = Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            (await db.MonitoringEvents.CountAsync()).Should().Be(1);
            (await db.MonitoringFlowOutbox.CountAsync()).Should().Be(1);
            (await db.FlowRuns.CountAsync()).Should().Be(1);
            var action = await db.FlowActions.SingleAsync();
            action.Status.Should().Be(FlowActionStatus.Succeeded);
            JsonSerializer.Deserialize<FlowActionReceiptDto>(action.ReceiptJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.IncidentId.Should().Be("bridge-incident");
            Dispatcher.Sends.Should().Be(1);
        }
        public async ValueTask DisposeAsync()
        {
            if (System is not null) await System.Terminate();
            await Provider.DisposeAsync();
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = ReadSystemAtPostgresPrecision();
        public void ResetToSystem() => _now = ReadSystemAtPostgresPrecision();
        private static DateTimeOffset ReadSystemAtPostgresPrecision()
        {
            var now = DateTimeOffset.UtcNow;
            return new(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        }
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
    private sealed class EvidenceSource { public MonitoringEvidenceFence? Current { get; set; } }
    private sealed class Directory(IMonitoringAgentEligibility eligibility, EvidenceSource source) : IMonitoringClientDirectory
    {
        public Task<ImmutableArray<Guid>> GetEligibleAgentsAsync(int tenantId, CancellationToken cancellationToken) => eligibility.GetEligibleAgentsAsync(tenantId, cancellationToken);
        public Task<bool> IsEligibleAsync(ClientKey client, CancellationToken cancellationToken) => eligibility.IsEligibleAsync(client, cancellationToken);
        public Task<bool> IsPresentedEvidenceAsync(MonitoringEvidenceFence fence, CancellationToken cancellationToken) => Task.FromResult(fence == source.Current);
        public Task<MonitoringEvidenceFence?> GetCurrentEvidenceAsync(ClientKey client, CancellationToken cancellationToken) =>
            Task.FromResult(source.Current?.Client == client ? source.Current : null);
    }
    private sealed class Catalog : IFlowConnectorCatalog
    {
        public Task<FlowConnectorReferenceDto?> GetAsync(int tenantId, Guid connectorId, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default) =>
            Task.FromResult<FlowConnectorReferenceDto?>(tenantId == 17 && connectorId == FlowTestData.ConnectorId
                ? new(connectorId, tenantId, "Deterministic in-process receiver", true, true, Revision: 1) : null);
        public async Task<IReadOnlyList<FlowConnectorReferenceDto>> ListAsync(int tenantId, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default) =>
            (await GetAsync(tenantId, FlowTestData.ConnectorId, authority, cancellationToken)) is { } item ? [item] : [];
    }
    private sealed class AiCatalog(NetclawFlowConnector ai) : IFlowConnectorCatalog
    {
        private readonly Catalog incident = new();
        public async Task<FlowConnectorReferenceDto?> GetAsync(int tenantId, Guid connectorId, FlowExecutionAuthorityDto authority, CancellationToken ct = default) =>
            await incident.GetAsync(tenantId, connectorId, authority, ct) ?? await ai.GetAsync(tenantId, connectorId, authority, ct);
        public async Task<IReadOnlyList<FlowConnectorReferenceDto>> ListAsync(int tenantId, FlowExecutionAuthorityDto authority, CancellationToken ct = default) =>
            [.. await incident.ListAsync(tenantId, authority, ct), .. await ai.ListAsync(tenantId, authority, ct)];
    }
    private sealed class SyntheticPublicSettings : IServicePublicSettingsResolver
    {
        public Task<ServicePublicSettingsEffective> ResolveAsync(CancellationToken ct = default) => Task.FromResult(
            new ServicePublicSettingsEffective(new ServiceIdentityOptions { WebBaseUrl = "https://web.example.test" }, 1, []));
    }

    private sealed class Dispatcher : IFlowIncidentActionDispatcher
    {
        public IServiceScopeFactory? Scopes { get; set; }
        public int Preparations { get; private set; }
        public int Sends { get; private set; }
        public FlowIncidentActionRequest? LastRequest { get; private set; }
        public Func<Task>? BeforePrepare { get; set; }
        public async Task<FlowIncidentPreparationResult> PrepareAsync(FlowIncidentActionDraft draft, CancellationToken cancellationToken = default)
        {
            Preparations++;
            if (BeforePrepare is not null) await BeforePrepare();
            var prepared = FlowTestData.Prepared(draft);
            if (draft.IncidentPresentation is { } pin)
            {
                await using var scope = Scopes!.CreateAsyncScope();
                var noJobs = System.Reflection.DispatchProxy.Create<IJobRunService, API.MonitoringFlowBridgeTests.InterfaceProxy>();
                var builder = new AutomationIncidentContextBuilder(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(),
                    noJobs, scope.ServiceProvider.GetRequiredService<IEffectiveAccessService>(), new SyntheticPublicSettings());
                var context = await builder.BuildAsync(draft, cancellationToken);
                prepared = prepared with { PresentationPayload = new(AutomationTraceContract.IncidentVersion,
                    new(prepared.Target.OrganizationId, prepared.Target.CustomerId, null, [], 2), pin, context) };
                prepared = prepared with { SemanticFingerprint = FlowContractValidation.Fingerprint(prepared) };
            }
            return new(FlowIncidentPreparationStatus.Ready, prepared);
        }
        public Task<FlowIncidentActionResult> DispatchAsync(FlowIncidentActionRequest action, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Sends++; LastRequest = action;
            var suffix = Sends == 1 ? "" : $"-{Sends}";
            return Task.FromResult(new FlowIncidentActionResult(FlowIncidentActionResultKind.Succeeded, "incident-created",
                new($"bridge-incident{suffix}", $"bridge-tracking{suffix}", $"https://fixture.example/incidents/bridge{suffix}")));
        }
    }
    private sealed class CountingIngress(IFlowEventIngress inner) : IFlowEventIngress
    {
        public bool LoseNextEnqueueReply { get; set; }
        public int Enqueues { get; private set; }
        public int Finds { get; private set; }
        public int Gets { get; private set; }
        public async Task<FlowIngressResult> EnqueueAsync(FlowEventEnvelope input, CancellationToken cancellationToken = default)
        {
            Enqueues++;
            var result = await inner.EnqueueAsync(input, cancellationToken);
            if (!LoseNextEnqueueReply) return result;
            LoseNextEnqueueReply = false;
            throw new TimeoutException("Synthetic lost handoff response");
        }
        public Task<FlowRunSummaryDto?> GetOutcomeAsync(int tenantId, Guid runId, CancellationToken cancellationToken = default)
        { Gets++; return inner.GetOutcomeAsync(tenantId, runId, cancellationToken); }
        public Task<FlowRunSummaryDto?> FindOutcomeAsync(int tenantId, Guid eventId, Guid flowVersionId, CancellationToken cancellationToken = default)
        { Finds++; return inner.FindOutcomeAsync(tenantId, eventId, flowVersionId, cancellationToken); }
    }
}
