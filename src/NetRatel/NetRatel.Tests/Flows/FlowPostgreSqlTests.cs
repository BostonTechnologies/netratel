using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Flows;
using NetRatel.Application.Netclaw;
using NetRatel.Shared.Contracts.Netclaw;
using NetRatel.Application.Notifications;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Netclaw;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Notifications;
using NetRatel.Tests.Infrastructure;
using Npgsql;
using Xunit;

namespace NetRatel.Tests.Flows;

[Collection(FlowPostgreSqlPersistenceCollection.Name)]
public sealed partial class FlowPostgreSqlTests(PostgreSqlPersistenceFixture postgres)
{
    [Fact]
    public async Task Migration_CAS_tenant_fences_and_database_immutable_versions_preserve_published_semantics()
    {
        await using var h = await Harness.CreateAsync(postgres);
        await using (var scope = h.Provider.CreateAsyncScope())
            scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.HasPendingModelChanges().Should().BeFalse();
        var originalDraft = FlowTestData.Graph();
        var unpinned = originalDraft with { Nodes = originalDraft.Nodes.Select(node =>
            node.Kind == FlowNodeKind.CreateIncident ? node with { ConnectorRevision = null } : node).ToArray() };
        var published = await h.PublishAsync(unpinned);
        var current = (await h.Definitions.GetAsync(17, published.FlowId))!;
        current.DraftMatchesPublishedVersion.Should().BeTrue();
        published.SourceDraftRevision.Should().NotBeNull();
        published.SourceDraftIdentity.Should().Be(FlowGraphSerialization.DraftIdentity(current.Name, current.Draft));
        published.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident).ConnectorRevision.Should().BeNull();
        var edit = current.Draft with { Nodes = current.Draft.Nodes.Select(node => node.Kind == FlowNodeKind.MapIncident ? node with { Mapping = new("changed", "draft only") } : node).ToArray() };
        var writes = await Task.WhenAll(Enumerable.Range(0, 8).Select(index => h.Definitions.SaveDraftAsync(17, current.Id, new(current.Revision, $"edit-{index}", edit), "editor")));
        writes.Count(write => write.Disposition == FlowWriteDisposition.Stored).Should().Be(1);
        writes.Count(write => write.Disposition == FlowWriteDisposition.Conflict).Should().Be(7);
        (await h.Definitions.GetVersionsAsync(17, current.Id)).Single().Graph.Should().BeEquivalentTo(published.Graph);
        (await h.Definitions.GetAsync(18, current.Id)).Should().BeNull();
        (await h.Definitions.GetVersionsAsync(18, current.Id)).Should().BeEmpty();
        (await h.Definitions.GetVersionAsync(17, published.Id))!.FlowId.Should().Be(current.Id);
        (await h.Definitions.GetVersionAsync(18, published.Id)).Should().BeNull();
        (await h.Definitions.SaveDraftAsync(18, current.Id, new(current.Revision, "foreign", edit), "editor")).Disposition.Should().Be(FlowWriteDisposition.NotFound);
        var newer = writes.Single(write => write.Disposition == FlowWriteDisposition.Stored).Definition!;
        newer.DraftMatchesPublishedVersion.Should().BeFalse();
        (await h.Definitions.PublishAsync(17, current.Id, new(current.Revision), FlowTestData.Authority))
            .Disposition.Should().Be(FlowWriteDisposition.Conflict);
        var disabled = (await h.Definitions.SetEnabledAsync(17, current.Id, new(newer.Revision, false), "editor")).Definition!;
        var second = (await h.Definitions.PublishAsync(17, current.Id, new(disabled.Revision), FlowTestData.Authority)).Version!;
        var exact = (await h.Definitions.GetVersionAsync(17, second.Id))!;
        exact.VersionNumber.Should().Be(2);
        exact.SourceDraftRevision.Should().Be(disabled.Revision);
        exact.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.MapIncident).Mapping!.TitleTemplate.Should().Be("changed");
        exact.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident).ConnectorRevision.Should().BeNull();
        (await h.Definitions.GetVersionAsync(17, published.Id))!.Graph.Should().BeEquivalentTo(published.Graph);
        var latest = (await h.Definitions.GetAsync(17, current.Id))!;
        latest.Enabled.Should().BeFalse();
        latest.DraftMatchesPublishedVersion.Should().BeTrue();
        await using (var scope = h.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            (await db.FlowRuns.CountAsync()).Should().Be(0);
            (await db.FlowActions.CountAsync()).Should().Be(0);
        }
        await using var connection = new NpgsqlConnection(h.Connection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("UPDATE \"FlowVersions\" SET \"ConfigurationHash\" = repeat('0',64) WHERE \"Id\" = @id", connection);
        command.Parameters.AddWithValue("id", published.Id);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task A_schema_one_writer_cannot_downgrade_a_newer_draft_or_erase_its_metadata()
    {
        await using var h = await Harness.CreateAsync(postgres);
        var created = (await h.Definitions.CreateAsync(17, new("Newer draft fixture"), "editor")).Definition!;
        var upgraded = FlowDraftMigration.UpgradeToSchemaTwo(created.Draft);
        var serialized = JsonSerializer.Serialize(upgraded, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await using (var scope = h.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var row = await db.FlowDefinitions.SingleAsync(row => row.Id == created.Id);
            row.DraftJson = serialized;
            await db.SaveChangesAsync();
        }
        var result = await h.Definitions.SaveDraftAsync(17, created.Id,
            new(created.Revision, "Old writer", created.Draft), "editor");
        result.Disposition.Should().Be(FlowWriteDisposition.Invalid);
        result.Code.Should().Be("graph-schema-downgrade");
        var retained = (await h.Definitions.GetAsync(17, created.Id))!;
        retained.Revision.Should().Be(created.Revision);
        JsonSerializer.Serialize(retained.Draft, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Should().Be(serialized);
    }

    [Fact]
    public async Task Concurrent_duplicate_ingress_has_one_real_run_and_rejects_changed_payload_and_foreign_version()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); var input = h.Event(version);
        await using var second = h.NewProvider(); var ingress2 = second.GetRequiredService<IFlowEventIngress>();
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(index => (index % 2 == 0 ? h.Ingress : ingress2).EnqueueAsync(input)));
        results.Count(result => result.Disposition == FlowIngressDisposition.Enqueued).Should().Be(1);
        results.Count(result => result.Disposition == FlowIngressDisposition.Duplicate).Should().Be(11);
        results.Select(result => result.RunId).Distinct().Should().ContainSingle();
        (await h.Ingress.EnqueueAsync(input with { Data = input.Data with { NumericValue = 99 } })).Disposition.Should().Be(FlowIngressDisposition.Conflict);
        (await h.Ingress.EnqueueAsync(input with { TenantId = 18 })).Disposition.Should().Be(FlowIngressDisposition.Invalid);
        (await h.Ingress.GetOutcomeAsync(18, results[0].RunId!.Value)).Should().BeNull();
        (await h.Ingress.FindOutcomeAsync(17, input.EventId, version.Id))!.Id.Should().Be(results[0].RunId!.Value);
        (await h.Ingress.FindOutcomeAsync(18, input.EventId, version.Id)).Should().BeNull();
        (await h.Ingress.FindOutcomeAsync(17, input.EventId, Guid.NewGuid())).Should().BeNull();
        (await h.Definitions.GetRunByIdAsync(17, results[0].RunId!.Value))!.Run.FlowId.Should().Be(version.FlowId);
        (await h.Definitions.GetRunByIdAsync(18, results[0].RunId!.Value)).Should().BeNull();
        var claims = await Task.WhenAll(h.Store.ClaimAsync(Guid.NewGuid()), second.GetRequiredService<IFlowExecutionStore>().ClaimAsync(Guid.NewGuid()));
        claims.Count(lease => lease is not null).Should().Be(1);
    }

    [Fact]
    public async Task Disabled_ingress_persists_terminal_history_and_cannot_resurrect_after_enable()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync();
        var definition = (await h.Definitions.GetAsync(17, version.FlowId))!;
        var disabled = (await h.Definitions.SetEnabledAsync(17, definition.Id, new(definition.Revision, false), "editor")).Definition!;
        var input = h.Event(version); var result = await h.Ingress.EnqueueAsync(input);
        result.Disposition.Should().Be(FlowIngressDisposition.Disabled); result.RunId.Should().NotBeNull();
        (await h.Ingress.GetOutcomeAsync(17, result.RunId!.Value))!.Status.Should().Be(FlowRunStatus.Failed);
        await h.Definitions.SetEnabledAsync(17, definition.Id, new(disabled.Revision, true), "editor");
        (await h.Ingress.EnqueueAsync(input)).Disposition.Should().Be(FlowIngressDisposition.Duplicate);
        (await h.Store.ClaimAsync(Guid.NewGuid())).Should().BeNull(); h.Dispatcher.Sends.Should().Be(0);
    }

    [Fact]
    public async Task Publish_cannot_silently_replace_a_selected_connector_configuration_revision()
    {
        await using var h = await Harness.CreateAsync(postgres);
        var created = (await h.Definitions.CreateAsync(17, new("pinned selection"), "editor")).Definition!;
        var saved = (await h.Definitions.SaveDraftAsync(17, created.Id, new(created.Revision, created.Name, FlowTestData.Graph()), "editor")).Definition!;
        h.Catalog.Revision = 2;
        var result = await h.Definitions.PublishAsync(17, saved.Id, new(saved.Revision), FlowTestData.Authority);
        result.Disposition.Should().Be(FlowWriteDisposition.Conflict); result.Code.Should().Be("connector-revision-conflict");
        (await h.Definitions.GetVersionsAsync(17, created.Id)).Should().BeEmpty(); h.Dispatcher.Sends.Should().Be(0);
    }

    [Fact]
    public async Task Stable_incident_connection_follows_maintenance_only_for_new_action_snapshots()
    {
        await using var h = await Harness.CreateAsync(postgres);
        var version = await h.PublishAsync();
        var store = h.Store;
        await h.Ingress.EnqueueAsync(h.Event(version));
        var lease = (await store.ClaimAsync(Guid.NewGuid()))!;
        var draft = Draft(lease);
        var original = await AdmitRequestAsync(store, lease, draft);
        Assert.Equal(1, original.ConnectorRevision);
        Assert.True(await store.SavePreparedActionAsync(lease, draft.ActionNodeId, original));

        await using (var scope = h.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var connector = await db.RatelDeskConnectors.SingleAsync();
            connector.Revision = 4;
            connector.RowVersion++;
            await db.SaveChangesAsync();
        }
        h.Catalog.Revision = 4;
        var resumed = await store.GetOrCreateActionAsync(lease, draft);
        Assert.Equal(1, resumed!.AdmittedConnectorRevision);
        Assert.Equal(original.IdempotencyKey, resumed.Request!.IdempotencyKey);
        Assert.Equal(original.SemanticFingerprint, resumed.Request.SemanticFingerprint);

        var next = await h.Ingress.EnqueueAsync(h.Event(version));
        Assert.True(await h.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync());
        var delivered = (await h.Definitions.GetRunByIdAsync(17, next.RunId!.Value))!;
        var action = Assert.Single(delivered.Actions);
        Assert.Equal(4, action.ConnectorRevision);
        Assert.NotNull(action.Receipt);
        Assert.Equal(1, h.Dispatcher.Sends);
        Assert.Equal(version.Id, (await h.Definitions.GetAsync(17, version.FlowId))!.PublishedVersionId);
    }

    [Fact]
    public async Task Durable_send_fence_rejects_modified_lease_graph_instance_identity_and_mapping_payload()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); await h.Ingress.EnqueueAsync(h.Event(version));
        var lease = (await h.Store.ClaimAsync(Guid.NewGuid()))!; var draft = Draft(lease);
        (await h.Store.GetOrCreateActionAsync(lease, draft with { Fields = new("unreviewed title", "unreviewed payload") })).Should().BeNull();
        var graph = version.Graph with { Nodes = version.Graph.Nodes.Select(node => node.Kind == FlowNodeKind.MapIncident ? node with { Mapping = new("tampered", "tampered") } : node).ToArray() };
        var tampered = lease with { Version = version with { Graph = graph, ConfigurationHash = FlowContractValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(graph, new JsonSerializerOptions(JsonSerializerDefaults.Web))) } };
        (await h.Store.GetOrCreateActionAsync(tampered, Draft(tampered))).Should().BeNull();
        var otherInstance = lease with { SourceInstanceId = Guid.NewGuid() };
        (await h.Store.GetOrCreateActionAsync(otherInstance, Draft(otherInstance))).Should().BeNull();
        (await h.Store.GetOrCreateActionAsync(lease, draft)).Should().NotBeNull();
    }

    [Fact]
    public async Task Remote_commit_before_receipt_becomes_DeliveryUnknown_and_never_blindly_sends_again()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); await h.Ingress.EnqueueAsync(h.Event(version));
        var first = (await h.Store.ClaimAsync(Guid.NewGuid()))!; var draft = Draft(first);
        var prepared = await AdmitRequestAsync(h.Store, first, draft);
        (await h.Store.SavePreparedActionAsync(first, draft.ActionNodeId, prepared)).Should().BeTrue();
        (await h.Store.StartActionAsync(first, draft.ActionNodeId))!.Status.Should().Be(FlowActionStatus.Dispatching);
        // The deterministic receiver committed, but the sender crashed before recording its receipt.
        await h.Dispatcher.DispatchAsync(prepared); h.Clock.Advance(FlowLimits.LeaseDuration + TimeSpan.FromSeconds(1));
        await using var restarted = h.NewProvider(); var store = restarted.GetRequiredService<IFlowExecutionStore>();
        var reclaimed = (await store.ClaimAsync(Guid.NewGuid()))!;
        reclaimed.Fence.Should().BeGreaterThan(first.Fence); reclaimed.SourceInstanceId.Should().Be(first.SourceInstanceId);
        var recovered = (await store.GetOrCreateActionAsync(reclaimed, Draft(reclaimed)))!;
        recovered.Status.Should().Be(FlowActionStatus.DeliveryUnknown); recovered.Request.Should().BeEquivalentTo(prepared);
        (await store.CompleteActionAsync(first, draft.ActionNodeId, new(FlowIncidentActionResultKind.Succeeded, "created", new("too-late")))).Should().BeFalse();
        (await store.CompleteRunAsync(reclaimed, new(FlowRunStatus.DeliveryUnknown, "delivery-unknown"))).Should().BeTrue();
        (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse();
        h.Dispatcher.Sends.Should().Be(1);
    }

    [Fact]
    public async Task Persisted_receipt_after_crash_finishes_run_without_replaying_even_after_current_grants_are_revoked()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); var queued = await h.Ingress.EnqueueAsync(h.Event(version));
        var lease = (await h.Store.ClaimAsync(Guid.NewGuid()))!; var draft = Draft(lease); var request = await AdmitRequestAsync(h.Store, lease, draft);
        await h.Store.SavePreparedActionAsync(lease, draft.ActionNodeId, request); await h.Store.StartActionAsync(lease, draft.ActionNodeId);
        var receipt = await h.Dispatcher.DispatchAsync(request);
        (await h.Store.CompleteActionAsync(lease, draft.ActionNodeId, receipt)).Should().BeTrue();
        h.Clock.Advance(FlowLimits.LeaseDuration + TimeSpan.FromSeconds(1)); h.Authority.Allowed = false; h.Guard.Allowed = false;
        await using var restarted = h.NewProvider();
        (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        (await h.Ingress.GetOutcomeAsync(17, queued.RunId!.Value))!.Status.Should().Be(FlowRunStatus.Succeeded);
        h.Dispatcher.Sends.Should().Be(1); h.Dispatcher.Preparations.Should().Be(0);
        (await h.Definitions.GetRunAsync(17, version.FlowId, queued.RunId.Value))!.Actions.Single().Receipt.Should().Be(receipt.Receipt);
    }

    [Fact]
    public async Task Cancellation_after_a_committed_action_receipt_cannot_overwrite_verified_success()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); var queued = await h.Ingress.EnqueueAsync(h.Event(version));
        using var cancelled = new CancellationTokenSource(); h.Dispatcher.AfterSend = cancelled.Cancel;
        (await h.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync(cancelled.Token)).Should().BeTrue();
        (await h.Ingress.GetOutcomeAsync(17, queued.RunId!.Value))!.Status.Should().Be(FlowRunStatus.Succeeded);
        (await h.Definitions.GetRunByIdAsync(17, queued.RunId.Value))!.Actions.Single().Receipt.Should().NotBeNull();
        (await h.Store.ClaimAsync(Guid.NewGuid())).Should().BeNull(); h.Dispatcher.Sends.Should().Be(1);
    }

    [Fact]
    public async Task Verified_safe_replay_reclaims_the_same_key_and_exact_payload_while_stale_worker_cannot_commit()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); await h.Ingress.EnqueueAsync(h.Event(version));
        var old = (await h.Store.ClaimAsync(Guid.NewGuid()))!; var draft = Draft(old); var request = await AdmitRequestAsync(h.Store, old, draft, safeReplay: true);
        await h.Store.SavePreparedActionAsync(old, draft.ActionNodeId, request); await h.Store.StartActionAsync(old, draft.ActionNodeId);
        h.Clock.Advance(FlowLimits.LeaseDuration + TimeSpan.FromSeconds(1)); await using var restarted = h.NewProvider();
        var store = restarted.GetRequiredService<IFlowExecutionStore>(); var current = (await store.ClaimAsync(Guid.NewGuid()))!;
        await store.GetOrCreateActionAsync(current, Draft(current)); var retry = (await store.StartActionAsync(current, draft.ActionNodeId))!;
        retry.Request.Should().BeEquivalentTo(request); retry.Attempts.Should().Be(2);
        (await store.CompleteRunAsync(old, new(FlowRunStatus.Failed, "stale"))).Should().BeFalse();
        (await store.CompleteActionAsync(old, draft.ActionNodeId, new(FlowIncidentActionResultKind.Succeeded, "created", new("stale")))).Should().BeFalse();
        (await store.CompleteActionAsync(current, draft.ActionNodeId, new(FlowIncidentActionResultKind.Succeeded, "created", new("original-key-result")))).Should().BeTrue();
        (await store.CompleteRunAsync(current, new(FlowRunStatus.Succeeded, "completed"))).Should().BeTrue();
    }

    [Fact]
    public async Task Last_allowed_safe_replay_send_with_lost_receipt_remains_unknown_at_the_action_attempt_cap()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); var queued = await h.Ingress.EnqueueAsync(h.Event(version));
        var lease = (await h.Store.ClaimAsync(Guid.NewGuid()))!; var draft = Draft(lease); var request = await AdmitRequestAsync(h.Store, lease, draft, safeReplay: true);
        await h.Store.SavePreparedActionAsync(lease, draft.ActionNodeId, request);
        for (var attempt = 1; attempt < FlowLimits.MaximumActionAttempts; attempt++)
        {
            (await h.Store.StartActionAsync(lease, draft.ActionNodeId))!.Attempts.Should().Be(attempt);
            await h.Store.CompleteActionAsync(lease, draft.ActionNodeId, new(FlowIncidentActionResultKind.RetryableSafe, "known-no-effect", RetryAfter: TimeSpan.Zero));
            await h.Store.CompleteRunAsync(lease, new(FlowRunStatus.RetryWaiting, "retry-waiting"));
            lease = (await h.Store.ClaimAsync(Guid.NewGuid()))!; draft = Draft(lease); await h.Store.GetOrCreateActionAsync(lease, draft);
        }
        (await h.Store.StartActionAsync(lease, draft.ActionNodeId))!.Attempts.Should().Be(FlowLimits.MaximumActionAttempts);
        await h.Dispatcher.DispatchAsync(request); // remote commit followed by sender crash, with no local receipt
        h.Clock.Advance(FlowLimits.LeaseDuration + TimeSpan.FromSeconds(1)); await using var restarted = h.NewProvider(); var store = restarted.GetRequiredService<IFlowExecutionStore>();
        var reclaimed = (await store.ClaimAsync(Guid.NewGuid()))!; await store.GetOrCreateActionAsync(reclaimed, Draft(reclaimed));
        var capped = (await store.StartActionAsync(reclaimed, draft.ActionNodeId))!;
        capped.Status.Should().Be(FlowActionStatus.DeliveryUnknown); capped.Request.Should().BeEquivalentTo(request);
        await store.CompleteRunAsync(reclaimed, new(FlowRunStatus.DeliveryUnknown, "delivery-unknown"));
        (await h.Ingress.GetOutcomeAsync(17, queued.RunId!.Value))!.Status.Should().Be(FlowRunStatus.DeliveryUnknown);
        (await store.ClaimAsync(Guid.NewGuid())).Should().BeNull(); h.Dispatcher.Sends.Should().Be(1);
    }

    [Theory]
    [InlineData(FlowIncidentActionResultKind.Unavailable)]
    [InlineData(FlowIncidentActionResultKind.Failed)]
    [InlineData(FlowIncidentActionResultKind.RetryableSafe)]
    public async Task A_current_non_success_cannot_prove_an_interrupted_prior_safe_replay_send_did_not_commit(FlowIncidentActionResultKind currentResult)
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); var queued = await h.Ingress.EnqueueAsync(h.Event(version));
        var lease = (await h.Store.ClaimAsync(Guid.NewGuid()))!; var draft = Draft(lease); var request = await AdmitRequestAsync(h.Store, lease, draft, safeReplay: true);
        await h.Store.SavePreparedActionAsync(lease, draft.ActionNodeId, request); await h.Store.StartActionAsync(lease, draft.ActionNodeId);
        await h.Dispatcher.DispatchAsync(request); // committed earlier send, but receipt was lost
        h.Clock.Advance(FlowLimits.LeaseDuration + TimeSpan.FromSeconds(1)); h.Dispatcher.Returns = new(currentResult, "current-connector-rejection");
        await using var restarted = h.NewProvider(); await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync();
        (await h.Ingress.GetOutcomeAsync(17, queued.RunId!.Value))!.Status.Should().Be(FlowRunStatus.DeliveryUnknown);
        (await h.Store.ClaimAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Theory]
    [InlineData("grant")]
    [InlineData("suppress")]
    [InlineData("disable")]
    [InlineData("expire")]
    public async Task A_change_during_preparation_is_rechecked_before_any_irreversible_dispatch(string change)
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); var queued = await h.Ingress.EnqueueAsync(h.Event(version));
        h.Dispatcher.BeforePrepare = async () =>
        {
            if (change == "grant") h.Authority.Allowed = false;
            if (change == "suppress") h.Guard.Allowed = false;
            if (change == "expire") h.Clock.Advance(FlowLimits.LeaseDuration + TimeSpan.FromSeconds(1));
            if (change == "disable") { var current = (await h.Definitions.GetAsync(17, version.FlowId))!; await h.Definitions.SetEnabledAsync(17, current.Id, new(current.Revision, false), "editor"); }
        };
        await h.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync();
        h.Dispatcher.Sends.Should().Be(0);
        if (change != "expire") (await h.Ingress.GetOutcomeAsync(17, queued.RunId!.Value))!.Status.Should().Be(FlowRunStatus.Failed);
        else (await h.Store.ClaimAsync(Guid.NewGuid())).Should().NotBeNull("an expired worker cannot commit a terminal outcome using its old fence");
    }

    [Fact]
    public async Task Prepared_payload_and_receipt_are_database_immutable_and_unknown_history_is_retained()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); var queued = await h.Ingress.EnqueueAsync(h.Event(version));
        var lease = (await h.Store.ClaimAsync(Guid.NewGuid()))!; var draft = Draft(lease); var request = await AdmitRequestAsync(h.Store, lease, draft);
        await h.Store.SavePreparedActionAsync(lease, draft.ActionNodeId, request);
        var changed = request with { Target = request.Target with { CustomerId = "other-customer" } }; changed = changed with { SemanticFingerprint = FlowContractValidation.Fingerprint(changed) };
        (await h.Store.SavePreparedActionAsync(lease, draft.ActionNodeId, changed)).Should().BeFalse();
        await using (var connection = new NpgsqlConnection(h.Connection))
        {
            await connection.OpenAsync(); await using var command = new NpgsqlCommand("UPDATE \"FlowActions\" SET \"PreparedJson\" = '{}'::jsonb WHERE \"RunId\" = @id", connection);
            command.Parameters.AddWithValue("id", lease.RunId);
            (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync())).SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        }
        await h.Store.StartActionAsync(lease, draft.ActionNodeId); await h.Store.CompleteActionAsync(lease, draft.ActionNodeId, new(FlowIncidentActionResultKind.DeliveryUnknown, "ambiguous"));
        await h.Store.CompleteRunAsync(lease, new(FlowRunStatus.DeliveryUnknown, "ambiguous"));
        h.Clock.Advance(FlowLimits.HistoryRetention + TimeSpan.FromDays(1)); (await h.Store.PruneHistoryAsync()).Should().Be(0);
        (await h.Ingress.GetOutcomeAsync(17, queued.RunId!.Value))!.Status.Should().Be(FlowRunStatus.DeliveryUnknown);
    }

    [Fact]
    public async Task History_pruning_cannot_turn_an_expired_event_into_a_fresh_action()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); var input = h.Event(version);
        var queued = await h.Ingress.EnqueueAsync(input); var lease = (await h.Store.ClaimAsync(Guid.NewGuid()))!;
        await h.Store.CompleteRunAsync(lease, new(FlowRunStatus.Failed, "fixture-failed"));
        h.Clock.Advance(FlowLimits.HistoryRetention + TimeSpan.FromDays(1)); (await h.Store.PruneHistoryAsync()).Should().Be(1);
        (await h.Ingress.GetOutcomeAsync(17, queued.RunId!.Value)).Should().BeNull();
        (await h.Ingress.EnqueueAsync(input)).Code.Should().Be("flow-event-expired");
        (await h.Store.ClaimAsync(Guid.NewGuid())).Should().BeNull(); h.Dispatcher.Sends.Should().Be(0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Exhausted_execution_budget_preserves_verified_receipts_and_ambiguous_sends(bool receiptCommitted, bool ageBudget)
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(); var queued = await h.Ingress.EnqueueAsync(h.Event(version));
        var lease = (await h.Store.ClaimAsync(Guid.NewGuid()))!; var draft = Draft(lease); var request = await AdmitRequestAsync(h.Store, lease, draft);
        await h.Store.SavePreparedActionAsync(lease, draft.ActionNodeId, request); await h.Store.StartActionAsync(lease, draft.ActionNodeId);
        var result = await h.Dispatcher.DispatchAsync(request);
        if (receiptCommitted) await h.Store.CompleteActionAsync(lease, draft.ActionNodeId, result);
        if (ageBudget) h.Clock.Advance(FlowLimits.MaximumRetryAge + TimeSpan.FromSeconds(1));
        else
        {
            await using var scope = h.Provider.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.FlowRuns.Where(run => run.Id == lease.RunId).ExecuteUpdateAsync(set => set.SetProperty(run => run.Attempts, FlowLimits.MaximumActionAttempts * 2));
            h.Clock.Advance(FlowLimits.LeaseDuration + TimeSpan.FromSeconds(1));
        }
        await using var restarted = h.NewProvider(); (await restarted.GetRequiredService<IFlowExecutionStore>().ClaimAsync(Guid.NewGuid())).Should().BeNull();
        (await h.Ingress.GetOutcomeAsync(17, queued.RunId!.Value))!.Status.Should().Be(receiptCommitted ? FlowRunStatus.Succeeded : FlowRunStatus.DeliveryUnknown);
        (await h.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse(); h.Dispatcher.Sends.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Group_retries_respect_each_target_deadline_and_keep_successful_or_unknown_siblings_unchanged(bool slackUnknown)
    {
        await using var h = await Harness.CreateAsync(postgres);
        var version = await h.PublishAsync(FlowTestData.GroupGraph()); var queued = await h.Ingress.EnqueueAsync(h.Event(version));
        h.Notifications.DiscordRetryOnce = true; h.Notifications.SlackUnknown = slackUnknown; h.Notifications.SlackRetryOnce = !slackUnknown;
        (await h.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        var first = (await h.Definitions.GetRunByIdAsync(17, queued.RunId!.Value))!;
        first.Run.Status.Should().Be(FlowRunStatus.RetryWaiting);
        first.Actions.Should().HaveCount(3);
        first.Actions.Single(action => action.Kind == FlowActionKind.RatelDeskIncident).Status.Should().Be(FlowActionStatus.Succeeded);
        first.Actions.Single(action => action.Kind == FlowActionKind.Discord).Status.Should().Be(FlowActionStatus.RetryWaiting);
        first.Actions.Single(action => action.Kind == FlowActionKind.Slack).Status.Should().Be(slackUnknown ? FlowActionStatus.DeliveryUnknown : FlowActionStatus.RetryWaiting);
        await using var restarted = h.NewProvider();
        (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        var finished = (await h.Definitions.GetRunByIdAsync(17, queued.RunId.Value))!;
        finished.Run.Status.Should().Be(slackUnknown ? FlowRunStatus.PartiallySucceeded : FlowRunStatus.RetryWaiting);
        h.Dispatcher.Sends.Should().Be(1); h.Notifications.Calls[FlowActionKind.Discord].Should().Be(2); h.Notifications.Calls[FlowActionKind.Slack].Should().Be(1);
        finished.Actions.Single(action => action.Kind == FlowActionKind.RatelDeskIncident).Receipt.Should()
            .Be(first.Actions.Single(action => action.Kind == FlowActionKind.RatelDeskIncident).Receipt);
        if (slackUnknown)
        {
            h.Clock.Advance(FlowLimits.HistoryRetention + TimeSpan.FromDays(1));
            (await h.Store.PruneHistoryAsync()).Should().Be(0, "a partial run retains an uncertain notification's delivery key");
        }
        else
        {
            h.Clock.Advance(TimeSpan.FromSeconds(31));
            (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
            (await h.Ingress.GetOutcomeAsync(17, queued.RunId.Value))!.Status.Should().Be(FlowRunStatus.Succeeded);
            h.Dispatcher.Sends.Should().Be(1); h.Notifications.Calls[FlowActionKind.Discord].Should().Be(2); h.Notifications.Calls[FlowActionKind.Slack].Should().Be(2);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task Long_provider_retry_after_preserves_its_deadline_or_explicitly_exhausts_the_remaining_run_age(int ageHours)
    {
        await using var h = await Harness.CreateAsync(postgres);
        var version = await h.PublishAsync(FlowTestData.GroupGraph()); var queued = await h.Ingress.EnqueueAsync(h.Event(version));
        h.Notifications.DiscordRetryOnce = true; h.Notifications.DiscordRetryAfter = TimeSpan.FromHours(2);
        h.Clock.Advance(TimeSpan.FromHours(ageHours));
        var retryAt = h.Clock.GetUtcNow() + h.Notifications.DiscordRetryAfter;
        (await h.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        var first = (await h.Definitions.GetRunByIdAsync(17, queued.RunId!.Value))!;
        var discord = first.Actions.Single(action => action.Kind == FlowActionKind.Discord);
        var exhausted = ageHours > 0;
        discord.Status.Should().Be(exhausted ? FlowActionStatus.Failed : FlowActionStatus.RetryWaiting);
        discord.Code.Should().Be(exhausted ? "retry-budget-exhausted" : "rate-limited");
        first.Run.Status.Should().Be(exhausted ? FlowRunStatus.PartiallySucceeded : FlowRunStatus.RetryWaiting);
        first.Actions.Should().NotContain(action => action.Status == FlowActionStatus.DeliveryUnknown,
            "a confirmed rate-limit rejection is known to have created no notification");
        await using (var scope = h.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var action = await db.FlowActions.SingleAsync(row => row.RunId == queued.RunId.Value && row.NodeId == discord.NodeId);
            if (exhausted) action.NextAttemptAtUtc.Should().BeNull();
            else action.NextAttemptAtUtc.Should().BeCloseTo(retryAt, TimeSpan.FromMicroseconds(1));
        }
        h.Clock.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
        (await h.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse();
        h.Notifications.Calls[FlowActionKind.Discord].Should().Be(1);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        (await h.Provider.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().Be(!exhausted);
        (await h.Ingress.GetOutcomeAsync(17, queued.RunId.Value))!.Status.Should()
            .Be(exhausted ? FlowRunStatus.PartiallySucceeded : FlowRunStatus.Succeeded);
        h.Notifications.Calls[FlowActionKind.Discord].Should().Be(exhausted ? 1 : 2);
        h.Notifications.Calls[FlowActionKind.Slack].Should().Be(1); h.Dispatcher.Sends.Should().Be(1);
    }

    [Fact]
    public async Task Notification_connector_CAS_tenant_scope_and_tombstone_preserve_the_winning_configuration()
    {
        await using var h = await Harness.CreateAsync(postgres);
        var original = new NotificationConnectorState(Guid.NewGuid(), 17, 1, "owner",
            new("Operations", NotificationProvider.Discord, true), "protected-webhook");
        await using (var scope = h.Provider.CreateAsyncScope())
        {
            var store = new NotificationConnectorStore(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>());
            (await store.SaveAsync(original, 0)).Should().BeTrue();
            (await store.GetAsync(18, original.Id)).Should().BeNull();
            (await store.ListAsync(18)).Should().BeEmpty();
        }
        var first = original with { Revision = 2, Configuration = original.Configuration with { Name = "First editor" } };
        var second = original with { Revision = 2, Configuration = original.Configuration with { Name = "Second editor" } };
        async Task<bool> SaveAsync(NotificationConnectorState state, long revision)
        {
            await using var scope = h.Provider.CreateAsyncScope();
            return await new NotificationConnectorStore(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>()).SaveAsync(state, revision);
        }
        var results = await Task.WhenAll(SaveAsync(first, 1), SaveAsync(second, 1));
        results.Count(result => result).Should().Be(1);
        await using var readScope = h.Provider.CreateAsyncScope();
        var reader = new NotificationConnectorStore(readScope.ServiceProvider.GetRequiredService<OrchestratorDbContext>());
        var winner = (await reader.GetAsync(17, original.Id))!;
        winner.Revision.Should().Be(2); winner.Configuration.Name.Should().Be(results[0] ? "First editor" : "Second editor");
        var tombstone = winner with { Revision = 3, DeletedAtUtc = h.Clock.GetUtcNow(), ProtectedWebhookUrl = "",
            Configuration = winner.Configuration with { Enabled = false } };
        (await SaveAsync(tombstone, 2)).Should().BeTrue();
        (await SaveAsync(winner with { Revision = 4 }, 3)).Should().BeFalse();
        (await reader.ListAsync(17)).Should().BeEmpty();
        var deleted = (await reader.GetAsync(17, original.Id))!;
        deleted.Revision.Should().Be(3); deleted.ProtectedWebhookUrl.Should().BeEmpty(); deleted.DeletedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task A_crashed_webhook_send_is_not_replayed_and_previously_unstarted_group_targets_still_execute()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(FlowTestData.GroupGraph());
        var queued = await h.Ingress.EnqueueAsync(h.Event(version)); var first = (await h.Store.ClaimAsync(Guid.NewGuid()))!;
        var target = FlowGraphValidator.ActionTargets(version.Graph).Single(action => action.Kind == FlowActionKind.Discord);
        var draft = new FlowIncidentActionDraft(17, first.RunId, target.Id, target.ConnectorId!.Value, target.ConnectorRevision!.Value,
            first.SourceInstanceId, FlowActionKeys.Create(first, target.Id), first.Event,
            FlowPureEvaluation.Map(version.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.MapIncident).Mapping!, first.Event.Data)) { Kind = target.Kind };
        (await h.Store.GetOrCreateActionAsync(first, draft)).Should().NotBeNull();
        (await h.Store.StartActionAsync(first, target.Id))!.Status.Should().Be(FlowActionStatus.Dispatching);
        await h.Notifications.DispatchAsync(draft); // Provider accepted; sender stops before committing the local receipt.
        h.Clock.Advance(FlowLimits.LeaseDuration + TimeSpan.FromSeconds(1));
        await using var restarted = h.NewProvider();
        (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        var finished = (await h.Definitions.GetRunByIdAsync(17, queued.RunId!.Value))!;
        finished.Run.Status.Should().Be(FlowRunStatus.PartiallySucceeded); finished.Actions.Should().HaveCount(3);
        finished.Actions.Single(action => action.Kind == FlowActionKind.Discord).Status.Should().Be(FlowActionStatus.DeliveryUnknown);
        h.Notifications.Calls[FlowActionKind.Discord].Should().Be(1); h.Notifications.Calls[FlowActionKind.Slack].Should().Be(1); h.Dispatcher.Sends.Should().Be(1);
    }

    [Fact]
    public async Task Flow_optional_guidance_is_ordered_pinned_and_rejects_foreign_or_archived_draft_selections()
    {
        await using var h = await Harness.CreateAsync(postgres);
        var storage = new AiPromptSnapshot(Guid.NewGuid(), 1, "Hypervisor storage", "Read-only storage checks", "Read-only storage guidance.");
        var escalation = new AiPromptSnapshot(Guid.NewGuid(), 2, "Vendor escalation", "Contact the vendor", "Record evidence and contact the vendor.");
        h.Prompts.Items.Add(storage.PromptId, storage); h.Prompts.Items.Add(escalation.PromptId, escalation);
        var graph = FlowTestData.AiGraph();
        graph = graph with { Nodes = graph.Nodes.Select(node => node.Kind == FlowNodeKind.InvestigateWithAi
            ? node with { AiSettings = new() { OptionalPrompts = [new(escalation.PromptId, 2), new(storage.PromptId, 1)] } } : node).ToArray() };
        var version = await h.PublishAsync(graph);
        var settings = version.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.InvestigateWithAi).AiSettings!;
        settings.PinnedPrompts.Should().Equal(escalation, storage);
        settings.PinnedPrompts!.All(x => !x.IsDefault).Should().BeTrue();
        h.Prompts.Items[storage.PromptId] = storage with { Revision = 3, Body = "Newer storage guidance." };
        var loaded = (await h.Definitions.GetVersionAsync(17, version.Id))!;
        loaded.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.InvestigateWithAi).AiSettings!.PinnedPrompts.Should().Equal(escalation, storage);
        var current = (await h.Definitions.GetAsync(17, version.FlowId))!;
        h.Prompts.Archived.Add(storage.PromptId);
        (await h.Definitions.SaveDraftAsync(17, current.Id, new(current.Revision, current.Name, current.Draft), "editor")).Code.Should().Be("ai-prompt-unavailable");
        var foreign = graph with { Nodes = graph.Nodes.Select(node => node.Kind == FlowNodeKind.InvestigateWithAi
            ? node with { AiSettings = new() { OptionalPrompts = [new(Guid.NewGuid(), 1)] } } : node).ToArray() };
        (await h.Definitions.SaveDraftAsync(17, current.Id, new(current.Revision, current.Name, foreign), "editor")).Disposition.Should().Be(FlowWriteDisposition.Invalid);
    }

    [Fact]
    public async Task Ai_checkpoint_and_explicit_committed_turn_result_survive_restart_and_freeze_one_enriched_incident()
    {
        await using var h = await Harness.CreateAsync(postgres); var version = await h.PublishAsync(FlowTestData.AiGraph());
        var queued = await h.Ingress.EnqueueAsync(h.Event(version)); var lease = (await h.Store.ClaimAsync(Guid.NewGuid()))!;
        var runtime = new VeloxFlowRuntimeAdapter(); var investigationId = Guid.NewGuid(); FlowIncidentActionDraft? aiDraft = null;
        var waiting = await runtime.ExecuteAsync(lease, async (draft, ct) =>
        {
            draft.Kind.Should().Be(FlowActionKind.NetclawInvestigation); aiDraft = draft;
            (await h.Store.GetOrCreateActionAsync(lease, draft, ct)).Should().NotBeNull();
            (await h.Store.StartActionAsync(lease, draft.ActionNodeId, ct))!.Status.Should().Be(FlowActionStatus.Dispatching);
            var result = new FlowIncidentActionResult(FlowIncidentActionResultKind.Waiting, "ai-investigation-queued", new(investigationId.ToString("D")))
            { AiResult = new(17, lease.RunId, version.Id, draft.ActionNodeId, investigationId, lease.Event.EventId, FlowAiResultStatus.Queued, h.Clock.GetUtcNow()) };
            (await h.Store.CompleteActionAsync(lease, draft.ActionNodeId, result, ct)).Should().BeTrue(); return result;
        });
        (await h.Store.CompleteRunAsync(lease, waiting)).Should().BeTrue();
        (await h.Definitions.GetRunByIdAsync(17, queued.RunId!.Value))!.Run.Status.Should().Be(FlowRunStatus.WaitingForAi); h.Dispatcher.Sends.Should().Be(0);
        await using (var scope = h.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var row = new AiInvestigationRecord { Id = investigationId, TenantId = 17, RequestId = Guid.NewGuid(), Title = "Flow investigation", CreatedBy = FlowTestData.Authority.PrincipalId,
                SourceActionKey = aiDraft!.IdempotencyKey, FlowRunId = lease.RunId, ActiveMessageId = lease.Event.EventId, Automated = true, State = InvestigationState.Idle, LastActivityUtc = h.Clock.GetUtcNow() };
            db.Add(row); InvestigationStore.Append(db, row, "operator", "Investigate", row.CreatedBy, lease.Event.EventId);
            await db.SaveChangesAsync();
            // Idle without a committed terminal record cannot release this continuation.
            (await db.Set<AiInvestigationTurnResultRecord>().AnyAsync()).Should().BeFalse();
            InvestigationStore.Append(db, row, "assistant", "Storage evidence identifies a full volume.");
            await InvestigationStore.StageTurnResultAsync(db, row, FlowAiResultStatus.Completed, h.Clock.GetUtcNow(), default);
            await db.SaveChangesAsync();
            // Duplicate completion and a later manual turn preserve the exact first automated result.
            await InvestigationStore.StageTurnResultAsync(db, row, FlowAiResultStatus.Completed, h.Clock.GetUtcNow().AddMinutes(1), default);
            row.ActiveMessageId = Guid.NewGuid(); row.Automated = false;
            InvestigationStore.Append(db, row, "assistant", "Later manual findings must not replace the flow result.");
            await InvestigationStore.StageTurnResultAsync(db, row, FlowAiResultStatus.Completed, h.Clock.GetUtcNow().AddMinutes(2), default);
            await db.SaveChangesAsync(); (await db.Set<AiInvestigationTurnResultRecord>().CountAsync()).Should().Be(1);
        }
        h.Clock.Advance(TimeSpan.FromSeconds(5)); await using var restarted = h.NewProvider();
        var store = restarted.GetRequiredService<IFlowExecutionStore>(); var resumed = (await store.ClaimAsync(Guid.NewGuid()))!;
        resumed.Continuation!.ResumeNodeId.Should().Be(aiDraft!.ActionNodeId); resumed.Attempts.Should().Be(lease.Attempts);
        FlowIncidentActionRequest? payload = null;
        var completed = await runtime.ExecuteAsync(resumed, async (draft, ct) =>
        {
            var action = (await store.GetOrCreateActionAsync(resumed, draft, ct))!;
            if (draft.Kind == FlowActionKind.NetclawInvestigation)
            {
                action.Status.Should().Be(FlowActionStatus.WaitingForAi);
                await using var scope = restarted.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                var committed = await db.Set<AiInvestigationTurnResultRecord>().SingleAsync(x => x.TenantId == 17 && x.InvestigationId == investigationId && x.MessageId == resumed.Event.EventId, ct);
                var findings = JsonSerializer.Deserialize<FlowAiResultDto>(committed.ResultJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                var result = new FlowIncidentActionResult(FlowIncidentActionResultKind.Succeeded, "ai-investigation-completed", new(investigationId.ToString("D"))) { AiResult = findings };
                (await store.CompleteActionAsync(resumed, draft.ActionNodeId, result, ct)).Should().BeTrue(); return result;
            }
            draft.Fields.Description.Should().Contain("Storage evidence identifies a full volume.").And.NotContain("Later manual findings").And.Contain("Value: 90");
            payload = FlowTestData.Prepared(draft with { ConnectorRevision = action.AdmittedConnectorRevision!.Value }, true); (await store.SavePreparedActionAsync(resumed, draft.ActionNodeId, payload, ct)).Should().BeTrue();
            (await store.StartActionAsync(resumed, draft.ActionNodeId, ct))!.Request.Should().BeEquivalentTo(payload);
            var receipt = await h.Dispatcher.DispatchAsync(payload, ct); (await store.CompleteActionAsync(resumed, draft.ActionNodeId, receipt, ct)).Should().BeTrue(); return receipt;
        });
        // Crash after both action receipts but before the run continuation is acknowledged.
        h.Clock.Advance(FlowLimits.LeaseDuration + TimeSpan.FromSeconds(1));
        (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeTrue();
        var finished = (await h.Definitions.GetRunByIdAsync(17, queued.RunId.Value))!;
        finished.Run.Status.Should().Be(FlowRunStatus.Succeeded); h.Dispatcher.Sends.Should().Be(1);
        var incident = finished.Actions.Single(x => x.Kind == FlowActionKind.RatelDeskIncident);
        incident.IdempotencyKey.Should().Be(payload!.IdempotencyKey); incident.Attempts.Should().Be(1);
        (await h.Ingress.EnqueueAsync(lease.Event)).Disposition.Should().Be(FlowIngressDisposition.Duplicate);
        (await restarted.GetRequiredService<FlowRunProcessor>().ProcessOneAsync()).Should().BeFalse();
    }

    private static async Task<FlowIncidentActionRequest> AdmitRequestAsync(IFlowExecutionStore store, FlowRunLease lease,
        FlowIncidentActionDraft draft, bool safeReplay = false)
    {
        var admitted = (await store.GetOrCreateActionAsync(lease, draft))!;
        return FlowTestData.Prepared(draft with { ConnectorRevision = admitted.AdmittedConnectorRevision!.Value }, safeReplay);
    }

    private static FlowIncidentActionDraft Draft(FlowRunLease lease)
    {
        var node = lease.Version.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident);
        var mapping = lease.Version.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.MapIncident).Mapping!;
        return new(lease.Event.TenantId, lease.RunId, node.Id, node.ConnectorId!.Value, node.ConnectorRevision.GetValueOrDefault(), lease.SourceInstanceId,
            FlowActionKeys.Create(lease, node.Id), lease.Event, FlowPureEvaluation.Map(mapping, lease.Event.Data));
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = CurrentUtc();
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
        public void CaptureSystemTime() => _now = CurrentUtc();
        // Retain the existing seven-tick sub-microsecond precision probe on current UTC.
        private static DateTimeOffset CurrentUtc() => new(DateTimeOffset.UtcNow.UtcTicks / 10 * 10 + 7, TimeSpan.Zero);
    }
    private sealed class Authority : IFlowExecutionAuthorityVerifier
    {
        public bool Allowed { get; set; } = true;
        public Task<bool> AuthorizeAsync(int tenantId, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default) => Task.FromResult(Allowed);
    }
    private sealed class Guard : IFlowDispatchGuard, IFlowTransactionAdmission
    {
        public bool Allowed { get; set; } = true;
        public Task<FlowDispatchDecision> CanDispatchAsync(FlowEventEnvelope input, CancellationToken cancellationToken = default) => Task.FromResult(new FlowDispatchDecision(Allowed, Allowed ? "allowed" : "occurrence-suppressed"));
        // This pure Flow harness has no Monitoring rows; its existing explicit
        // synthetic Guard supplies the transaction seam, never the production default.
        Task<FlowDispatchDecision> IFlowTransactionAdmission.CanStartActionAsync(OrchestratorDbContext db, FlowRunLease lease,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return db.Database.IsNpgsql() && db.Database.CurrentTransaction is not null
                ? CanDispatchAsync(lease.Event, cancellationToken)
                : Task.FromResult(new FlowDispatchDecision(false, "fixture-transaction-unavailable"));
        }
    }
    private sealed class Catalog : IFlowConnectorCatalog
    {
        public bool Available { get; set; } = true;
        public long Revision { get; set; } = 1;
        public Task<FlowConnectorReferenceDto?> GetAsync(int tenantId, Guid id, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default) => Task.FromResult<FlowConnectorReferenceDto?>(
            id == FlowTestData.ConnectorId ? new(id, tenantId, "Deterministic fixture", true, Available, Available ? null : "receiver-idempotency-unverified", Revision) :
            id == FlowTestData.DiscordConnectorId ? new(id, tenantId, "Discord operations", true, Available, Revision: Revision) { Kind = FlowActionKind.Discord } :
            id == FlowTestData.SlackConnectorId ? new(id, tenantId, "Slack operations", true, Available, Revision: Revision) { Kind = FlowActionKind.Slack } :
            id == FlowTestData.AiConnectorId ? new(id, tenantId, "Netclaw investigation", true, Available, Revision: Revision) { Kind = FlowActionKind.NetclawInvestigation } : null);
        public async Task<IReadOnlyList<FlowConnectorReferenceDto>> ListAsync(int tenantId, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default) => [(await GetAsync(tenantId, FlowTestData.ConnectorId, authority, cancellationToken))!];
    }
    private sealed class Dispatcher : IFlowIncidentActionDispatcher
    {
        public int Sends { get; private set; }
        public int Preparations { get; private set; }
        public Func<Task>? BeforePrepare { get; set; }
        public Action? AfterSend { get; set; }
        public FlowIncidentActionResult? Returns { get; set; }
        public async Task<FlowIncidentPreparationResult> PrepareAsync(FlowIncidentActionDraft draft, CancellationToken cancellationToken = default)
        { Preparations++; if (BeforePrepare is not null) await BeforePrepare(); return new(FlowIncidentPreparationStatus.Ready, FlowTestData.Prepared(draft)); }
        public Task<FlowIncidentActionResult> DispatchAsync(FlowIncidentActionRequest action, CancellationToken cancellationToken = default)
        { Sends++; AfterSend?.Invoke(); return Task.FromResult(Returns ?? new FlowIncidentActionResult(FlowIncidentActionResultKind.Succeeded, "incident-created", new("fixture-incident", "fixture-tracking"))); }
    }
    private sealed class NotificationDispatcher : IFlowNotificationActionDispatcher
    {
        public System.Collections.Concurrent.ConcurrentDictionary<FlowActionKind, int> Calls { get; } = new();
        public bool DiscordRetryOnce { get; set; }
        public TimeSpan DiscordRetryAfter { get; set; }
        public bool SlackUnknown { get; set; }
        public bool SlackRetryOnce { get; set; }
        public Task<FlowIncidentActionResult> DispatchAsync(FlowIncidentActionDraft draft, CancellationToken cancellationToken = default)
        {
            var count = Calls.AddOrUpdate(draft.Kind, 1, (_, value) => value + 1);
            return Task.FromResult(draft.Kind == FlowActionKind.Discord && DiscordRetryOnce && count == 1
                ? new FlowIncidentActionResult(FlowIncidentActionResultKind.RetryableSafe, "rate-limited", RetryAfter: DiscordRetryAfter)
                : draft.Kind == FlowActionKind.Slack && SlackUnknown ? new(FlowIncidentActionResultKind.DeliveryUnknown, "response-lost")
                : draft.Kind == FlowActionKind.Slack && SlackRetryOnce && count == 1 ? new(FlowIncidentActionResultKind.RetryableSafe, "rate-limited", RetryAfter: TimeSpan.FromSeconds(30))
                : new(FlowIncidentActionResultKind.Succeeded, "notification-accepted", new("provider-accepted")));
        }
    }
    private sealed class PromptLibrary : IPromptLibraryService
    {
        public Dictionary<Guid, AiPromptSnapshot> Items { get; } = [];
        public HashSet<Guid> Archived { get; } = [];
        public Task<AiPromptSnapshot?> ResolveDefaultAsync(int tenantId, CancellationToken ct = default) => Task.FromResult<AiPromptSnapshot?>(null);
        public Task<AiPromptSnapshot> ResolveAsync(int tenantId, AiPromptReference reference, bool allowArchived = false, CancellationToken ct = default)
        {
            if (tenantId != 17 || !Items.TryGetValue(reference.PromptId, out var snapshot) || snapshot.Revision != reference.Revision || !allowArchived && Archived.Contains(reference.PromptId))
                throw new KeyNotFoundException("Prompt unavailable.");
            return Task.FromResult(snapshot);
        }
    }
    private sealed class Harness : IAsyncDisposable
    {
        public required string Connection { get; init; }
        public Clock Clock { get; } = new(); public Authority Authority { get; } = new(); public Guard Guard { get; } = new();
        public Catalog Catalog { get; } = new(); public Dispatcher Dispatcher { get; } = new();
        public NotificationDispatcher Notifications { get; } = new();
        public PromptLibrary Prompts { get; } = new();
        public ServiceProvider Provider { get; private set; } = null!;
        public IFlowDefinitionService Definitions => Provider.GetRequiredService<IFlowDefinitionService>();
        public IFlowEventIngress Ingress => Provider.GetRequiredService<IFlowEventIngress>();
        public IFlowExecutionStore Store => Provider.GetRequiredService<IFlowExecutionStore>();
        public static async Task<Harness> CreateAsync(PostgreSqlPersistenceFixture fixture)
        {
            var h = new Harness { Connection = await fixture.CreateDatabaseAsync() }; h.Provider = h.NewProvider();
            await using var scope = h.Provider.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.Database.MigrateAsync();
            db.Tenants.AddRange(new Tenant { Id = 17, Name = "Flows fixture" }, new Tenant { Id = 18, Name = "Foreign tenant" });
            db.RatelDeskConnectors.Add(new() { TenantId = 17, Id = FlowTestData.ConnectorId, Revision = 1,
                RowVersion = 1, OwnerPrincipalId = FlowTestData.Authority.PrincipalId, ConfigurationJson = "{}" });
            await db.SaveChangesAsync();
            h.Clock.CaptureSystemTime();
            return h;
        }
        public ServiceProvider NewProvider(DbCommandInterceptor? interceptor = null)
        {
            var services = new ServiceCollection(); services.AddLogging(); services.AddDbContext<OrchestratorDbContext>(options => { options.UseNpgsql(Connection); if (interceptor is not null) options.AddInterceptors(interceptor); });
            services.AddSingleton<TimeProvider>(Clock); services.AddNetRatelFlows();
            services.AddSingleton<IFlowExecutionAuthorityVerifier>(Authority); services.AddSingleton<IFlowDispatchGuard>(Guard);
            services.AddSingleton<IFlowTransactionAdmission>(Guard);
            services.AddSingleton<IFlowConnectorCatalog>(Catalog); services.AddSingleton<IFlowIncidentActionDispatcher>(Dispatcher);
            services.AddSingleton<IFlowNotificationActionDispatcher>(Notifications);
            services.AddSingleton<IPromptLibraryService>(Prompts);
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }
        public async Task<FlowVersionDto> PublishAsync(FlowGraphDto? graph = null)
        {
            var created = (await Definitions.CreateAsync(17, new("CPU incident flow"), "editor")).Definition!;
            var saved = (await Definitions.SaveDraftAsync(17, created.Id, new(created.Revision, created.Name, graph ?? FlowTestData.Graph()), "editor")).Definition!;
            var published = await Definitions.PublishAsync(17, saved.Id, new(saved.Revision), FlowTestData.Authority);
            published.Disposition.Should().Be(FlowWriteDisposition.Stored); return published.Version!;
        }
        public FlowEventEnvelope Event(FlowVersionDto version) => new(17, Guid.NewGuid(), Guid.NewGuid(), version.Id, Clock.GetUtcNow(), FlowTestData.EventData("fixture-client", 90), FlowTestData.Authority);
        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }
}
