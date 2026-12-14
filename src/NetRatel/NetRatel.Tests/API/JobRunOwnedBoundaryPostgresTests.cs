using Akka.Actor;
using Akka.Hosting;
using AwesomeAssertions;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetRatel.Akka.Jobs;
using NetRatel.Akka.Hosting;
using NetRatel.API.Gateway;
using NetRatel.API.Services.Jobs;
using NetRatel.API.Services.Orchestration;
using NetRatel.Application.Jobs;
using NetRatel.Application.Flows;
using NetRatel.API.Services.Flows;
using NetRatel.Shared.Contracts.Tasks;
using NetRatel.Application.Presence;
using NetRatel.Application.Scripts;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Flows;
using NetRatel.Application.Requests;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Infrastructure.ServiceIdentity;
using NetRatel.Infrastructure.SystemPairing;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.ServiceIdentity;
using NetRatel.Shared.SystemPairing;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class JobRunOwnedBoundaryPostgresTests(PostgreSqlPersistenceFixture postgres)
    : IClassFixture<PostgreSqlPersistenceFixture>
{
    [Fact]
    public async Task Secret_input_dispatch_is_exact_while_independent_history_and_recovery_remain_redacted()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.JobParameters.Add(new() { Id = 44, JobId = 41, Name = "phrase", Type = "secret" });
            (await db.JobSteps.SingleAsync(ct)).Command = "printf '%s' '@option.phrase@'";
            await db.SaveChangesAsync(ct);
        }
        const string inputs = "{\"phrase\":\"garden rain Ω 908\",\"zero\":0,\"flag\":false}";
        var run = await h.StartAsync(ct, inputs);
        run.InputsJson.Should().NotContain("garden rain");
        h.Gateway.LastDispatchPayload.Should().Contain("garden rain");
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            (await db.JobParameters.SingleAsync(ct)).Type = "string";
            await db.SaveChangesAsync(ct);
            (await scope.ServiceProvider.GetRequiredService<IJobRunService>().GetExecutionInputsAsync(run.Id, ct)).Should().Be(inputs);
            (await db.JobRuns.SingleAsync(ct)).ProtectedExecutionJson.Should().NotContain("garden rain");
        }
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 4,
            JsonSerializer.Serialize(new { stdout = new[] { "garden rain Ω 908" }, exitCode = 0 }), false, ct);
        var history = await h.DetailsAsync(run.Id, ct);
        JsonSerializer.Serialize(history).Should().NotContain("garden rain");
        history.Run.InputProtectionStatus.Should().Be("submitted-definition-v1");
        await h.RecoverAsync(run.Id, true, ct);
        h.Gateway.Dispatches.Should().Be(1);
    }

    [Fact]
    public async Task CommittedLifecycleReceipts_ReplayAcrossIndependentActorsWithoutDuplicatingOutputOrPhysicalDispatch()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var run = await h.StartAsync(ct);
        Assert.Null(run.StartedAtUtc);
        var nativeStartedAt = h.Clock.GetUtcNow().AddHours(-3);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct,
            reportedAt: nativeStartedAt, startedAt: nativeStartedAt);
        const string delta = "{\"stdout\":[\"live output\"],\"stderr\":[],\"outputSequence\":1}";
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Progress, 4, delta, false, ct);
        var committed = await h.DurableSnapshotAsync(run.Id, ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Progress, 4, delta, true, ct);
        Assert.Equal(committed, await h.DurableSnapshotAsync(run.Id, ct));
        const string completed = "{\"stdout\":[\"live output\"],\"exitCode\":0,\"outputStreamed\":true}";
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 5, completed, false, ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 5, completed, true, ct);
        await using var scope = h.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var details = await h.DetailsAsync(run.Id, ct);
        Assert.Equal(JobRunState.Succeeded, details.Run.Status);
        Assert.Equal("Completed", Assert.Single(details.Activities).Status);
        Assert.Equal("live output", Assert.Single(await db.JobTaskLogs.AsNoTracking().ToListAsync(ct)).Message);
        Assert.Equal(3, await db.Set<JobGatewayLifecycleReceiptRecord>().CountAsync(ct));
        var startedEvidence = await db.Set<JobGatewayLifecycleReceiptRecord>().SingleAsync(x => x.LifecycleStatus == (int)JobGatewayLifecycleStatus.Started, ct);
        Assert.True(startedEvidence.ClientReportedAtUtc < startedEvidence.RequestedAtUtc);
        Assert.Equal(startedEvidence.ClientReportedAtUtc, startedEvidence.ClientStartedAtUtc);
        Assert.Equal(startedEvidence.ReceivedAtUtc, details.Run.StartedAtUtc);
        Assert.Equal(1, h.Gateway.Dispatches);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 5, "{}", true, ct));
    }

    [Fact]
    public async Task CancellationIntent_PreservesCompletedCurrentCommandAndSkipsRemainingWorkflow()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.JobSteps.Add(new() { Id = 43, JobId = 41, Ordinal = 2, Type = 0, Runner = "bash", Command = "true", Enabled = true });
            await db.SaveChangesAsync(ct);
        }
        var run = await h.StartAsync(ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        Assert.True(await h.CancelAsync(run.Id, true, ct));
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 4, "{\"stdout\":[\"effect completed\"],\"exitCode\":0}", false, ct);
        var details = await h.DetailsAsync(run.Id, ct);
        Assert.Equal(JobRunState.Cancelled, details.Run.Status);
        Assert.Equal(new[] { JobStepRunState.Succeeded, JobStepRunState.Skipped }, details.Steps.Select(x => x.Status));
        var activity = Assert.Single(details.Activities);
        Assert.Equal("Completed", activity.Status); Assert.Equal(0, activity.ExitCode);
        Assert.Null(details.Steps.Last().StartedAtUtc);
        Assert.Equal(1, h.Gateway.Dispatches);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("LegacyClient/Original:MixedCASE", false)]
    public async Task Owned_Agent_observations_persist_and_replay_while_preserving_the_legacy_run_identity(
        string legacyClientIdentity, bool recoverAtDeadline)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct, legacyClientIdentity);
        var run = await h.StartAsync(ct);
        Assert.Equal(legacyClientIdentity, run.ClientIdentity);
        Assert.Equal(h.AgentId, run.AgentId);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct);

        // This independent region reconstructs the already persisted run and step.
        var started = await h.Replica.GetStateAsync(run.Id, ct);
        Assert.Equal(JobRunState.Running, started.Status);
        Assert.Equal(JobStepRunState.Running, Assert.Single(started.Steps).Status);
        Assert.False(string.IsNullOrWhiteSpace(started.ClientIdentity));
        if (legacyClientIdentity.Length > 0) Assert.Equal(legacyClientIdentity, started.ClientIdentity);
        var originalDeadline = (await h.ControlAsync(run.Id, ct)).NativeDeadlineUtc;
        if (recoverAtDeadline)
        {
            await h.AdvanceWithPresenceHeartbeatsAsync(originalDeadline!.Value.AddMilliseconds(1), ct);
            await h.RecoverAsync(run.Id, true, ct);
        }
        else
        {
            await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 4,
                "{\"stdout\":[\"owned native completion\"],\"exitCode\":0}", true, ct);
        }

        var terminal = await h.DetailsAsync(run.Id, ct);
        var expectedRun = recoverAtDeadline ? JobRunState.Unknown : JobRunState.Succeeded;
        var expectedStep = recoverAtDeadline ? JobStepRunState.Unknown : JobStepRunState.Succeeded;
        Assert.Equal(expectedRun, terminal.Run.Status);
        Assert.Equal(expectedStep, Assert.Single(terminal.Steps).Status);
        Assert.Equal(legacyClientIdentity, terminal.Run.ClientIdentity);
        Assert.Equal(legacyClientIdentity, Assert.Single(terminal.Activities).ClientIdentity);
        Assert.Equal(originalDeadline, (await h.ControlAsync(run.Id, ct)).NativeDeadlineUtc);
        Assert.True(await h.TerminalReadyAsync(terminal, ct));
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var job = await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>()
                .Jobs.AsNoTracking().SingleAsync(x => x.Id == 41, ct);
            Assert.Equal(legacyClientIdentity, job.ClientIdentity);
        }
        var observations = await h.ObservationsAsync(run.Id, ct);
        Assert.All(observations, observation => Assert.Equal(started.ClientIdentity, observation.ClientIdentity));
        Assert.Contains(observations, observation => observation.Kind == JobObservationKind.Run && observation.RunStatus == JobRunState.Pending);
        Assert.Contains(observations, observation => observation.Kind == JobObservationKind.Run && observation.RunStatus == expectedRun);
        Assert.Contains(observations, observation => observation.Kind == JobObservationKind.Step && observation.StepStatus == JobStepRunState.Running);
        Assert.Contains(observations, observation => observation.Kind == JobObservationKind.Step && observation.StepStatus == expectedStep);

        // A new region has no cached projection; replay cannot enqueue physical work.
        var replayed = await h.CreateActorRegion().GetStateAsync(run.Id, ct);
        Assert.Equal(expectedRun, replayed.Status);
        Assert.Equal(expectedStep, Assert.Single(replayed.Steps).Status);
        Assert.Equal(started.ClientIdentity, replayed.ClientIdentity);
        Assert.Equal(observations[^1].SourceEventId, replayed.LastAcceptedSourceEventId);
        Assert.Equal(1, h.Gateway.Dispatches);
        Assert.Equal(0, h.Gateway.Cancellations);
    }

    [Theory]
    [InlineData("missing-agent", false)]
    [InlineData("empty-agent", false)]
    [InlineData("missing-tenant", false)]
    [InlineData("zero-tenant", false)]
    [InlineData("negative-tenant", false)]
    [InlineData("missing-agent", true)]
    public async Task Blank_identity_recovery_rejects_invalid_targets_and_releases_ownership_for_a_repaired_retry(
        string invalidTarget, bool recordedHistory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct, string.Empty);
        ulong runId;
        if (recordedHistory)
        {
            var run = await h.StartAsync(ct);
            runId = run.Id;
            await h.LifecycleAsync(runId, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
            await h.AdvanceWithPresenceHeartbeatsAsync((await h.ControlAsync(runId, ct)).NativeDeadlineUtc!.Value.AddMilliseconds(1), ct);
        }
        else
        {
            runId = (await h.SeedPendingIngressAsync(ct)).RunId;
            await h.AdvanceWithPresenceHeartbeatsAsync(h.Clock.GetUtcNow().AddSeconds(4), ct);
        }
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var row = await db.JobRuns.SingleAsync(x => x.Id == checked((long)runId), ct);
            // A direct persisted historical row retains whitespace; run upserts trim it.
            row.ClientIdentity = "   ";
            switch (invalidTarget)
            {
                case "missing-agent": row.AgentId = null; break;
                case "empty-agent": row.AgentId = Guid.Empty; break;
                case "missing-tenant": row.TenantId = null; break;
                case "zero-tenant": row.TenantId = 0; break;
                case "negative-tenant": row.TenantId = -1; break;
                default: throw new ArgumentOutOfRangeException(nameof(invalidTarget));
            }
            await db.SaveChangesAsync(ct);
        }
        var before = await h.DetailsAsync(runId, ct);
        var controlBefore = await h.ControlAsync(runId, ct);
        var observationsBefore = await h.ObservationsAsync(runId, ct);
        var dispatches = h.Gateway.Dispatches;
        // With no history recovery records a run first; recorded history reaches a step first.
        // ThrowsAsync requires the direct guard type, excluding derived transition rejections.
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.RecoverAsync(runId, true, ct));
        var rejected = await h.DetailsAsync(runId, ct);
        Assert.Equal(before.Run, rejected.Run);
        Assert.Equal(before.Steps.ToArray(), rejected.Steps.ToArray());
        Assert.Equal(before.Activities.ToArray(), rejected.Activities.ToArray());
        var rejectedControl = await h.ControlAsync(runId, ct);
        Assert.Equal(controlBefore.Revision, rejectedControl.Revision);
        Assert.Equal(controlBefore.NativeDeadlineUtc, rejectedControl.NativeDeadlineUtc);
        Assert.Equal(controlBefore.DispatchPreparedAtUtc, rejectedControl.DispatchPreparedAtUtc);
        Assert.Equal(controlBefore.DispatchEnqueuedAtUtc, rejectedControl.DispatchEnqueuedAtUtc);
        Assert.Null(rejectedControl.TerminalReadyAtUtc);
        Assert.Null(rejectedControl.TerminalResultHash);
        var rejectedObservations = await h.ObservationsAsync(runId, ct);
        Assert.Equal(observationsBefore.Select(x => x.Id), rejectedObservations.Select(x => x.Id));
        Assert.Equal(observationsBefore.Select(x => x.ClientIdentity), rejectedObservations.Select(x => x.ClientIdentity));
        Assert.Equal(dispatches, h.Gateway.Dispatches);
        Assert.Equal(0, h.Gateway.Cancellations);

        await using (var scope = h.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var row = await db.JobRuns.SingleAsync(x => x.Id == checked((long)runId), ct);
            row.TenantId = 7;
            row.AgentId = h.AgentId;
            // Keep the blank identity: a successful retry must derive a valid observation.
            await db.SaveChangesAsync(ct);
        }
        await h.RecoverAsync(runId, true, ct); // The same replica must reload after rollback and reacquire ownership.
        var terminal = await h.DetailsAsync(runId, ct);
        Assert.Equal(recordedHistory ? JobRunState.Unknown : JobRunState.Failed, terminal.Run.Status);
        Assert.Equal(string.Empty, terminal.Run.ClientIdentity);
        Assert.True(await h.TerminalReadyAsync(terminal, ct));
        Assert.Equal(controlBefore.NativeDeadlineUtc, (await h.ControlAsync(runId, ct)).NativeDeadlineUtc);
        var replayed = await h.CreateActorRegion().GetStateAsync(runId, ct);
        Assert.Equal(terminal.Run.Status, replayed.Status);
        Assert.False(string.IsNullOrWhiteSpace(replayed.ClientIdentity));
        Assert.All(await h.ObservationsAsync(runId, ct), observation => Assert.Equal(replayed.ClientIdentity, observation.ClientIdentity));
        Assert.Equal(dispatches, h.Gateway.Dispatches);
        Assert.Equal(0, h.Gateway.Cancellations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Independent_actor_regions_obey_the_first_durable_cancel_or_completion(bool cancelFirst)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var run = await h.StartAsync(ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        h.Gate.Arm(run.Id, cancelFirst ? GateKind.CancelRequested : GateKind.TerminalRun);
        var secondEntered = h.Replica.ObserveNextOperation();
        Task first = cancelFirst ? h.CancelAsync(run.Id, false, ct) :
            h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 4, "{\"stdout\":[\"original native result\"],\"exitCode\":0}", false, ct);
        await h.Gate.Entered.WaitAsync(ct); // SQL has executed, transaction remains uncommitted.
        Task<bool>? cancelSecond = cancelFirst ? null : h.CancelAsync(run.Id, true, ct);
        Task second = cancelFirst ? h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 4,
            "{\"stdout\":[\"original native result\"],\"exitCode\":0}", true, ct) : cancelSecond!;
        await secondEntered.WaitAsync(ct); // Another actor region reached relational ownership acquisition.
        Assert.False(second.IsCompleted);
        h.Gate.Release();
        await Task.WhenAll(first, second).WaitAsync(ct);
        if (cancelSecond is not null) Assert.False(await cancelSecond);
        var details = await h.DetailsAsync(run.Id, ct);
        Assert.Equal(JobRunState.Succeeded, details.Run.Status);
        Assert.Contains("original native result", Assert.Single(details.Activities).ResultJson!);
        Assert.True(await h.TerminalReadyAsync(details, ct));
        // A late higher-sequence native receipt cannot change the accepted terminal body.
        var hash = OrchestrationCallbackProjection.ResultHash(details);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 9, "{\"stdout\":[\"late\"]}", true, ct));
        Assert.Equal(hash, OrchestrationCallbackProjection.ResultHash(await h.DetailsAsync(run.Id, ct)));
    }

    [Fact]
    public async Task Terminal_run_results_and_callback_eligibility_become_visible_in_one_transaction()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var run = await h.StartAsync(ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        h.Gate.Arm(run.Id, GateKind.TerminalRun);
        const string nativeResult = "{\"stderr\":[\"physical failure\"],\"exitCode\":1}";
        var failure = h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Failed, 4, nativeResult, false, ct);
        await h.Gate.Entered.WaitAsync(ct); // Pause after terminal JobRuns UPDATE, before activity ResultJson UPDATE.
        var concurrentRead = await h.DetailsAsync(run.Id, ct);
        Assert.Equal(JobRunState.Running, concurrentRead.Run.Status);
        Assert.Null(Assert.Single(concurrentRead.Activities).ResultJson);
        Assert.Null((await h.ControlAsync(run.Id, ct)).TerminalReadyAtUtc);
        h.Gate.Release();
        await failure.WaitAsync(ct);
        var complete = await h.DetailsAsync(run.Id, ct);
        Assert.Equal(JobRunState.Failed, complete.Run.Status);
        Assert.Equal(nativeResult, Assert.Single(complete.Activities).ResultJson);
        Assert.True(await h.TerminalReadyAsync(complete, ct));
        Assert.Equal(OrchestrationCallbackProjection.ResultHash(complete), (await h.ControlAsync(run.Id, ct)).TerminalResultHash);
        Assert.False(await h.TerminalReadyAsync(complete with
        { Activities = complete.Activities.Select(x => x with { ResultJson = null }).ToArray() }, ct));
    }

    [Fact]
    public async Task Restart_closes_a_committed_pending_ingress_and_exact_ACK_replay_never_dispatches()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var pending = await h.SeedPendingIngressAsync(ct);
        await h.AdvanceWithPresenceHeartbeatsAsync(h.Clock.GetUtcNow().AddSeconds(4), ct); // Existing configured three-second Ask admission budget.
        await h.RecoverAsync(pending.RunId, true, ct); // Fresh actor region, only durable database state survives.
        var details = await h.DetailsAsync(pending.RunId, ct);
        Assert.Equal(JobRunState.Failed, details.Run.Status);
        Assert.Contains("not replayed", details.Run.Error!);
        Assert.True(await h.TerminalReadyAsync(details, ct));
        for (var i = 0; i < 2; i++)
        {
            await using var scope = h.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var binding = await db.Set<ManagedOrchestrationRequestBinding>().AsNoTracking().SingleAsync(ct);
            var ack = await ManagedOrchestrationRecovery.RecoverAsync(db,
                scope.ServiceProvider.GetRequiredService<NetRatel.Application.Requests.IRequestService>(),
                scope.ServiceProvider.GetRequiredService<IJobRunService>(), binding, ct);
            Assert.NotNull(ack);
            Assert.Equal(pending.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture), ack.ExecutionId);
            Assert.Equal("Failed", ack.Status);
        }
        Assert.Equal(0, h.Gateway.Dispatches);
    }

    [Fact]
    public async Task Durable_cancel_before_original_managed_start_closes_recorded_intent_without_gateway_IO()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var pending = await h.SeedPendingIngressAsync(ct, authorized: true);
        var original = await h.DetailsAsync(pending.RunId, ct);
        h.Gate.Arm(pending.RunId, GateKind.CancelRequested);
        var cancel = h.CancelAsync(pending.RunId, true, ct);
        await h.Gate.Entered.WaitAsync(ct); // Cancellation owns the independent replica transaction first.
        var originalStartEntered = h.Primary.ObserveNextOperation();
        var start = h.StartManagedAsync(pending.RunId, pending.RequestId, ct);
        await originalStartEntered.WaitAsync(ct);
        Assert.False(start.IsCompleted); // Original start waits for the cancellation's PostgreSQL lock.
        h.Gate.Release();
        Assert.True(await cancel.WaitAsync(ct));
        var returned = await start.WaitAsync(ct);
        Assert.Equal(pending.RunId, returned.Id);
        Assert.Equal(JobRunState.Cancelled, returned.Status);
        var terminal = await h.DetailsAsync(pending.RunId, ct);
        Assert.Equal(original.Run.Id, terminal.Run.Id);
        Assert.Equal(original.Run.CreatedAtUtc, terminal.Run.CreatedAtUtc);
        Assert.Equal(original.Run.InputsJson, terminal.Run.InputsJson);
        Assert.Equal(original.Run.OptionsJson, terminal.Run.OptionsJson);
        Assert.Null(terminal.Run.StartedAtUtc);
        Assert.NotNull(terminal.Run.CompletedAtUtc);
        Assert.Contains("no native command was started", terminal.Run.Error!);
        Assert.Empty(terminal.Steps); // Ingress had no prepared steps or fabricated native activity.
        Assert.Empty(terminal.Activities);
        Assert.Equal(0, h.Gateway.Dispatches);
        Assert.Equal(0, h.Gateway.Cancellations);
        var control = await h.ControlAsync(pending.RunId, ct);
        Assert.NotNull(control.CancellationRequestedAtUtc);
        Assert.Equal("operator-cancelled", control.CancellationReason);
        Assert.Null(control.CancellationEnqueuedAtUtc);
        Assert.Null(control.DispatchPreparedAtUtc);
        Assert.Null(control.DispatchEnqueuedAtUtc);
        Assert.Null(control.NativeDeadlineUtc);
        Assert.True(await h.TerminalReadyAsync(terminal, ct));
        var terminalHash = OrchestrationCallbackProjection.ResultHash(terminal);
        Assert.Equal(terminalHash, control.TerminalResultHash);
        var actor = await h.Primary.GetStateAsync(pending.RunId, ct);
        Assert.Equal(JobRunState.Cancelled, actor.Status);
        Assert.Equal(2L, actor.LastAcceptedSourceEventId);
        Assert.Empty(actor.Steps);
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var requests = scope.ServiceProvider.GetRequiredService<NetRatel.Application.Requests.IRequestService>();
            var binding = await db.Set<ManagedOrchestrationRequestBinding>().AsNoTracking().SingleAsync(ct);
            var request = (await requests.GetAsync(pending.RequestId, ct))!;
            Assert.True(OrchestrationCallbackProjection.Matches(request, terminal.Run, binding));
            var callback = OrchestrationCallbackProjection.Build(request, terminal, binding);
            Assert.Equal("failed", callback.Status);
            Assert.Null(callback.StartedAtUtc);
            Assert.Null(callback.ResultJson);
            Assert.Contains("Cancelled", callback.ErrorJson!);
            Assert.True(await OrchestrationCallbackProjection.ProjectRequestStatusAsync(db, requests, request.Id,
                terminal.Run.Status, callback.Message, callback.ResultJson, h.Clock.GetUtcNow(), ct));
        }
        for (var i = 0; i < 2; i++)
        {
            await using var scope = h.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var binding = await db.Set<ManagedOrchestrationRequestBinding>().AsNoTracking().SingleAsync(ct);
            var ack = await ManagedOrchestrationRecovery.RecoverAsync(db,
                scope.ServiceProvider.GetRequiredService<NetRatel.Application.Requests.IRequestService>(),
                scope.ServiceProvider.GetRequiredService<IJobRunService>(), binding, ct);
            Assert.NotNull(ack);
            Assert.Equal(pending.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture), ack.ExecutionId);
            Assert.Equal("Cancelled", ack.Status);
            Assert.Equal(terminal.Run.Error, ack.ResultMessage);
            Assert.Null(ack.ResultData);
            Assert.Single(await db.JobRuns.AsNoTracking().ToArrayAsync(ct));
            Assert.Equal(2, await db.JobShadowObservations.CountAsync(x => x.JobRunId == pending.RunId, ct));
        }
        await h.RecoverAsync(pending.RunId, true, ct);
        Assert.Equal(terminalHash, OrchestrationCallbackProjection.ResultHash(await h.DetailsAsync(pending.RunId, ct)));
        Assert.Equal(0, h.Gateway.Dispatches);
        Assert.Equal(0, h.Gateway.Cancellations);
    }

    [Fact]
    public async Task Ambiguous_transport_waits_only_until_the_persisted_original_deadline_without_start_replay()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        h.Gateway.AmbiguousNextDispatch = true;
        await Assert.ThrowsAsync<TimeoutException>(() => h.StartAsync(ct));
        var runId = h.Gateway.LastDispatchRunId;
        var original = (await h.ControlAsync(runId, ct)).NativeDeadlineUtc!.Value;
        await h.AdvanceWithPresenceHeartbeatsAsync(original.AddMilliseconds(-1), ct);
        await h.RecoverAsync(runId, true, ct);
        Assert.Equal(JobRunState.Running, (await h.DetailsAsync(runId, ct)).Run.Status);
        await h.AdvanceWithPresenceHeartbeatsAsync(original.AddMilliseconds(1), ct);
        await h.RecoverAsync(runId, true, ct);
        var terminal = await h.DetailsAsync(runId, ct);
        Assert.Equal(JobRunState.Unknown, terminal.Run.Status);
        Assert.Contains("physical outcome is unknown", terminal.Run.Error!);
        Assert.Equal(original, (await h.ControlAsync(runId, ct)).NativeDeadlineUtc);
        Assert.Equal(1, h.Gateway.Dispatches);
        Assert.True(await h.TerminalReadyAsync(terminal, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Historical_ordinary_run_receipt_and_cancellation_do_not_invent_a_deadline(bool cancelFirst)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var run = await h.StartAsync(ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            // Keep the genuinely accepted dispatch tuple while modelling an ordinary
            // historical run whose native horizon is unknown. Missing owner is tested
            // separately and never receives current dispatch authority.
            var acceptedOwner = h.CommittedOwner.Owner;
            Assert.Equal(1, await db.Set<JobRunControlRecord>().Where(x => x.RunId == checked((long)run.Id))
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.NativeDeadlineUtc, (DateTimeOffset?)null), ct));
            var control = await h.ControlAsync(run.Id, ct);
            Assert.Equal(acceptedOwner.ConnectionId, control.DispatchOwnerConnectionId);
            Assert.Equal(acceptedOwner.Epoch, control.DispatchOwnerEpoch);
        }
        if (cancelFirst)
        {
            Assert.True(await h.CancelAsync(run.Id, true, ct));
            Assert.Equal(JobRunState.Running, (await h.DetailsAsync(run.Id, ct)).Run.Status);
        }
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 4, "{\"stdout\":[\"historical native receipt\"]}", false, ct);
        var completed = await h.DetailsAsync(run.Id, ct);
        Assert.Equal(JobRunState.Succeeded, completed.Run.Status);
        Assert.Null((await h.ControlAsync(run.Id, ct)).NativeDeadlineUtc);
        Assert.Contains("historical native receipt", Assert.Single(completed.Activities).ResultJson!);
        Assert.True(await h.TerminalReadyAsync(completed, ct));
        Assert.Equal(1, h.Gateway.Dispatches);
    }

    [Fact]
    public async Task Historical_null_dispatch_owner_denies_authenticated_lifecycle_and_preserves_original_result_and_callback_state()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var run = await h.StartAsync(ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        const string originalResult = "{\"stdout\":[\"accepted original native result\"],\"exitCode\":0}";
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 4, originalResult, false, ct);
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            // Model the legal pre-upgrade control shape: unknown original dispatch owner
            // and native horizon. Erasing these fields grants no current authority. The
            // existing native result/publication marker was created by production APIs.
            (await db.Set<JobRunControlRecord>().Where(x => x.RunId == checked((long)run.Id))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.DispatchOwnerConnectionId, (Guid?)null)
                    .SetProperty(x => x.DispatchOwnerEpoch, (long?)null)
                    .SetProperty(x => x.NativeDeadlineUtc, (DateTimeOffset?)null), ct))
                .Should().Be(1);
        }
        var liveOwner = (await h.Services.GetRequiredService<IClientConnectionEpochStore>().GetCurrentAsync(h.Client, ct))!;
        liveOwner.Owner.Should().Be(h.CommittedOwner.Owner);
        liveOwner.IsEffective(h.Clock.GetUtcNow()).Should().BeTrue();
        h.Gateway.GetRegisteredOwner(h.Client).Should().Be(liveOwner.Owner);
        h.Registration.IsCurrent.Should().BeTrue();
        var before = await h.DetailsAsync(run.Id, ct);
        var beforeControl = await h.ControlAsync(run.Id, ct);
        var beforeSnapshot = await h.DurableSnapshotAsync(run.Id, ct);
        before.Run.Status.Should().Be(JobRunState.Succeeded);
        before.Activities.Should().ContainSingle().Which.ResultJson.Should().Be(originalResult);
        beforeControl.DispatchOwnerConnectionId.Should().BeNull();
        beforeControl.DispatchOwnerEpoch.Should().BeNull();
        beforeControl.NativeDeadlineUtc.Should().BeNull();
        (await h.TerminalReadyAsync(before, ct)).Should().BeTrue();
        var originalHash = OrchestrationCallbackProjection.ResultHash(before);
        beforeControl.TerminalResultHash.Should().Be(originalHash);
        Func<Task> incoming = () => h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 9,
            "{\"stdout\":[\"unfenced replacement receipt\"]}", true, ct);

        var denial = (await incoming.Should().ThrowAsync<InvalidOperationException>()).Which;

        denial.Message.Should().Be("The job lifecycle differs from its accepted dispatch owner.");
        (await h.DurableSnapshotAsync(run.Id, ct)).Should().Be(beforeSnapshot);
        var after = await h.DetailsAsync(run.Id, ct);
        after.Should().BeEquivalentTo(before);
        (await h.ControlAsync(run.Id, ct)).Should().BeEquivalentTo(beforeControl);
        OrchestrationCallbackProjection.ResultHash(after).Should().Be(originalHash);
        (await h.TerminalReadyAsync(after, ct)).Should().BeTrue();
        h.Gateway.Dispatches.Should().Be(1);
        h.Gateway.Cancellations.Should().Be(0);
        var current = (await h.Services.GetRequiredService<IClientConnectionEpochStore>().GetCurrentAsync(h.Client, ct))!;
        current.Should().BeEquivalentTo(liveOwner);
    }

    [Fact]
    public async Task Late_running_request_projection_cannot_overwrite_the_accepted_terminal_status_or_body()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var run = await h.StartAsync(ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        await using var staleScope = h.Services.CreateAsyncScope();
        var staleRequests = staleScope.ServiceProvider.GetRequiredService<NetRatel.Application.Requests.IRequestService>();
        var request = await staleRequests.CreateAsync(new(run.StartedBy, run.ClientIdentity, "41", "{}", 7, h.AgentId), ct);
        var stale = await h.DetailsAsync(run.Id, ct);
        Assert.Equal(JobRunState.Running, stale.Run.Status);
        const string nativeResult = "{\"stderr\":[\"accepted native terminal body\"]}";
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Failed, 4, nativeResult, true, ct);
        var terminal = await h.DetailsAsync(run.Id, ct);
        Assert.True(await h.TerminalReadyAsync(terminal, ct));
        await using (var terminalScope = h.Services.CreateAsyncScope())
        {
            Assert.True(await OrchestrationCallbackProjection.ProjectRequestStatusAsync(
                terminalScope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(),
                terminalScope.ServiceProvider.GetRequiredService<NetRatel.Application.Requests.IRequestService>(),
                request.Id, terminal.Run.Status, terminal.Run.Error, nativeResult, h.Clock.GetUtcNow(), ct));
        }
        Assert.False(await OrchestrationCallbackProjection.ProjectRequestStatusAsync(
            staleScope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(), staleRequests,
            request.Id, stale.Run.Status, "stale running reader", "stale body", h.Clock.GetUtcNow(), ct));
        var current = (await staleRequests.GetAsync(request.Id, ct))!;
        Assert.Equal("Failed", current.Status);
        Assert.Equal(nativeResult, current.ResultData);
        Assert.Equal(terminal.Run.Error, current.ResultMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owned_failure_or_cancellation_rolls_back_and_releases_the_replica_lock(bool cancelled)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var run = await h.StartAsync(ct);
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var scope = h.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var failed = h.Primary.ExecuteOwnedAsync<bool>(run.Id, async (owner, ownedCt) =>
        {
            await using var boundary = await JobRunMutationBoundary.AcquireAsync(db, run.Id, h.Clock, ownedCt);
            await boundary.BeginAsync(ownedCt);
            await owner.ReloadAsync(boundary.Observations, ownedCt);
            (await db.JobRuns.SingleAsync(x => x.Id == checked((long)run.Id), ownedCt)).Error = "uncommitted mutation";
            await db.SaveChangesAsync(ownedCt);
            var observation = new JobRunObservation(3, run.Id, run.JobId, run.TenantId, run.ClientIdentity, run.StartedBy,
                JobRunState.Running, 1, run.CreatedAtUtc, run.StartedAtUtc, null, h.Clock.GetUtcNow(), $"akka-job-authority:{run.Id}", true);
            Assert.Equal(JobMessageDisposition.Accepted, (await owner.RecordAsync(observation, boundary.Observations, ownedCt)).Disposition);
            entered.TrySetResult(true);
            await release.Task.WaitAsync(ownedCt);
            throw new InvalidOperationException("bounded rollback probe");
        }, operationCancellation.Token);
        await entered.Task.WaitAsync(ct);
        if (cancelled) operationCancellation.Cancel(); else release.TrySetResult(true);
        await Assert.ThrowsAnyAsync<Exception>(() => failed);
        Assert.True(await h.CancelAsync(run.Id, true, ct)); // Another actor/connection obtains the released lock.
        Assert.Null((await h.DetailsAsync(run.Id, ct)).Run.Error);
        await using var check = h.Services.CreateAsyncScope();
        var committedDb = check.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.False(await committedDb.JobShadowObservations.AnyAsync(x => x.JobRunId == run.Id && x.SourceEventId == 3, ct));
        var state = await h.Primary.GetStateAsync(run.Id, ct);
        Assert.Equal(2L, state.LastAcceptedSourceEventId);
    }

    [Fact]
    public async Task Configured_Ask_expiry_cancels_started_SQL_but_retains_scope_until_lock_cleanup_finishes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var run = await h.StartAsync(ct);
        var router = h.ProductionRouter(TimeSpan.FromSeconds(1));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unwinding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var scope = h.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var operation = router.ExecuteOwnedAsync<bool>(run.Id, async (owner, ownedCt) =>
        {
            await using var boundary = await JobRunMutationBoundary.AcquireAsync(db, run.Id, h.Clock, ownedCt);
            await boundary.BeginAsync(ownedCt);
            await owner.ReloadAsync(boundary.Observations, ownedCt);
            (await db.JobRuns.SingleAsync(x => x.Id == checked((long)run.Id), ownedCt)).Error = "expired uncommitted mutation";
            await db.SaveChangesAsync(ownedCt);
            entered.TrySetResult();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ownedCt.Register(() => cancelled.TrySetCanceled(ownedCt));
            try { await cancelled.Task.WaitAsync(ct); }
            finally { unwinding.TrySetResult(); await release.Task.WaitAsync(ct); }
            return true;
        }, ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            await unwinding.Task.WaitAsync(ct);
            Assert.False(operation.IsCompleted); // Caller still owns the scoped context during cleanup.
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<Exception>(() => operation);
        Assert.True(await h.CancelAsync(run.Id, true, ct));
        Assert.Null((await h.DetailsAsync(run.Id, ct)).Run.Error);
    }

    [Fact]
    public async Task Configured_Ask_expiry_fences_queued_delegate_before_its_scope_can_be_used()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var run = await h.StartAsync(ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = h.Primary.ExecuteOwnedAsync(run.Id, async (_, ownedCt) =>
        { entered.TrySetResult(); await release.Task.WaitAsync(ownedCt); return true; }, ct);
        await entered.Task.WaitAsync(ct);
        var invoked = 0;
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => h.ProductionRouter(TimeSpan.FromMilliseconds(200))
                .ExecuteOwnedAsync(run.Id, (_, _) => { Interlocked.Increment(ref invoked); return Task.FromResult(true); }, ct));
        }
        finally { release.TrySetResult(); }
        await blocker.WaitAsync(ct);
        _ = await h.Primary.GetStateAsync(run.Id, ct); // Mailbox progressed past the expired queued mutation.
        Assert.Equal(0, invoked);
    }

    private enum GateKind { CancelRequested, TerminalRun }
    private sealed class SaveGate : SaveChangesInterceptor
    {
        private ulong _runId;
        private GateKind _kind;
        private int _used;
        private TaskCompletionSource<bool> _entered = NewSignal();
        private TaskCompletionSource<bool> _release = NewSignal();
        public Task Entered => _entered.Task;
        public Action<OrchestratorDbContext>? ObserveSaved { get; set; }
        public void Arm(ulong runId, GateKind kind) { _runId = runId; _kind = kind; _used = 0; _entered = NewSignal(); _release = NewSignal(); }
        public void Release() => _release.TrySetResult(true);
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context;
            if (db is OrchestratorDbContext native) ObserveSaved?.Invoke(native);
            if (_runId == 0 || db is null) return result;
            var matches = _kind == GateKind.CancelRequested ? db.ChangeTracker.Entries<JobRunControlRecord>().Any(x =>
                x.Entity.RunId == checked((long)_runId) && x.Entity.CancellationRequestedAtUtc is not null) :
                db.ChangeTracker.Entries<JobRunRecord>().Any(x => x.Entity.Id == checked((long)_runId) &&
                    x.Entity.Status is (int)JobRunState.Succeeded or (int)JobRunState.Failed or (int)JobRunState.Cancelled);
            if (!matches || Interlocked.Exchange(ref _used, 1) != 0) return result;
            Assert.NotNull(db.Database.CurrentTransaction);
            _entered.TrySetResult(true);
            await _release.Task.WaitAsync(cancellationToken);
            return result;
        }
        private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }


    [Fact]
    public async Task Canonical_request_binding_commits_before_transport_and_concurrent_restarts_observe_one_native_run_and_terminal_result()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        await using (var setup = h.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.JobParameters.Add(new() { Id = 44, JobId = 41, Name = "phrase", Type = "secret" });
            (await db.JobSteps.SingleAsync(ct)).Command = "printf '%s' '@option.phrase@'";
            await db.SaveChangesAsync(ct);
        }
        var requestId = await h.SubmitCanonicalRequestAsync("""{"phrase":"synthetic-original-request"}""", ct);
        h.Gateway.ExpectedCanonicalRequestId = requestId;
        h.Gateway.AmbiguousNextDispatch = true;
        var results = await Task.WhenAll(h.StartRequestAsync(requestId, false, ct), h.StartRequestAsync(requestId, true, ct));
        results.Select(run => run.Id).Distinct().Should().ContainSingle();
        var runId = results[0].Id;
        h.Gateway.ObservedCanonicalRequestBeforeTransport.Should().BeTrue();
        h.Gateway.Dispatches.Should().Be(1);
        h.Gateway.LastDispatchPayload.Should().Contain("synthetic-original-request").And.NotContain("forged-caller-input");
        await using (var accepted = h.Services.CreateAsyncScope())
        {
            var db = accepted.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var request = await db.Requests.AsNoTracking().SingleAsync(ct);
            request.ExecutionId.Should().Be(runId.ToString());
            request.Status.Should().Be("Processing");
            (await db.OutboxMessages.CountAsync(row => row.Type == ExecutionLifecycleOutbox.RequestBindingOutboxType, ct)).Should().Be(1);
        }
        await h.LifecycleAsync(runId, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        await h.LifecycleAsync(runId, JobGatewayLifecycleStatus.Completed, 4, """{"stdout":["synthetic completed"],"exitCode":0}""", true, ct);
        await using var terminal = h.Services.CreateAsyncScope();
        var terminalDb = terminal.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var actual = await terminal.ServiceProvider.GetRequiredService<IRequestService>().GetAsync(requestId, ct);
        actual!.Status.Should().Be("Completed");
        actual.ResultData.Should().Contain("resultHash");
        var terminalAt = actual.UpdatedAtUtc;
        var replay = await h.StartRequestAsync(requestId, false, ct);
        replay.Id.Should().Be(runId);
        (await terminal.ServiceProvider.GetRequiredService<IRequestService>().GetAsync(requestId, ct))!.UpdatedAtUtc.Should().Be(terminalAt);
        var facts = await terminalDb.OutboxMessages.AsNoTracking().Where(row => row.Type == FlowExecutionEventLimits.OutboxType)
            .Select(row => row.PayloadJson).ToArrayAsync(ct);
        var events = facts.Select(json => JsonSerializer.Deserialize<FlowExecutionEventDto>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!).ToArray();
        events.Should().Contain(value => value.SourceKind == FlowExecutionSourceKind.Job && value.ExecutionId == runId.ToString() &&
            value.Outcome == FlowExecutionOutcome.Succeeded);
        events.Should().Contain(value => value.SourceKind == FlowExecutionSourceKind.Request && value.ExecutionId == requestId.ToString() &&
            value.ParentExecutionId == runId.ToString() && value.RawStatus == "Completed" && value.Outcome == FlowExecutionOutcome.Succeeded);
        h.Gateway.Dispatches.Should().Be(1);
    }

    [Fact]
    public async Task A_definitive_preaccept_request_rejection_has_no_accepted_binding_or_job_and_cannot_later_dispatch_a_failed_reservation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct);
        var requestId = await h.SubmitCanonicalRequestAsync("{}", ct);
        await using (var edit = h.Services.CreateAsyncScope())
        {
            var db = edit.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var anotherTarget = Guid.NewGuid();
            db.Agents.Add(new() { Id = anotherTarget, TenantId = 7, Name = "synthetic-retarget", CreatedAtUtc = h.Clock.GetUtcNow() });
            (await db.Jobs.SingleAsync(ct)).AgentId = anotherTarget;
            await db.SaveChangesAsync(ct);
        }
        var admission = () => h.StartRequestAsync(requestId, false, ct);
        await admission.Should().ThrowAsync<CanonicalRequestAdmissionRejectedException>();
        await using (var rejected = h.Services.CreateAsyncScope())
        {
            var db = rejected.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            (await db.JobRuns.CountAsync(ct)).Should().Be(0);
            (await db.OutboxMessages.AnyAsync(row => row.Type == ExecutionLifecycleOutbox.RequestBindingOutboxType, ct)).Should().BeFalse();
            await rejected.ServiceProvider.GetRequiredService<IRequestService>()
                .UpdateAsync(new(requestId, null, null, null, null, "Failed", "Synthetic pre-admission target rejection.", null, null, null), ct);
        }
        await admission.Should().ThrowAsync<CanonicalRequestAdmissionRejectedException>();
        await using var verify = h.Services.CreateAsyncScope();
        var finalDb = verify.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var fact = await finalDb.OutboxMessages.AsNoTracking().SingleAsync(row => row.Type == FlowExecutionEventLimits.OutboxType, ct);
        var value = JsonSerializer.Deserialize<FlowExecutionEventDto>(fact.PayloadJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        value.SourceKind.Should().Be(FlowExecutionSourceKind.Request);
        value.Outcome.Should().Be(FlowExecutionOutcome.Failed);
        value.ParentExecutionId.Should().BeNull();
        (await finalDb.JobRuns.CountAsync(ct)).Should().Be(0);
        h.Gateway.Dispatches.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_native_library_step_retains_its_exact_child_replay_before_transport_and_links_only_one_real_rerun(bool loseNativeAcknowledgement)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct, retainStepScriptReplay: true);
        var flow = await PrepareStepReplayFlowAsync(h, ct);
        ScriptInfo script;
        await using (var setup = h.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            script = await setup.ServiceProvider.GetRequiredService<IScriptService>().CreateAsync(
                new("synthetic-child-script", "/", "Synthetic pinned child", "printf '%s' \"$phrase\"", "bash", null), ct);
            db.ScriptParameters.Add(new() { ScriptId = checked((long)script.Id), Name = "phrase", Type = "string", Required = true });
            var step = await db.JobSteps.SingleAsync(ct);
            step.Type = (int)JobStepKind.LibraryScript; step.ScriptId = checked((long)script.Id); step.Runner = null; step.Command = null;
            step.PayloadJson = """{"parameters":{"phrase":"@option.phrase@"},"workingDirectory":"/tmp/synthetic-pinned-step"}""";
            db.JobParameters.Add(new() { Id = 44, JobId = 41, Name = "phrase", Type = "string", Required = true });
            await db.SaveChangesAsync(ct);
        }
        h.Gateway.AmbiguousNextDispatch = loseNativeAcknowledgement;
        ulong originalJobId;
        if (loseNativeAcknowledgement)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => h.StartAsync(ct, """{"phrase":"retained-child-input"}""", NetRatel.Shared.ClientEnvironment.Dev));
            originalJobId = h.Gateway.LastDispatchRunId;
        }
        else originalJobId = (await h.StartAsync(ct, """{"phrase":"retained-child-input"}""", NetRatel.Shared.ClientEnvironment.Dev)).Id;
        h.Gateway.ObservedStepScriptReplayBeforeTransport.Should().BeTrue();
        var original = await h.DetailsAsync(originalJobId, ct);
        var childId = Assert.Single(original.Activities).RequestId;
        var firstPayload = JsonSerializer.Deserialize<ExecLibraryScriptPayload>(h.Gateway.LastDispatchPayload!)!;
        firstPayload.Parameters!["phrase"].Should().Be("retained-child-input");
        firstPayload.WorkingDirectory.Should().Be("/tmp/synthetic-pinned-step");
        await h.LifecycleAsync(originalJobId, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        await h.LifecycleAsync(originalJobId, JobGatewayLifecycleStatus.Failed, 4,
            """{"stderr":["synthetic child failed"],"exitCode":1}""", false, ct);
        await h.RecoverAsync(originalJobId, true, ct);
        h.Gateway.Dispatches.Should().Be(1);
        FlowExecutionEventDto failure;
        FlowExecutionSubscriptionDeliveryDto selection;
        await using (var evidence = h.Services.CreateAsyncScope())
        {
            var db = evidence.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var row = await db.OutboxMessages.AsNoTracking().SingleAsync(x => x.Type == FlowExecutionEventLimits.OutboxType &&
                x.Source == "script-terminal-commit" && x.EntityId == childId, ct);
            failure = JsonSerializer.Deserialize(row.PayloadJson, FlowExecutionEventJsonContext.Default.FlowExecutionEventDto)!;
            selection = ExecutionLifecycleSubscriptions.ReadDelivery((await db.OutboxMessages.AsNoTracking()
                .SingleAsync(x => x.Type == FlowExecutionSubscriptionLimits.OutboxType, ct)).PayloadJson)!;
            failure.Replay!.Supported.Should().BeTrue();
            failure.Replay.SourceKind.Should().Be(FlowExecutionSourceKind.Script);
            failure.Replay.SourceExecutionId.Should().Be(childId);
            failure.Replay.InputsReference.Should().Be("script-execution:" + childId);
            failure.ParentExecutionId.Should().Be(originalJobId.ToString());
            failure.RootExecutionId.Should().Be(originalJobId.ToString());
            (await db.Set<ScriptExecutionReplayRecord>().CountAsync(ct)).Should().Be(1);
            await evidence.ServiceProvider.GetRequiredService<IScriptService>().UpdateAsync(new(script.Id, null, null, null,
                "printf edited-after-native-step", null, null, script.SourceRevision), ct);
        }
        var commands = new StepReplayCommands();
        KeyedScriptAdmissionResult rerun;
        ExecutionAdmissionIdentity identity;
        FlowRunLease lease;
        await using (var admission = h.Services.CreateAsyncScope())
        {
            var db = admission.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var now = new DateTimeOffset(DateTimeOffset.UtcNow.UtcTicks / 10 * 10, TimeSpan.Zero);
            var input = new FlowEventEnvelope(7, failure.EventId, failure.OccurrenceId, flow.Version.Id,
                failure.OccurredAtUtc, null, flow.Authority)
                { ExecutionEvent = failure, SourceAdmissionKey = selection.AdmissionKey, SourceDeliveryId = selection.DeliveryId,
                  SourceEventIds = [failure.EventId] };
            Assert.True(FlowContractValidation.ValidEnvelope(input));
            var runId = Guid.NewGuid();
            lease = new(runId, Guid.NewGuid(), Guid.NewGuid(), 1, now.AddMinutes(2),
                flow.SourceInstanceId, flow.Version, input, 1) { CreatedAtUtc = now };
            var node = new FlowNodeCheckpointDto(flow.RerunNodeId, 5, 2, FlowNodeProgress.Dispatching,
                FlowActionKeys.Create(lease, flow.RerunNodeId), now, now.AddMinutes(10));
            db.FlowRuns.Add(new() { Id = runId, TenantId = 7, FlowId = flow.Version.FlowId, FlowVersionId = flow.Version.Id,
                EventId = selection.AdmissionKey, OccurrenceId = failure.OccurrenceId, EventJson = JsonSerializer.Serialize(input, StepJson),
                EventFingerprint = FlowContractValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(input, StepJson)),
                Status = FlowRunStatus.Running, CreatedAtUtc = now, Fence = lease.Fence, LeaseToken = lease.Token,
                LeaseOwner = lease.WorkerId, LeaseExpiresAtUtc = lease.ExpiresAtUtc,
                ContinuationJson = JsonSerializer.Serialize(new FlowContinuationDto(flow.RerunNodeId, null) { Node = node }, StepJson) });
            await db.SaveChangesAsync(ct);
            identity = new(FlowActionKeys.CreateExecution(lease, flow.RerunNodeId), 7, flow.Authority.PrincipalId,
                flow.Version.Id, runId, flow.RerunNodeId, 1)
                { Causation = new(failure.Causation!.RootOccurrenceId, failure.EventId, 1, 1, childId)
                    { RootExecutionId = failure.RootExecutionId } };
            rerun = await StepReplayService(admission.ServiceProvider, commands).StartReplayAsync(identity, lease, failure.Replay!, ct);
        }
        rerun.Binding.ExecutionId.Should().NotBe(childId).And.NotBe(originalJobId.ToString());
        commands.Dispatches.Should().Be(1);
        commands.AgentId.Should().Be(h.AgentId);
        commands.Environment.Should().Be((int)NetRatel.Shared.ClientEnvironment.Dev);
        var replayPayload = JsonSerializer.Deserialize<ExecLibraryScriptPayload>(commands.Payload)!;
        replayPayload.ScriptContent.Should().Be(script.Content).And.NotContain("edited-after-native-step");
        replayPayload.Parameters.Should().BeEquivalentTo(firstPayload.Parameters);
        replayPayload.TimeoutSeconds.Should().Be(firstPayload.TimeoutSeconds);
        replayPayload.WorkingDirectory.Should().Be(firstPayload.WorkingDirectory);
        replayPayload.Preferred.Should().Be(firstPayload.Preferred);
        await using (var nativeResult = h.Services.CreateAsyncScope())
            await nativeResult.ServiceProvider.GetRequiredService<IJobRunService>().UpdateTaskActivityStatusAsync(new(
                rerun.Binding.ExecutionId, "Completed", null, DateTimeOffset.UtcNow,
                ResultJson: """{"stdout":["synthetic child recovered"],"exitCode":0}""", ExitCode: 0), ct);
        await using (var restarted = h.Services.CreateAsyncScope())
        {
            var recovered = await StepReplayService(restarted.ServiceProvider, commands).StartReplayAsync(identity, lease, failure.Replay!, ct);
            recovered.Binding.ExecutionId.Should().Be(rerun.Binding.ExecutionId);
            recovered.Activity!.Status.Should().Be("Completed");
            var db = restarted.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var row = await db.OutboxMessages.AsNoTracking().SingleAsync(x => x.Type == FlowExecutionEventLimits.OutboxType &&
                x.Source == "script-terminal-commit" && x.EntityId == rerun.Binding.ExecutionId, ct);
            var actual = JsonSerializer.Deserialize(row.PayloadJson, FlowExecutionEventJsonContext.Default.FlowExecutionEventDto)!;
            actual.Outcome.Should().Be(FlowExecutionOutcome.Succeeded);
            actual.ParentExecutionId.Should().Be(childId);
            actual.RootExecutionId.Should().Be(originalJobId.ToString());
            actual.Causation!.FlowRunId.Should().Be(lease.RunId);
            actual.Causation.NodeId.Should().Be(flow.RerunNodeId);
            actual.Causation.ParentEventId.Should().Be(failure.EventId);
            actual.Causation.RecoveryAttempt.Should().Be(1);
            actual.Definition.Id.Should().Be(failure.Replay!.Definition.Id);
            actual.Definition.Revision.Should().Be(failure.Replay.Definition.Revision);
            actual.Definition.ContentHash.Should().Be(failure.Replay.Definition.ContentHash);
        }
        commands.Dispatches.Should().Be(1);
        h.Gateway.Dispatches.Should().Be(1);
        (await h.DetailsAsync(originalJobId, ct)).Run.Status.Should().Be(JobRunState.Failed);
    }

    [Fact]
    public async Task A_native_raw_command_never_advertises_or_retains_library_script_replay_material()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var h = await Harness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), ct, retainStepScriptReplay: true);
        var run = await h.StartAsync(ct);
        var child = Assert.Single((await h.DetailsAsync(run.Id, ct)).Activities);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Started, 3, null, false, ct);
        await h.LifecycleAsync(run.Id, JobGatewayLifecycleStatus.Completed, 4, """{"exitCode":0}""", false, ct);
        await using var scope = h.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Empty(await db.Set<ScriptExecutionReplayRecord>().AsNoTracking().ToArrayAsync(ct));
        Assert.Null(await scope.ServiceProvider.GetRequiredService<IScriptExecutionReplayStore>().ResolveAsync(7, child.RequestId, ct));
        Assert.DoesNotContain(await db.OutboxMessages.AsNoTracking().Where(row => row.Type == FlowExecutionEventLimits.OutboxType)
            .Select(row => row.PayloadJson).ToArrayAsync(ct), json =>
                JsonSerializer.Deserialize(json, FlowExecutionEventJsonContext.Default.FlowExecutionEventDto)!.SourceKind == FlowExecutionSourceKind.Script);
        h.Gateway.ObservedStepScriptReplayBeforeTransport.Should().BeFalse();
        h.Gateway.Dispatches.Should().Be(1);
    }

    private static readonly JsonSerializerOptions StepJson = new(JsonSerializerDefaults.Web);
    private sealed record StepReplayFlow(FlowVersionDto Version, FlowExecutionAuthorityDto Authority,
        Guid RerunNodeId, Guid SourceInstanceId);

    private static async Task<StepReplayFlow> PrepareStepReplayFlowAsync(Harness h, CancellationToken ct)
    {
        await using var scope = h.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var flowId = Guid.NewGuid(); var versionId = Guid.NewGuid(); var triggerId = Guid.NewGuid();
        var rerunId = Guid.NewGuid(); var finishId = Guid.NewGuid(); var source = Guid.NewGuid();
        var published = h.Clock.GetUtcNow().AddSeconds(-1);
        var authority = new FlowExecutionAuthorityDto("synthetic-step-operator");
        var graph = new FlowGraphDto(2,
            [new(triggerId, FlowNodeKind.ExecutionEvent, "Synthetic script failure", new(0, 0))
                { ExecutionTrigger = new([FlowExecutionSourceKind.Script], [FlowExecutionOutcome.Failed], FlowExecutionScope.AllInTenant) },
             new(rerunId, FlowNodeKind.RerunOriginalExecution, "Rerun exact child", new(250, 0)) { Rerun = new() },
             new(finishId, FlowNodeKind.Finish, "Finish", new(500, 0))],
            [new(triggerId, FlowNodeCatalogue.Event, rerunId, FlowNodeCatalogue.Input) { Id = Guid.NewGuid() },
             ..FlowNodeCatalogue.Find(FlowNodeKind.RerunOriginalExecution)!.Ports.Where(port => port.Direction == FlowPortDirection.Output)
                .Select(port => new FlowEdgeDto(rerunId, port.Id, finishId, FlowNodeCatalogue.Input) { Id = Guid.NewGuid() })], new());
        Assert.True(FlowGraphV2Validator.ValidatePublished(graph).Valid);
        var hash = FlowGraphSerialization.Hash(graph);
        var definition = new FlowDefinitionRecord { Id = flowId, TenantId = 7, Name = "Synthetic exact child replay",
            Enabled = true, EnabledSinceUtc = published, Revision = 1, CreatedAtUtc = published, UpdatedAtUtc = published,
            DraftJson = FlowGraphSerialization.Serialize(graph) };
        db.FlowDefinitions.Add(definition);
        db.FlowVersions.Add(new() { Id = versionId, FlowId = flowId, TenantId = 7, VersionNumber = 1,
            GraphJson = FlowGraphSerialization.Serialize(graph), ConfigurationHash = hash, PublishedBy = authority.PrincipalId,
            PublishedAtUtc = published, ExecutionAuthorityJson = JsonSerializer.Serialize(authority, StepJson) });
        db.FlowRuntimeIdentity.Add(new() { Id = 1, SourceInstanceId = source });
        await db.SaveChangesAsync(ct);
        definition.PublishedVersionId = versionId; definition.PublishedVersionNumber = 1;
        await db.SaveChangesAsync(ct);
        return new(new(versionId, flowId, 7, 1, graph, hash, authority.PrincipalId, published), authority, rerunId, source);
    }

    private static KeyedScriptExecutionService StepReplayService(IServiceProvider services, StepReplayCommands commands)
    {
        var db = services.GetRequiredService<OrchestratorDbContext>();
        var verifier = new StepReplayVerifier();
        var access = new StepReplayAccess();
        var source = new FlowExecutionEventAdmission(verifier, access, TimeProvider.System);
        var authority = new FlowExecutionAuthority(db, verifier, access,
            new MonitoringFlowTransactionAdmission(verifier, TimeProvider.System, source), TimeProvider.System, source);
        return new(db, new ExecutionAdmissionStore(db, services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), TimeProvider.System),
            services.GetRequiredService<IJobRunService>(), authority, commands, TimeProvider.System,
            services.GetRequiredService<IScriptExecutionReplayStore>());
    }

    private sealed class StepReplayVerifier : IFlowExecutionAuthorityVerifier
    {
        public Task<bool> AuthorizeAsync(int tenant, FlowExecutionAuthorityDto authority, CancellationToken ct = default) =>
            Task.FromResult(tenant == 7 && authority == new FlowExecutionAuthorityDto("synthetic-step-operator"));
    }
    private sealed class StepReplayAccess : IEffectiveAccessService
    {
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenant, CancellationToken ct = default) =>
            Task.FromResult(tenant == 7 && permission == NetRatelPermissions.ScriptExecute &&
                principal.FindFirst("netratel_principal_id")?.Value == "synthetic-step-operator" && !principal.IsInRole("Operator"));
        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenant, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReconcileBuiltInRolesAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
    private sealed class StepReplayCommands : NetRatel.API.Gateway.IAgentCommandAuthorityDispatcher
    {
        public int Dispatches { get; private set; }
        public Guid AgentId { get; private set; }
        public int Environment { get; private set; }
        public string Payload { get; private set; } = "";
        public bool IsAvailable(ClientKey client) => true;
        public Task DispatchAsync(ClientKey client, string commandId, string correlationId, string taskType,
            string payload, int environment, CancellationToken ct)
        {
            Dispatches++; AgentId = client.AgentId; Payload = payload; Environment = environment;
            return Task.CompletedTask;
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public ServiceProvider Services { get; private set; } = null!;
        public SaveGate Gate { get; } = new();
        public MutableClock Clock { get; } = new();
        public RecordingGateway Gateway { get; private set; } = null!;
        public bool RetainStepScriptReplay { get; private set; }
        public bool RetainDefinitionSnapshot { get; private set; }
        public bool RetainFlowRecovery { get; private set; }
        public StepReplayCommands RepairCommands { get; } = new();
        public Guid RecoveryConnectorId { get; } = Guid.NewGuid();
        public ActorRouter Primary { get; private set; } = null!;
        public ActorRouter Replica { get; private set; } = null!;
        public Guid AgentId { get; } = Guid.NewGuid();
        public ClientKey Client => new(7, AgentId);
        public OwnerSnapshot CommittedOwner { get; private set; } = null!;
        public AgentJobGatewayRegistration Registration { get; private set; } = null!;
        private IClientConnectionEpochStore Ownership => Services.GetRequiredService<IClientConnectionEpochStore>();
        private ActorSystem _actors = null!;
        public IJobRuntimeRouter ProductionRouter(TimeSpan timeout)
        {
            var required = DispatchProxy.Create<IRequiredActor<JobRuntimeRegion>, RequiredActorProxy>();
            ((RequiredActorProxy)(object)required).Actor = Primary.Region;
            return new AkkaJobRuntimeRouter(required, timeout);
        }
        public IJobRuntimeRouter CreateActorRegion() => new ActorRouter(
            _actors.ActorOf(JobCoordinatorActor.Props(Services.GetRequiredService<IJobObservationStore>())));
        public async Task<JobShadowObservationRecord[]> ObservationsAsync(ulong runId, CancellationToken ct)
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().JobShadowObservations
                .AsNoTracking().Where(x => x.JobRunId == runId).OrderBy(x => x.SourceEventId).ToArrayAsync(ct);
        }
        public static async Task<Harness> CreateAsync(string connection, CancellationToken ct, string? legacyClientIdentity = null, bool retainStepScriptReplay = false, bool retainFlowRecovery = false, bool retainDefinitionSnapshot = false)
        {
            var h = new Harness { RetainStepScriptReplay = retainStepScriptReplay || retainFlowRecovery, RetainFlowRecovery = retainFlowRecovery, RetainDefinitionSnapshot = retainDefinitionSnapshot };
            var services = new ServiceCollection();
            services.AddDbContext<OrchestratorDbContext>(o => o.UseNpgsql(connection).AddInterceptors(h.Gate));
            services.AddDbContext<NetRatelIdentityDbContext>(o => o.UseNpgsql(connection));
            services.AddSingleton<TimeProvider>(h.Clock);
            services.AddSingleton(new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10)));
            services.AddSingleton<IClientConnectionEpochStore, ClientConnectionEpochStore>();
            services.AddNetRatelJobObservationPersistence();
            services.AddScoped<IJobDefinitionService, JobDefinitionService>();
            services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
            services.AddScoped<IJobRunService, JobRunService>();
            services.AddScoped<IScriptService, ScriptService>();
            services.AddScoped<IJobExecutionSnapshotCapture, PinnedJobExecutionSnapshotCapture>();
            services.AddScoped<IScriptExecutionReplayStore, ScriptExecutionReplayStore>();
            services.AddScoped<NetRatel.Application.Requests.IRequestService, RequestService>();
            if (retainFlowRecovery)
            {
                services.AddLogging();
                services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
                    new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
                services.AddScoped<IEffectiveAccessService, EffectiveAccessService>();
                services.AddNetRatelFlows();
                services.AddScoped<FlowExecutionAuthority>();
                services.AddScoped<IKeyedExecutionAuthority>(provider => provider.GetRequiredService<FlowExecutionAuthority>());
                services.AddScoped<IExecutionAdmissionStore, ExecutionAdmissionStore>();
                services.AddScoped<IFlowExecutionDefinitionPins, FlowExecutionDefinitionPins>();
                services.AddSingleton<NetRatel.API.Gateway.IAgentCommandAuthorityDispatcher>(h.RepairCommands);
                services.AddScoped<IKeyedScriptExecutionService, KeyedScriptExecutionService>();
                services.AddScoped<IAkkaJobAuthorityService>(provider => h.Authority(provider, false));
                services.AddScoped<IFlowExecutionActionDispatcher, FlowExecutionActionDispatcher>();
            }
            h.Services = services.BuildServiceProvider();
            h._actors = ActorSystem.Create("owned-job-pg-" + Guid.NewGuid().ToString("N"));
            var store = h.Services.GetRequiredService<IJobObservationStore>();
            h.Primary = new(h._actors.ActorOf(JobCoordinatorActor.Props(store)));
            h.Replica = new(h._actors.ActorOf(JobCoordinatorActor.Props(store)));
            h.Gateway = new(h);
            await using var scope = h.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.Database.MigrateAsync(ct);
            var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
            await identity.Database.MigrateAsync(ct);
            await PairingBusinessAuthorityFixture.SeedAdministratorAsync(identity, "owned-test-admin", ct);
            var now = h.Clock.GetUtcNow();
            db.Tenants.Add(new() { Id = 7, Name = "Bounded ownership tenant", CreatedAtUtc = now, UpdatedAtUtc = now });
            db.Agents.Add(new() { Id = h.AgentId, TenantId = 7, CreatedAtUtc = now });
            db.Jobs.Add(new() { Id = 41, Name = "Bounded owned command", TenantId = 7, AgentId = h.AgentId,
                ClientIdentity = legacyClientIdentity ?? h.AgentId.ToString("D"), CreatedAtUtc = now, UpdatedAtUtc = now,
                OptionsJson = "{\"executionPolicy\":{\"expectedRuntimeSeconds\":60,\"hardTimeoutSeconds\":60}}" });
            db.JobSteps.Add(new() { Id = 42, JobId = 41, Ordinal = 1, Type = 0, Runner = "bash", Command = "true", Enabled = true });
            await db.SaveChangesAsync(ct);
            // Trusted server-ingress inputs are explicit provider fixture data. The real
            // reservation, first-heartbeat commit and deferred SQL acceptance guard grant
            // authority; no owner row/marker/fence is seeded by the fixture. Enrollment,
            // signed gRPC authentication and a physical native process are separate gates.
            h.Clock.ResetToUtcNow();
            var admittedAt = h.Clock.GetUtcNow();
            var request = new AdmissionRequest(h.Client, Guid.NewGuid(), Guid.NewGuid(), 0,
                admittedAt, admittedAt.AddSeconds(30), admittedAt.AddSeconds(600),
                new("owned-job-provider-fixture", ["presence"], null));
            var reserved = await h.Ownership.ReserveAsync(request, ct);
            reserved.Disposition.Should().Be(OwnershipDisposition.Accepted);
            reserved.Reservation.Should().NotBeNull();
            var committed = await h.Ownership.CommitAsync(reserved.Reservation!,
                new(reserved.Reservation!.Owner, 1, admittedAt), ct);
            committed.Disposition.Should().Be(OwnershipDisposition.Accepted);
            h.CommittedOwner = committed.Current!;
            h.CommittedOwner.Owner.Should().Be(reserved.Reservation.Owner);
            h.CommittedOwner.AcceptanceGuardAtUtc.Should().NotBeNull();
            h.CommittedOwner.Active.Should().BeTrue();
            h.CommittedOwner.AuthenticationExpiresAtUtc.Should().Be(request.AuthenticationExpiresAtUtc);
            h.Registration = h.Gateway.Register(h.CommittedOwner.Owner.Client, h.CommittedOwner.Owner.ConnectionId,
                checked((ulong)h.CommittedOwner.Owner.Epoch));
            h.Registration.IsCurrent.Should().BeTrue();
            h.Gateway.GetRegisteredOwner(h.Client).Should().Be(h.CommittedOwner.Owner);
            return h;
        }
        public async Task AdvanceWithPresenceHeartbeatsAsync(DateTimeOffset target, CancellationToken ct)
        {
            if (target < Clock.GetUtcNow()) throw new ArgumentOutOfRangeException(nameof(target));
            var originalOwner = CommittedOwner.Owner;
            var originalAuthenticationExpiry = CommittedOwner.AuthenticationExpiresAtUtc;
            while (Clock.GetUtcNow() < target)
            {
                var next = Clock.GetUtcNow().AddSeconds(30);
                Clock.UtcNow = next < target ? next : target;
                // Presence-only heartbeat: no optional validated authentication renewal.
                // Each <=30s step remains inside the original60s presence horizon. This
                // preserves the original600s auth lifetime and every native/Ask deadline.
                var heartbeat = await Ownership.RecordHeartbeatAsync(new(originalOwner,
                    checked(CommittedOwner.Sequence + 1), Clock.GetUtcNow()), ct);
                heartbeat.Disposition.Should().Be(OwnershipDisposition.Accepted);
                CommittedOwner = heartbeat.Current!;
                CommittedOwner.Owner.Should().Be(originalOwner);
                CommittedOwner.AuthenticationExpiresAtUtc.Should().Be(originalAuthenticationExpiry);
                Gateway.GetRegisteredOwner(Client).Should().Be(originalOwner);
            }
        }
        private AkkaJobAuthorityService Authority(IServiceProvider services, bool replica, ManagedOrchestrationInvocationGuard? managedGuard = null) => new(
            services.GetRequiredService<IJobDefinitionService>(), services.GetRequiredService<IJobRunService>(),
            new JobTaskBridge(RetainStepScriptReplay ? services.GetRequiredService<IScriptService>() : new EmptyScripts(), NullLogger<JobTaskBridge>.Instance), Gateway, replica ? Replica : Primary,
            new RecordingRealtimeFanoutSink(), new JobAuthorityIdGenerator(), new TestEnvironment(),
            managedGuard: managedGuard, db: services.GetRequiredService<OrchestratorDbContext>(), clock: Clock,
            requests: services.GetRequiredService<IRequestService>(),
            executionAdmissions: RetainFlowRecovery ? services.GetRequiredService<IExecutionAdmissionStore>() : null,
            keyedAuthority: RetainFlowRecovery ? services.GetRequiredService<IKeyedExecutionAuthority>() : null,
            snapshotCapture: RetainStepScriptReplay || RetainDefinitionSnapshot ? services.GetRequiredService<IJobExecutionSnapshotCapture>() : null,
            scriptReplayPins: RetainStepScriptReplay ? services.GetRequiredService<IScriptExecutionReplayStore>() : null);
        public async Task<JobRunInfo> StartAsync(CancellationToken ct, string? inputs = null, NetRatel.Shared.ClientEnvironment? environment = null)
        { await using var scope = Services.CreateAsyncScope(); return await Authority(scope.ServiceProvider, false).StartAsync(41, new("operator-test", inputs, null, Environment: environment), ct); }

        public async Task<int> SubmitCanonicalRequestAsync(string inputs, CancellationToken ct)
        {
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var request = await scope.ServiceProvider.GetRequiredService<IRequestService>().CreateAsync(
                new("synthetic-request-source", AgentId.ToString("D"), "41", inputs, 7, AgentId), ct);
            await ExecutionLifecycleOutbox.RecordSubmittedRequestIntentAsync(db, request, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return request.Id;
        }
        public async Task<JobRunInfo> StartRequestAsync(int requestId, bool replica, CancellationToken ct)
        {
            await using var scope = Services.CreateAsyncScope();
            return await Authority(scope.ServiceProvider, replica).StartRequestAsync(41,
                new("forged-caller-source", """{"phrase":"forged-caller-input"}""", "forged-caller-target"), requestId, ct);
        }
        private ClaimsPrincipal? _managedPrincipal;
        public async Task<JobRunInfo> StartManagedAsync(ulong runId, int requestId, CancellationToken ct)
        {
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var run = (await scope.ServiceProvider.GetRequiredService<IJobRunService>().GetAsync(runId, ct))!;
            var registry = Registry(db);
            return await Authority(scope.ServiceProvider, false, new(db, registry, Clock,
                new PairingAuthority(new PairingBusinessAuthorityFixture.Access(), scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>(), db))).StartManagedAsync(41,
                new(run.StartedBy, run.InputsJson, null), requestId, _managedPrincipal!, ct);
        }
        public async Task<bool> CancelAsync(ulong runId, bool replica, CancellationToken ct)
        { await using var scope = Services.CreateAsyncScope(); return await Authority(scope.ServiceProvider, replica).CancelAsync(runId, "operator-cancelled", ct); }
        public async Task RecoverAsync(ulong runId, bool replica, CancellationToken ct)
        { await using var scope = Services.CreateAsyncScope(); await Authority(scope.ServiceProvider, replica).RecoverAsync(runId, ct); }
        public async Task LifecycleAsync(ulong runId, JobGatewayLifecycleStatus status, ulong sequence, string? result, bool replica, CancellationToken ct,
            DateTimeOffset? reportedAt = null, DateTimeOffset? startedAt = null)
        {
            await using var scope = Services.CreateAsyncScope();
            var details = (await scope.ServiceProvider.GetRequiredService<IJobRunService>().GetDetailsAsync(runId, ct))!;
            var step = details.Steps.First(x => x.TaskRequestId is not null);
            await Authority(scope.ServiceProvider, replica).RecordLifecycleAsync(new(7, AgentId), new(runId, step.JobStepId!.Value,
                step.Id, step.Ordinal, step.TaskRequestId!, $"akka-job-{runId}", status, sequence, sequence,
                details.Activities.Single().CreatedAtUtc, reportedAt ?? Clock.GetUtcNow(), 100, result, status == JobGatewayLifecycleStatus.Failed ? 1 : 0,
                AuthenticatedOwner: CommittedOwner.Owner, StartedAtUtc: startedAt), ct);
        }
        public async Task<JobRunDetails> DetailsAsync(ulong runId, CancellationToken ct)
        { await using var scope = Services.CreateAsyncScope(); return (await scope.ServiceProvider.GetRequiredService<IJobRunService>().GetDetailsAsync(runId, ct))!; }
        public async Task<JobRunControlRecord> ControlAsync(ulong runId, CancellationToken ct)
        { await using var scope = Services.CreateAsyncScope(); return await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Set<JobRunControlRecord>().AsNoTracking().SingleAsync(x => x.RunId == checked((long)runId), ct); }
        public async Task<string> DurableSnapshotAsync(ulong runId, CancellationToken ct)
        {
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var observations = await db.JobShadowObservations.AsNoTracking().Where(row => row.JobRunId == runId)
                .OrderBy(row => row.SourceEventId).ToArrayAsync(ct);
            return JsonSerializer.Serialize(new
            {
                Details = await DetailsAsync(runId, ct), Control = await ControlAsync(runId, ct), Observations = observations
            });
        }
        public async Task<bool> TerminalReadyAsync(JobRunDetails details, CancellationToken ct)
        { await using var scope = Services.CreateAsyncScope(); return await OrchestrationCallbackProjection.TerminalReadyAsync(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(), details, ct); }
        public async Task<(ulong RunId, int RequestId)> SeedPendingIngressAsync(CancellationToken ct, bool authorized = false)
        {
            const ulong runId = 8001;
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var requests = scope.ServiceProvider.GetRequiredService<NetRatel.Application.Requests.IRequestService>();
            ServicePrincipalRegistration? registration = null;
            if (authorized)
            {
                var registry = Registry(db);
                var created = await PairingBusinessAuthorityFixture.CreateAsync(db, registry, 7,
                    [ServiceIdentityScopes.OrchestrationInvoke], "owned-test-admin", ct: ct);
                var authenticated = await registry.AuthenticateClientAsync(created.Principal.ClientId, created.ClientSecret, ct);
                Assert.NotNull(authenticated);
                Assert.True(await registry.CanIssueScopesAsync(authenticated, [ServiceIdentityScopes.OrchestrationInvoke], ct));
                registration = created.Principal;
                _managedPrincipal = Principal(registration);
                Assert.NotNull(await registry.ResolvePrincipalAsync(_managedPrincipal, ServiceIdentityScopes.OrchestrationInvoke, ct));
            }
            var principalId = registration?.Id ?? Guid.NewGuid();
            var source = $"service:{principalId:N}";
            var request = await requests.CreateAsync(new(source, AgentId.ToString("D"), "41", "{}", 7, AgentId), ct);
            var inputs = $"{{\"meta\":{{\"netratelRequestId\":\"{request.Id}\"}}}}";
            await scope.ServiceProvider.GetRequiredService<IJobRunService>().UpsertRunAsync(new(runId, 41, 7, AgentId.ToString("D"), source,
                JobRunState.Pending, 0, Clock.GetUtcNow(), null, null, null, inputs, null, AgentId), ct);
            db.Set<JobRunControlRecord>().Add(new() { RunId = checked((long)runId) });
            db.Set<ManagedOrchestrationRequestBinding>().Add(new() { RequestId = request.Id, ServicePrincipalId = principalId, TenantId = 7,
                AgentId = AgentId, JobDefinitionId = "41", ExecutionId = "8001", ParentRequestId = "actual-parent", RequestTaskId = "actual-task", CorrelationId = "actual-correlation",
                LinkId = registration?.LinkId, GrantHash = registration?.GrantHash,
                LinkRevision = registration?.LinkRevision ?? 0, PeerInstanceId = registration?.PeerInstanceId ?? "", PeerTenantId = registration?.PeerTenantId ?? "" });
            if (authorized)
                await requests.UpdateAsync(new(request.Id, null, null, null, "8001", null, null, null, null, null), ct);
            await db.SaveChangesAsync(ct);
            return (runId, request.Id);
        }
        private ServicePrincipalRegistry Registry(OrchestratorDbContext db)
        {
            var settings = new OwnedPublicSettings();
            var options = new OptionsMonitor<ServiceIdentityOptions>(new OptionsFactory<ServiceIdentityOptions>([], []), [], new OptionsCache<ServiceIdentityOptions>());
            var identity = Services.GetRequiredService<NetRatelIdentityDbContext>();
            return new(db, new ServiceIdentityRuntimeOptions(settings), options, new EmptyServiceClientDeploymentCatalog(),
                new PairingAuthority(new PairingBusinessAuthorityFixture.Access(), identity, db), Clock);
        }
        private static ClaimsPrincipal Principal(ServicePrincipalRegistration row) => new(new ClaimsIdentity(new[]
        {
            new Claim("sub", $"service:{row.Id:N}"), new Claim("client_id", row.ClientId),
            new Claim("token_use", ServiceIdentityClaims.Purpose), new Claim("auth_mode", "service"),
            new Claim(ServiceIdentityClaims.PrincipalId, row.Id.ToString("N")), new Claim(ServiceIdentityClaims.CredentialRevision, "1"),
            new Claim(ServiceIdentityClaims.GrantRevision, row.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new Claim(ServiceIdentityClaims.TenantId, "7"), new Claim(ServiceIdentityClaims.PeerInstanceId, row.PeerInstanceId),
            new Claim(ServiceIdentityClaims.PeerTenantId, row.PeerTenantId),
            new Claim(ServiceIdentityClaims.LinkRevision, row.LinkRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new Claim(ServiceIdentityClaims.LinkId, row.LinkId), new Claim(ServiceIdentityClaims.GrantHash, row.GrantHash),
            new Claim("scope", ServiceIdentityScopes.OrchestrationInvoke)
        }, "owned-managed-test"));
        public async ValueTask DisposeAsync() { Gate.Release(); Registration.Dispose(); await _actors.Terminate(); await Services.DisposeAsync(); }
    }

    private sealed class OwnedPublicSettings : IServicePublicSettingsResolver
    {
        public Task<ServicePublicSettingsEffective> ResolveAsync(CancellationToken ct = default) => Task.FromResult(new ServicePublicSettingsEffective(
            new ServiceIdentityOptions { Enabled = true, Issuer = "https://owned.example.test/services", ApiBaseUrl = "https://owned.example.test",
                WebBaseUrl = "https://web.owned.example.test", InstanceId = "d47bd363-5b79-4c9f-ae3b-47f79ae5ea06" }, 1, []));
    }

    private sealed class RecordingGateway(Harness harness) : IAgentJobGatewaySessionRegistry
    {
        private readonly AgentJobGatewaySessionRegistry _backend = new();
        public int Dispatches;
        public int Cancellations;
        public int? ExpectedCanonicalRequestId;
        public bool ObservedCanonicalRequestBeforeTransport;
        public bool AmbiguousNextDispatch;
        public bool ObservedStepScriptReplayBeforeTransport;
        public ulong LastDispatchRunId;
        public string? LastDispatchPayload;
        public AgentJobGatewayRegistration Register(ClientKey client, Guid id, ulong epoch, bool provisional = false) =>
            _backend.Register(client, id, epoch, provisional);
        public bool IsAvailable(ClientKey client) => _backend.IsAvailable(client);
        public OwnerKey? GetRegisteredOwner(ClientKey client) => _backend.GetRegisteredOwner(client);
        public async Task DispatchAsync(ClientKey client, JobGatewayStepDispatch dispatch, CancellationToken ct)
        {
            dispatch.ExpectedOwner.Should().Be(harness.CommittedOwner.Owner);
            var stored = await harness.DetailsAsync(dispatch.JobRunId, ct);
            var control = await harness.ControlAsync(dispatch.JobRunId, ct);
            Assert.Equal(JobRunState.Running, stored.Run.Status);
            Assert.NotNull(control.DispatchPreparedAtUtc); // Independent connection sees committed intent before IO.
            Assert.Equal(dispatch.RequestedAtUtc.AddSeconds(60), control.NativeDeadlineUtc);
            control.DispatchOwnerConnectionId.Should().Be(harness.CommittedOwner.Owner.ConnectionId);
            control.DispatchOwnerEpoch.Should().Be(harness.CommittedOwner.Owner.Epoch);
            if (ExpectedCanonicalRequestId is { } requestId)
            {
                await using var scope = harness.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                var request = await db.Requests.AsNoTracking().SingleAsync(row => row.Id == requestId, ct);
                request.Status.Should().Be("Processing");
                request.ExecutionId.Should().Be(dispatch.JobRunId.ToString());
                (await db.OutboxMessages.AnyAsync(row => row.Type == ExecutionLifecycleOutbox.RequestBindingOutboxType &&
                    row.EntityId == requestId.ToString() && row.CorrelationId == "job-run:" + dispatch.JobRunId, ct)).Should().BeTrue();
                ObservedCanonicalRequestBeforeTransport = true;
            }
            if (harness.RetainStepScriptReplay && dispatch.TaskType == TaskKinds.ExecLibraryScript)
            {
                await using var pinScope = harness.Services.CreateAsyncScope();
                var pinDb = pinScope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                var row = await pinDb.Set<ScriptExecutionReplayRecord>().AsNoTracking().SingleAsync(x => x.RequestId == dispatch.RequestId, ct);
                var pin = await pinScope.ServiceProvider.GetRequiredService<IScriptExecutionReplayStore>()
                    .ResolveAsync(client.TenantId, dispatch.RequestId, ct);
                pin.Should().NotBeNull();
                pin!.AgentId.Should().Be(client.AgentId);
                pin.NativePayloadJson.Should().Be(dispatch.PayloadJson);
                row.ProtectedSnapshotJson.Should().NotContain(pin.Script.Script.Content);
                ObservedStepScriptReplayBeforeTransport = true;
            }
            await _backend.DispatchAsync(client, dispatch, ct);
            var frame = await harness.Registration.Reader.ReadAsync(ct);
            frame.ConnectionId.Should().Be(harness.CommittedOwner.Owner.ConnectionId.ToString("D"));
            frame.ConnectionEpoch.Should().Be(checked((ulong)harness.CommittedOwner.Owner.Epoch));
            frame.Dispatch.Should().NotBeNull();
            frame.Dispatch.JobRunId.Should().Be(dispatch.JobRunId);
            LastDispatchRunId = dispatch.JobRunId;
            LastDispatchPayload = dispatch.PayloadJson;
            Interlocked.Increment(ref Dispatches);
            if (AmbiguousNextDispatch)
            {
                AmbiguousNextDispatch = false;
                throw new TimeoutException("Physical enqueue acknowledgement was lost.");
            }
        }
        public Task CancelAsync(ClientKey client, ulong runId, string reason, CancellationToken ct) =>
            CancelAsync(GetRegisteredOwner(client) ?? throw new AgentJobGatewaySessionUnavailableException(client), runId, reason, ct);
        public async Task CancelAsync(OwnerKey expectedOwner, ulong runId, string reason, CancellationToken ct)
        {
            expectedOwner.Should().Be(harness.CommittedOwner.Owner);
            Assert.NotNull((await harness.ControlAsync(runId, ct)).CancellationRequestedAtUtc);
            await _backend.CancelAsync(expectedOwner, runId, reason, ct);
            var frame = await harness.Registration.Reader.ReadAsync(ct);
            frame.ConnectionId.Should().Be(expectedOwner.ConnectionId.ToString("D"));
            frame.ConnectionEpoch.Should().Be(checked((ulong)expectedOwner.Epoch));
            frame.Cancel.Should().NotBeNull();
            frame.Cancel.JobRunId.Should().Be(runId);
            Interlocked.Increment(ref Cancellations);
        }
    }
    public sealed class MutableClock : TimeProvider
    {
        // PostgreSQL stores microseconds. Begin the synthetic clock at that precision so
        // the exact committed-deadline assertion also checks the dispatch value unchanged.
        public DateTimeOffset UtcNow = MicrosecondUtcNow();
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public void ResetToUtcNow() => UtcNow = MicrosecondUtcNow();
        internal static DateTimeOffset MicrosecondUtcNow()
        {
            var now = DateTimeOffset.UtcNow;
            return new DateTimeOffset(now.Ticks - now.Ticks % 10, TimeSpan.Zero);
        }
    }
    private sealed class ActorRouter(IActorRef actor) : IJobRuntimeRouter
    {
        public IActorRef Region => actor;
        public Func<IJobRunOwner, IJobRunOwner>? OwnerDecoration { get; set; }
        private TaskCompletionSource<bool>? _next;
        public Task ObserveNextOperation() { _next = new(TaskCreationOptions.RunContinuationsAsynchronously); return _next.Task; }
        public async Task<T> ExecuteOwnedAsync<T>(ulong id, Func<IJobRunOwner, CancellationToken, Task<T>> operation, CancellationToken ct)
        {
            var result = await actor.Ask<object>(new ExecuteOwnedJobRun(id, async (owner, ownedCt) =>
            { Interlocked.Exchange(ref _next, null)?.TrySetResult(true); return await operation(OwnerDecoration?.Invoke(owner) ?? owner, ownedCt); }, ct), TimeSpan.FromSeconds(30), ct);
            return (T)result;
        }
        public Task<JobMessageResult> RecordAsync(RecordJobObservation message, CancellationToken ct) => actor.Ask<JobMessageResult>(message, TimeSpan.FromSeconds(30), ct);
        public Task<JobRunView> GetStateAsync(ulong id, CancellationToken ct) => actor.Ask<JobRunView>(new GetJobRunProjection(id), TimeSpan.FromSeconds(30), ct);
        public Task<JobRuntimeStatus> ProbeAsync(CancellationToken ct) => actor.Ask<JobRuntimeStatus>(new ProbeJobRuntime(), TimeSpan.FromSeconds(30), ct);
    }
    public class RequiredActorProxy : DispatchProxy
    {
        public IActorRef Actor { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "GetAsync" when method.ReturnType == typeof(Task<IActorRef>) => Task.FromResult(Actor),
            "GetAsync" when method.ReturnType == typeof(ValueTask<IActorRef>) => new ValueTask<IActorRef>(Actor),
            "get_ActorRef" => Actor,
            _ => throw new NotSupportedException($"Unexpected actor requirement member {method?.Name}.")
        };
    }
    private sealed class EmptyScripts : IScriptService
    {
        public Task<IReadOnlyList<ScriptInfo>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScriptInfo>>([]);
        public Task<ScriptInfo?> GetAsync(ulong id, CancellationToken ct = default) => Task.FromResult<ScriptInfo?>(null);
        public Task<IReadOnlyList<ScriptParamInfo>> GetParamsAsync(ulong id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScriptParamInfo>>([]);
        public Task<ScriptInfo> CreateAsync(CreateScriptCommand c, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ScriptInfo?> UpdateAsync(UpdateScriptCommand c, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ScriptInfo?> DeleteAsync(ulong id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ScriptInfo?> ParseManifestAsync(ulong id, string? raw, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "NetRatel.Tests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
