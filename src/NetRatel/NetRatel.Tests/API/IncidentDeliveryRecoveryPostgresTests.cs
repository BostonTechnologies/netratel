using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NetRatel.API.Bootstrap;
using NetRatel.API.Services.IncidentDeliveries;
using NetRatel.Application.Flows;
using NetRatel.Application.RatelDesk;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.API;

[Collection(FlowPostgreSqlPersistenceCollection.Name)]
public sealed class IncidentDeliveryRecoveryPostgresTests(PostgreSqlPersistenceFixture postgres)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int Tenant = 71;
    private static readonly ClaimsPrincipal Operator = new(new ClaimsIdentity(
        [new("netratel_principal_id", "operator-1")], "fixture"));
    private static readonly ClaimsPrincipal Reader = new(new ClaimsIdentity(
        [new("netratel_principal_id", "reader-1")], "fixture"));

    [Fact]
    public async Task A_terminal_run_stops_automatic_delivery_without_inventing_a_receiver_outcome()
    {
        var connection = await postgres.CreateOrchestratorDatabaseAsync();
        await using var replica = Services(connection, new Receiver());
        await using var scope = replica.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var queries = scope.ServiceProvider.GetRequiredService<IncidentDeliveryQueries>();
        var recovery = scope.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>();
        foreach (var status in new[] { FlowActionStatus.Pending, FlowActionStatus.RetryWaiting, FlowActionStatus.Dispatching })
        {
            var item = await SeedAsync(db, Tenant, status, FlowRunStatus.DeliveryUnknown, "waiting");
            var run = await db.FlowRuns.SingleAsync(r => r.Id == item.Id.RunId);
            run.Code = "execution-budget-exhausted-unknown";
            await db.SaveChangesAsync();
            var detail = await queries.DetailAsync(Tenant, item.Id, Operator, default);
            Assert.Equal(status, detail!.Delivery.DeliveryStatus);
            Assert.Equal(run.Code, detail.Delivery.TerminalParentReason);
            Assert.False(detail.Delivery.DeliveryUncertain);
            var request = new IncidentDeliveryResolutionRequest(Guid.NewGuid(), IncidentDeliveryDecision.Discard,
                "Review retained action", [new(item.Id)]);
            var preview = Assert.Single((await recovery.ReviewAsync(Tenant, Operator, request, false, default))!);
            Assert.Equal("delivery-parent-terminal", preview.Code);
            Assert.False(preview.Eligible);
            Assert.Null(preview.PreviewToken);
        }
        var health = await queries.HealthAsync(Tenant, Operator, default);
        Assert.Equal(0, health!.PendingActions);
        Assert.Equal(0, health.AutomaticRetry);
        foreach (var filter in new[] { IncidentDeliveryFilter.Pending, IncidentDeliveryFilter.AutomaticRetry, IncidentDeliveryFilter.All })
        {
            var page = await queries.ListAsync(Tenant, Operator, filter, null, null, 0, 20, false, default);
            Assert.Equal(filter == IncidentDeliveryFilter.All ? 3 : 0, page!.Total);
        }
    }

    [Fact]
    public async Task Worklist_counts_partial_runs_and_bulk_discard_is_idempotent_across_replicas()
    {
        var connection = await postgres.CreateOrchestratorDatabaseAsync();
        var fixture = new Receiver();
        await using var firstReplica = Services(connection, fixture);
        await using var secondReplica = Services(connection, fixture);
        await using var first = firstReplica.CreateAsyncScope();
        await using var second = secondReplica.CreateAsyncScope();
        var db = first.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var failed = await SeedAsync(db, Tenant, FlowActionStatus.Failed, FlowRunStatus.PartiallySucceeded, "connector-disabled");
        var unknown = await SeedAsync(db, Tenant, FlowActionStatus.DeliveryUnknown, FlowRunStatus.DeliveryUnknown, "receiver-commit-unconfirmed");
        _ = await SeedAsync(db, Tenant, FlowActionStatus.RetryWaiting, FlowRunStatus.RetryWaiting, "receiver-rate-limited");
        var foreign = await SeedAsync(db, Tenant + 1, FlowActionStatus.Failed, FlowRunStatus.Failed, "connector-disabled");

        var queries = first.ServiceProvider.GetRequiredService<IncidentDeliveryQueries>();
        Assert.Equal(new IncidentDeliveryCountsDto(2, 1, 1), await queries.CountAsync(Tenant, Operator, default));
        Assert.Null(await queries.CountAsync(Tenant + 1, Operator, default));
        var health = await queries.HealthAsync(Tenant, Operator, default);
        Assert.NotNull(health);
        Assert.Equal(2, health.Outstanding);
        Assert.Equal(1, health.AutomaticRetry);
        Assert.Equal(1, health.Uncertain);
        Assert.Equal(1, health.PendingActions);
        Assert.NotNull(health.OldestPendingAtUtc);
        Assert.Null(await queries.HealthAsync(Tenant + 1, Operator, default));
        await using var managedHealth = await ManagedOperationAdmissionTests.Scenario.CreateAsync("netratel_flows", "incident_delivery_health",
            Tenant, services => services.AddSingleton(queries), principalId: "operator-1");
        var healthRequest = JsonSerializer.SerializeToElement(new { tenantId = Tenant });
        var readHealth = Assert.IsType<IncidentDeliveryHealthDto>(((IValueHttpResult)await managedHealth.InvokeAsync(healthRequest, false)).Value);
        Assert.Equal(health.Outstanding, readHealth.Outstanding);
        Assert.Equal(health.PendingActions, readHealth.PendingActions);

        await using var managedImpact = await ManagedOperationAdmissionTests.Scenario.CreateAsync("netratel_flows", "connector_impact",
            Tenant, services => services.AddSingleton(queries), principalId: "operator-1");
        var impactRequest = JsonSerializer.SerializeToElement(new { tenantId = Tenant, connectorId = failed.Draft.ConnectorId });
        var impact = Assert.IsType<IncidentConnectorImpactDto>(((IValueHttpResult)await managedImpact.InvokeAsync(impactRequest, false)).Value);
        Assert.Equal(failed.Draft.ConnectorId, impact.ConnectorId);
        Assert.Equal(2, impact.ConnectorRevision);
        Assert.Equal(1, impact.PendingActions);
        Assert.Equal(1, impact.UncertainActions);
        var page = await queries.ListAsync(Tenant, Operator, IncidentDeliveryFilter.Outstanding, "Disk warning", null, 0, 20, false, default);
        Assert.NotNull(page);
        Assert.Equal(2, page.Total);
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, row => Assert.Equal(2, row.FlowVersion));
        Assert.Contains(page.Items, row => row.Id == failed.Id && row.FailureCode == "connector-disabled" && row.CurrentRevision == 2);

        var serviceA = first.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>();
        var serviceB = second.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>();
        var review = new IncidentDeliveryResolutionRequest(Guid.NewGuid(), IncidentDeliveryDecision.Discard, "Retired integration",
            [new(failed.Id), new(unknown.Id), new(foreign.Id)]);
        Assert.Null(await serviceA.ReviewAsync(Tenant, Reader, review, false, default));
        var preview = await serviceA.ReviewAsync(Tenant, Operator, review, false, default);
        Assert.NotNull(preview);
        Assert.False(preview[2].Eligible);
        Assert.Equal("delivery-not-found", preview[2].Code);
        var request = WithPreview(review, preview);
        var applied = await Task.WhenAll(serviceA.ReviewAsync(Tenant, Operator, request, true, default),
            serviceB.ReviewAsync(Tenant, Operator, request, true, default));
        Assert.All(applied, result =>
        {
            Assert.NotNull(result);
            Assert.Equal(IncidentDeliveryResolution.Discarded, result[0].Resolution);
            Assert.Equal("delivery-discarded-unknown", result[1].Code);
            Assert.False(result[2].Eligible);
        });
        Assert.Equal(2, await db.Set<IncidentDeliveryResolutionRecord>().CountAsync());
        Assert.Equal(new IncidentDeliveryCountsDto(0, 0, 1), await queries.CountAsync(Tenant, Operator, default));
        var detail = await queries.DetailAsync(Tenant, unknown.Id, Operator, default);
        Assert.NotNull(detail);
        Assert.True(detail.Delivery.DeliveryUncertain);
        Assert.Equal(FlowActionStatus.DeliveryUnknown, detail.Delivery.DeliveryStatus);
        Assert.Equal("Retired integration", Assert.Single(detail.Audit).Reason);
    }

    [Fact]
    public async Task Execution_deliveries_can_be_discarded_individually_and_in_a_batch_after_ingress()
    {
        var connection = await postgres.CreateOrchestratorDatabaseAsync();
        var receiver = new Receiver();
        var clock = new ReviewClock();
        await using var provider = Services(connection, receiver, clock);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var ingress = scope.ServiceProvider.GetRequiredService<FlowPersistenceService>();
        var items = await SeedExecutionFailuresAsync(db, ingress);
        var recovery = scope.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>();
        var queries = scope.ServiceProvider.GetRequiredService<IncidentDeliveryQueries>();
        Assert.Equal(items.Length, (await queries.CountAsync(Tenant, Operator, default))!.Outstanding);

        var single = new IncidentDeliveryResolutionRequest(Guid.NewGuid(), IncidentDeliveryDecision.Discard,
            "Retired job delivery", [new(items[0])]);
        var bulk = new IncidentDeliveryResolutionRequest(Guid.NewGuid(), IncidentDeliveryDecision.Discard,
            "Retired execution deliveries", items.Skip(1).Select(id => new IncidentDeliverySelection(id)).ToArray());
        var noSourceAccess = new ClaimsPrincipal(new ClaimsIdentity(
            [new("netratel_principal_id", "monitoring-operator")], "fixture"));
        Assert.Equal("delivery-not-found",
            Assert.Single((await recovery.ReviewAsync(Tenant, noSourceAccess, single, false, default))!).Code);
        var retry = new IncidentDeliveryResolutionRequest(Guid.NewGuid(), IncidentDeliveryDecision.Retry,
            "Review a replacement connector", [new(items[0], new(receiver.Replacement.Id, receiver.Replacement.Revision))]);
        var ready = Assert.Single((await recovery.ReviewAsync(Tenant, Operator, retry, false, default))!);
        Assert.True(ready.Eligible, ready.Code);
        var created = await db.FlowRuns.Where(row => row.Id == items[0].RunId).Select(row => row.CreatedAtUtc).SingleAsync();
        clock.UtcNow = created + FlowLimits.MaximumRetryAge + TimeSpan.FromMinutes(1);
        var expired = Assert.Single((await recovery.ReviewAsync(Tenant, Operator, retry, false, default))!);
        Assert.Equal("delivery-resend-window-expired", expired.Code);
        Assert.Equal(0, expired.AttemptCount);
        Assert.NotNull(expired.ResendUntilUtc);
        Assert.False(expired.Eligible);
        Assert.Null(expired.PreviewToken);

        foreach (var review in new[] { single, bulk })
        {
            var preview = (await recovery.ReviewAsync(Tenant, Operator, review, false, default))!;
            Assert.All(preview, item =>
            {
                Assert.True(item.Eligible, item.Code);
                Assert.NotNull(item.PreviewToken);
            });
            var outcomes = (await recovery.ReviewAsync(Tenant, Operator, WithPreview(review, preview), true, default))!;
            Assert.Equal(review.Items.Count, outcomes.Count);
            Assert.All(outcomes, item => Assert.Equal(IncidentDeliveryResolution.Discarded, item.Resolution));
            foreach (var outcome in outcomes)
            {
                var detail = (await queries.DetailAsync(Tenant, outcome.Id, Operator, default))!;
                Assert.Equal("receiver-preparation-invalid", detail.Delivery.FailureCode);
                Assert.Equal(FlowActionStatus.Failed, detail.Delivery.DeliveryStatus);
                Assert.Equal(0, detail.Delivery.AttemptCount);
                var audit = Assert.Single(detail.Audit);
                Assert.Equal("operator-1", audit.Actor);
                Assert.Equal(review.Reason, audit.Reason);
                Assert.Equal("delivery-discarded", audit.Code);
            }
        }

        Assert.Equal(0, (await queries.CountAsync(Tenant, Operator, default))!.Outstanding);
        Assert.Empty(receiver.Creates);
        Assert.Equal(0, receiver.ReceiptReads);
        Assert.Equal(0, receiver.PreparationReads);
    }

    [Fact]
    public async Task Expired_first_delivery_requires_separate_review_and_keeps_the_original_action()
    {
        var receiver = new Receiver(holdCreate: false, readyOriginal: true);
        var clock = new ReviewClock();
        await using var provider = Services(await postgres.CreateOrchestratorDatabaseAsync(), receiver, clock);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var failed = await SeedAsync(db, Tenant, FlowActionStatus.Failed, FlowRunStatus.Failed,
            "connector-revision-unavailable", new("operator-1"));
        var uncertain = await SeedAsync(db, Tenant, FlowActionStatus.DeliveryUnknown, FlowRunStatus.DeliveryUnknown, "receiver-commit-unconfirmed");
        // Database initialization can take longer than the one-minute margin on a cold runner.
        var created = await db.FlowRuns.Where(row => row.Id == failed.Id.RunId).Select(row => row.CreatedAtUtc).SingleAsync();
        clock.UtcNow = created + FlowLimits.MaximumRetryAge + TimeSpan.FromMinutes(1);
        var recovery = scope.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>();
        var pin = new IncidentDeliveryConnectorPin(failed.Draft.ConnectorId, 4);
        var retry = new IncidentDeliveryResolutionRequest(Guid.NewGuid(), IncidentDeliveryDecision.Retry,
            "Review the original connection", [new(failed.Id, pin)]);
        var expired = Assert.Single((await recovery.ReviewAsync(Tenant, Operator, retry, false, default))!);
        Assert.Equal("late-first-delivery-available", expired.Code);
        Assert.False(expired.Eligible);
        Assert.Equal(0, expired.AttemptCount);
        Assert.True(expired.ResendUntilUtc < clock.UtcNow);

        var late = retry with { Decision = IncidentDeliveryDecision.LateFirstDelivery, OperationId = Guid.NewGuid(),
            Items = [new(failed.Id, pin), new(uncertain.Id, pin)] };
        var reviewed = (await recovery.ReviewAsync(Tenant, Operator, late, false, default))!;
        Assert.True(reviewed[0].Eligible, reviewed[0].Code);
        Assert.False(reviewed[1].Eligible);
        Assert.Empty(receiver.Creates);
        var confirmed = WithPreview(late, reviewed);
        var outcomes = (await recovery.ReviewAsync(Tenant, Operator, confirmed, true, default))!;
        Assert.Equal(IncidentDeliveryResolution.Queued, outcomes[0].Resolution);
        Assert.Null(outcomes[1].Resolution);

        var claim = (await recovery.ClaimAsync(default))!.Value;
        await recovery.ExecuteAsync(claim.Id, claim.Token, default);
        Assert.Null(await recovery.ClaimAsync(default));
        Assert.Single(receiver.Creates);
        var detail = await scope.ServiceProvider.GetRequiredService<IncidentDeliveryQueries>().DetailAsync(Tenant, failed.Id, Operator, default);
        Assert.Equal("INC-0001", detail!.Delivery.Receipt?.TrackingId);
        var audit = Assert.Single(detail.Audit);
        Assert.Equal(IncidentDeliveryDecision.LateFirstDelivery, audit.Decision);
        Assert.Equal(1, audit.PostAttempts);
        Assert.Equal(0, (await db.FlowActions.AsNoTracking().SingleAsync(row => row.RunId == failed.Id.RunId)).Attempts);
        var repeat = (await recovery.ReviewAsync(Tenant, Operator, confirmed, true, default))!;
        Assert.Equal(IncidentDeliveryResolution.Recovered, repeat[0].Resolution);
        Assert.Single(receiver.Creates);
    }

    [Fact]
    public async Task A_replacement_binding_recovers_only_the_failed_action_and_reconciles_a_lost_response_after_restart()
    {
        var connection = await postgres.CreateOrchestratorDatabaseAsync();
        var receiver = new Receiver();
        await using var firstReplica = Services(connection, receiver);
        await using var restarted = Services(connection, receiver);
        await using var first = firstReplica.CreateAsyncScope();
        await using var second = restarted.CreateAsyncScope();
        var db = first.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var failure = await SeedAsync(db, Tenant, FlowActionStatus.Failed, FlowRunStatus.PartiallySucceeded, "connector-disabled");
        db.FlowActions.Add(new()
        {
            TenantId = Tenant, RunId = failure.Id.RunId, NodeId = Guid.NewGuid(), IdempotencyKey = Guid.NewGuid().ToString("N"),
            Status = FlowActionStatus.Succeeded, DraftJson = JsonSerializer.Serialize(failure.Draft with { Kind = FlowActionKind.Slack }, Json),
            Attempts = 1
        });
        await db.SaveChangesAsync();
        var service = first.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>();
        var proposed = new IncidentDeliveryResolutionRequest(Guid.NewGuid(), IncidentDeliveryDecision.Retry, "Reviewed replacement",
            [new(failure.Id, new(receiver.Replacement.Id, receiver.Replacement.Revision))]);
        var preview = await service.ReviewAsync(Tenant, Operator, proposed, false, default);
        var eligible = Assert.Single(preview!);
        Assert.True(eligible.Eligible, eligible.Code);
        Assert.Equal(1, eligible.Original!.Connector.Revision);
        Assert.Equal(receiver.Replacement.Id, eligible.Corrected!.Connector.Id);
        var applied = Assert.Single((await service.ReviewAsync(Tenant, Operator, WithPreview(proposed, preview!), true, default))!);
        Assert.Equal(IncidentDeliveryResolution.Queued, applied.Resolution);
        var discard = proposed with { OperationId = Guid.NewGuid(), Decision = IncidentDeliveryDecision.Discard, Items = [new(failure.Id)] };
        var conflict = Assert.Single((await second.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>()
            .ReviewAsync(Tenant, Operator, discard, false, default))!);
        Assert.Equal("delivery-active", conflict.Code);

        var worker = Assert.Single(firstReplica.GetServices<IHostedService>().OfType<IncidentDeliveryRecoveryWorker>());
        await worker.StartAsync(default);
        try
        {
            await receiver.Created.Task.WaitAsync(TimeSpan.FromSeconds(45));
        }
        finally
        {
            await worker.StopAsync(default);
        }

        // Simulate lease expiry at restart after the receiver committed and the response was lost.
        var journal = db.Set<IncidentDeliveryResolutionRecord>();
        var interrupted = await journal.AsNoTracking().SingleAsync();
        Assert.Equal(IncidentDeliveryResolution.Processing, interrupted.Resolution);
        Assert.True(interrupted.MayHaveCommitted);
        Assert.Equal(1, interrupted.PostAttempts);
        await journal.ExecuteUpdateAsync(update => update.SetProperty(entry => entry.LeaseExpiresAtUtc, DateTimeOffset.UtcNow.AddSeconds(-1)));

        var newWorker = Assert.Single(restarted.GetServices<IHostedService>().OfType<IncidentDeliveryRecoveryWorker>());
        await newWorker.StartAsync(default);
        try
        {
            using var until = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var pulse = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (!await journal.AnyAsync(entry => entry.Resolution == IncidentDeliveryResolution.Recovered, until.Token))
                await pulse.WaitForNextTickAsync(until.Token);
        }
        finally { await newWorker.StopAsync(default); }

        Assert.Single(receiver.Creates);
        Assert.Equal(1, receiver.ReceiptReads);
        var action = await db.FlowActions.AsNoTracking().SingleAsync(row => row.RunId == failure.Id.RunId && row.NodeId == failure.Id.ActionId);
        Assert.Equal(FlowActionStatus.Failed, action.Status);
        Assert.Equal("connector-disabled", action.Code);
        Assert.Equal(0, action.Attempts);
        var detail = await second.ServiceProvider.GetRequiredService<IncidentDeliveryQueries>().DetailAsync(Tenant, failure.Id, Operator, default);
        Assert.NotNull(detail);
        Assert.Equal("INC-0001", detail.Delivery.Receipt?.TrackingId);
        Assert.Equal(IncidentDeliveryResolution.Recovered, detail.Delivery.Resolution);
    }

    [Fact]
    public async Task Bulk_retry_recovers_eligible_actions_and_leaves_an_unavailable_selection_untouched()
    {
        var connection = await postgres.CreateOrchestratorDatabaseAsync();
        var receiver = new Receiver(holdCreate: false);
        await using var replica = Services(connection, receiver);
        await using var scope = replica.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var first = await SeedAsync(db, Tenant, FlowActionStatus.Failed, FlowRunStatus.Failed, "connector-disabled");
        var second = await SeedAsync(db, Tenant, FlowActionStatus.Failed, FlowRunStatus.PartiallySucceeded, "connector-disabled");
        var foreign = await SeedAsync(db, Tenant + 1, FlowActionStatus.Failed, FlowRunStatus.Failed, "connector-disabled");
        var pin = new IncidentDeliveryConnectorPin(receiver.Replacement.Id, receiver.Replacement.Revision);
        var request = new IncidentDeliveryResolutionRequest(Guid.NewGuid(), IncidentDeliveryDecision.Retry, "Reviewed paired mapping",
            [new(first.Id, pin), new(second.Id, pin), new(foreign.Id, pin)]);
        var recovery = scope.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>();
        var preview = (await recovery.ReviewAsync(Tenant, Operator, request, false, default))!;
        var confirmed = (await recovery.ReviewAsync(Tenant, Operator, WithPreview(request, preview), true, default))!;
        Assert.Equal(IncidentDeliveryResolution.Queued, confirmed[0].Resolution);
        Assert.Equal(IncidentDeliveryResolution.Queued, confirmed[1].Resolution);
        Assert.Equal("delivery-not-found", confirmed[2].Code);
        var worker = Assert.Single(replica.GetServices<IHostedService>().OfType<IncidentDeliveryRecoveryWorker>());
        await worker.StartAsync(default);
        try
        {
            using var until = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var pulse = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (await db.Set<IncidentDeliveryResolutionRecord>().CountAsync(row =>
                       row.Resolution == IncidentDeliveryResolution.Recovered, until.Token) < 2)
                await pulse.WaitForNextTickAsync(until.Token);
        }
        finally { await worker.StopAsync(default); }

        Assert.Equal(2, receiver.Creates.Count);
        Assert.Equal(2, receiver.Creates.Distinct().Count());
        Assert.Equal(0, receiver.ReceiptReads);
        var queries = scope.ServiceProvider.GetRequiredService<IncidentDeliveryQueries>();
        Assert.Equal(new IncidentDeliveryCountsDto(0, 0, 0), await queries.CountAsync(Tenant, Operator, default));
        var history = await queries.ListAsync(Tenant, Operator, IncidentDeliveryFilter.Recovered, null, null, 0, 20, false, default);
        Assert.Equal(2, history!.Total);
        Assert.All(history.Items, row => Assert.Equal(FlowActionStatus.Failed, row.DeliveryStatus));
    }

    private static IncidentDeliveryResolutionRequest WithPreview(IncidentDeliveryResolutionRequest request,
        IReadOnlyList<IncidentDeliveryItemOutcome> preview) => request with
    {
        Items = request.Items.Select((item, index) => item with { PreviewToken = preview[index].PreviewToken }).ToArray()
    };

    private static ServiceProvider Services(string connection, Receiver receiver, TimeProvider? clock = null)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(clock ?? TimeProvider.System)
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection))
            .AddSingleton<FlowPersistenceService>().AddScoped<IEffectiveAccessService, Access>()
            .AddScoped<IFlowExecutionAuthorityVerifier, Access>().AddScoped<FlowExecutionEventAdmission>();
        services.AddRatelDeskConnector().AddRatelDeskReceiverAdapter(new ConfigurationBuilder().Build());
        services.AddSingleton<IRatelDeskConnectorStore>(receiver).AddSingleton<IRatelDeskConnectorBindingStore>(receiver)
            .AddSingleton<IRatelDeskConnectorAuthorization>(receiver).AddSingleton<IRatelDeskOutboundBindingResolver>(receiver)
            .AddSingleton<IRatelDeskReceiverTransport>(receiver).AddSingleton<IRatelDeskConnectorReadiness>(receiver);
        return services.BuildServiceProvider();
    }

    private static async Task<IncidentDeliveryId[]> SeedExecutionFailuresAsync(OrchestratorDbContext db, FlowPersistenceService ingress)
    {
        var draft = RatelDeskReceiverFixture.Draft();
        var now = DateTimeOffset.UtcNow;
        var published = now.AddMinutes(-5);
        var versionId = Guid.NewGuid();
        var sources = new[] { FlowExecutionSourceKind.Job, FlowExecutionSourceKind.Script, FlowExecutionSourceKind.Request };
        var trigger = new FlowNodeDto(Guid.NewGuid(), FlowNodeKind.ExecutionEvent, "Execution failed", new(0, 0))
        { ExecutionTrigger = new(sources, [FlowExecutionOutcome.Failed], FlowExecutionScope.AllInTenant) };
        var mapping = new FlowNodeDto(Guid.NewGuid(), FlowNodeKind.MapIncident, "Map failure", new(200, 0))
        { Mapping = new("Execution failed", "The execution reported a failure.") };
        var action = new FlowNodeDto(Guid.NewGuid(), FlowNodeKind.CreateIncident, "Create incident", new(400, 0))
        { ConnectorId = draft.ConnectorId, ConnectorRevision = draft.ConnectorRevision };
        var graph = new FlowGraphDto(2, [trigger, mapping, action],
            [new(trigger.Id, FlowNodeCatalogue.Event, mapping.Id, FlowNodeCatalogue.Input) { Id = Guid.NewGuid() },
             new(mapping.Id, FlowNodeCatalogue.Result, action.Id, FlowNodeCatalogue.Input) { Id = Guid.NewGuid() }], new());
        var graphJson = FlowGraphSerialization.Serialize(graph);
        var flow = new FlowDefinitionRecord { Id = Guid.NewGuid(), TenantId = Tenant, Name = "Execution failures",
            Revision = 1, DraftJson = graphJson, Enabled = true, EnabledSinceUtc = published,
            CreatedAtUtc = published, UpdatedAtUtc = published };
        db.Tenants.Add(new() { Id = Tenant, Name = "Synthetic tenant" });
        db.FlowDefinitions.Add(flow);
        await db.SaveChangesAsync();
        db.FlowVersions.Add(new() { Id = versionId, FlowId = flow.Id, TenantId = Tenant, VersionNumber = 1,
            GraphJson = graphJson, ConfigurationHash = FlowGraphSerialization.Hash(graph),
            PublishedBy = "operator-1", PublishedAtUtc = published,
            ExecutionAuthorityJson = JsonSerializer.Serialize(new FlowExecutionAuthorityDto("operator-1"), Json) });
        flow.PublishedVersionId = versionId;
        flow.PublishedVersionNumber = 1;
        await db.SaveChangesAsync();

        var items = new List<IncidentDeliveryId>();
        foreach (var source in sources.Prepend(FlowExecutionSourceKind.Job))
        {
            var provenance = source switch
            {
                FlowExecutionSourceKind.Job => FlowExecutionEventProvenance.JobTerminalReady,
                FlowExecutionSourceKind.Script => FlowExecutionEventProvenance.ScriptTerminalCommit,
                _ => FlowExecutionEventProvenance.RequestStateCommit
            };
            var executionId = (101 + items.Count).ToString(CultureInfo.InvariantCulture);
            var fact = new FlowExecutionEventDto(Guid.NewGuid(), Guid.NewGuid(), Tenant, source, new("42"),
                executionId, executionId, new(null), FlowExecutionOutcome.Failed, "Failed", now, now) { Provenance = provenance };
            db.OutboxMessages.Add(new()
            {
                Id = fact.EventId, Type = FlowExecutionEventLimits.OutboxType, OccurredUtc = now,
                Source = provenance, TenantId = Tenant.ToString(CultureInfo.InvariantCulture), EntityId = fact.ExecutionId,
                PayloadJson = JsonSerializer.Serialize(fact, FlowExecutionEventJsonContext.Default.FlowExecutionEventDto)
            });
            await db.SaveChangesAsync();
            var deliveryId = ExecutionLifecycleSubscriptions.DeliveryId(versionId, trigger.Id, fact.EventId);
            var admitted = await ingress.EnqueueExecutionAsync(new(Tenant, versionId, fact.EventId, [fact.EventId], deliveryId));
            Assert.True(admitted.Disposition == FlowIngressDisposition.Enqueued, admitted.Code);
            var run = await db.FlowRuns.SingleAsync(row => row.Id == admitted.RunId);
            var envelope = JsonSerializer.Deserialize<FlowEventEnvelope>(run.EventJson, Json)!;
            Assert.Equal(fact.EventId, envelope.EventId);
            Assert.NotEqual(run.EventId, envelope.EventId);
            Assert.Equal(run.EventId, envelope.SourceAdmissionKey);

            run.Status = FlowRunStatus.Failed;
            run.CompletedAtUtc = DateTimeOffset.UtcNow;
            var incident = draft with { RunId = run.Id, ActionNodeId = action.Id, Event = envelope,
                IdempotencyKey = Guid.NewGuid().ToString("N") };
            db.FlowActions.Add(new() { RunId = run.Id, NodeId = action.Id, TenantId = Tenant, ConnectorRevision = draft.ConnectorRevision,
                Status = FlowActionStatus.Failed, Code = "receiver-preparation-invalid",
                DraftJson = JsonSerializer.Serialize(incident, Json), IdempotencyKey = incident.IdempotencyKey });
            items.Add(new(run.Id, action.Id));
        }
        await db.SaveChangesAsync();
        return items.ToArray();
    }

    private static async Task<(IncidentDeliveryId Id, FlowIncidentActionDraft Draft)> SeedAsync(OrchestratorDbContext db, int tenant,
        FlowActionStatus status, FlowRunStatus runStatus, string code, FlowExecutionAuthorityDto? authority = null)
    {
        var now = DateTimeOffset.UtcNow;
        var flow = Guid.NewGuid();
        var version = Guid.NewGuid();
        var run = Guid.NewGuid();
        var action = Guid.NewGuid();
        var draft = RatelDeskReceiverFixture.Draft();
        draft = draft with
        {
            TenantId = tenant, RunId = run, ActionNodeId = action, IdempotencyKey = Guid.NewGuid().ToString("N"),
            Event = draft.Event with { TenantId = tenant, EventId = Guid.NewGuid(), OccurrenceId = Guid.NewGuid(),
                FlowVersionId = version, OccurredAtUtc = now, Authority = authority ?? draft.Event.Authority,
                Data = draft.Event.Data! with { RuleName = "Disk warning", ObservedAtUtc = now } }
        };
        db.FlowDefinitions.Add(new() { Id = flow, TenantId = tenant, Name = "Disk warning flow", Revision = 3,
            PublishedVersionNumber = 2, PublishedVersionId = version, DraftJson = "{}", CreatedAtUtc = now, UpdatedAtUtc = now });
        db.FlowVersions.Add(new() { Id = version, FlowId = flow, TenantId = tenant, VersionNumber = 2,
            GraphJson = "{}", ConfigurationHash = new string('a', 64), PublishedBy = "fixture", PublishedAtUtc = now });
        db.FlowRuns.Add(new() { Id = run, TenantId = tenant, FlowId = flow, FlowVersionId = version,
            EventId = draft.Event.EventId, OccurrenceId = draft.Event.OccurrenceId, EventJson = JsonSerializer.Serialize(draft.Event, Json),
            EventFingerprint = new string('b', 64), Status = runStatus, CreatedAtUtc = now,
            CompletedAtUtc = runStatus == FlowRunStatus.RetryWaiting ? null : now });
        db.FlowActions.Add(new() { RunId = run, NodeId = action, TenantId = tenant, Code = code, Status = status,
            Attempts = status == FlowActionStatus.DeliveryUnknown ? 4 : 0, ConnectorRevision = 1,
            DraftJson = JsonSerializer.Serialize(draft, Json), IdempotencyKey = draft.IdempotencyKey });
        await db.SaveChangesAsync();
        return (new(run, action), draft);
    }

    private sealed class ReviewClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class Access : IEffectiveAccessService, IFlowExecutionAuthorityVerifier
    {
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantId == Tenant && (permission switch
            {
                NetRatelPermissions.FlowRead or NetRatelPermissions.MonitoringRead => true,
                NetRatelPermissions.FlowExecute or NetRatelPermissions.SecretUse =>
                    principal.FindFirst("netratel_principal_id")?.Value is "operator-1" or "monitoring-operator",
                NetRatelPermissions.JobManagement or NetRatelPermissions.ScriptExecute or NetRatelPermissions.IntegrationManagement =>
                    principal.FindFirst("netratel_principal_id")?.Value == "operator-1",
                _ => false
            }));
        public Task<bool> AuthorizeAsync(int tenantId, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantId == Tenant && authority.PrincipalId == "operator-1");
        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Receiver(bool holdCreate = true, bool readyOriginal = false) : IRatelDeskConnectorStore, IRatelDeskConnectorBindingStore, IRatelDeskConnectorAuthorization,
        IRatelDeskOutboundBindingResolver, IRatelDeskReceiverTransport, IRatelDeskConnectorReadiness
    {
        private readonly RatelDeskConnectorState _original = RatelDeskReceiverFixture.Connector() with
        { Revision = readyOriginal ? 4 : 2, Configuration = RatelDeskReceiverFixture.Connector().Configuration with { Enabled = readyOriginal } };
        internal RatelDeskConnectorState Replacement { get; } = RatelDeskReceiverFixture.Connector() with
        { Id = Guid.NewGuid(), Revision = 2 };
        internal ConcurrentBag<string> Creates { get; } = [];
        internal TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<RatelDeskReceiverObservation> _heldResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;
        private int _preparationReads;
        internal int ReceiptReads => _reads;
        internal int PreparationReads => _preparationReads;

        public Task<RatelDeskConnectorState?> GetAsync(int tenantId, Guid id, CancellationToken ct) =>
            Task.FromResult(tenantId == Tenant ? id == _original.Id ? _original : id == Replacement.Id ? Replacement : null : null);
        public Task<IReadOnlyList<RatelDeskConnectorState>> ListAsync(int tenantId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RatelDeskConnectorState>>(tenantId == Tenant ? [_original, Replacement] : []);
        public Task<bool> SaveAsync(RatelDeskConnectorState state, long expectedRowVersion, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<RatelDeskConnectorAuthentication> GetAuthenticationAsync(int tenantId, Guid connectorId, CancellationToken ct) =>
            Task.FromResult(Replacement.Authentication!);
        public Task<bool> CanManageAsync(ClaimsPrincipal principal, int tenantId, CancellationToken ct) => Task.FromResult(tenantId == Tenant);
        public Task<bool> CanExecuteAsync(string principalId, string? integrationCredentialId, int tenantId, CancellationToken ct) =>
            Task.FromResult(tenantId == Tenant);
        public Task<RatelDeskSemanticPeer> CaptureAsync(RatelDeskConnectorState connector, RatelDeskConnectorAuthentication authentication,
            Guid source, CancellationToken ct) => Task.FromResult(RatelDeskReceiverFixture.Peer() with { ConnectorId = connector.Id, SourceInstanceId = source });
        public Task<string> GetBearerAsync(RatelDeskConnectorState current, RatelDeskSemanticPeer peer, string scope, CancellationToken ct) =>
            Task.FromResult("synthetic-bearer");
        public Task<RatelDeskVerifiedCapability> CapabilitiesAsync(RatelDeskSemanticPeer peer, string bearer, CancellationToken ct)
        {
            Interlocked.Increment(ref _preparationReads);
            return Task.FromResult(ReceiverWireValidation.Capability(RatelDeskReceiverFixture.Capability(peer), peer, DateTimeOffset.UtcNow));
        }
        public Task ValidateTargetsAsync(RatelDeskSemanticPeer peer, RatelDeskVerifiedCapability capability, string bearer, CancellationToken ct)
        {
            Interlocked.Increment(ref _preparationReads);
            return Task.CompletedTask;
        }
        public Task<(bool Available, string Code)> CurrentAsync(RatelDeskConnectorState connector, CancellationToken ct) =>
            Task.FromResult(connector.Configuration.Enabled ? (true, "receiver-ready") : (false, "connector-disabled"));
        public Task<RatelDeskReceiverObservation> LookupAsync(RatelDeskReceiverPreparationV2 prepared, string bearer, CancellationToken ct)
        {
            Interlocked.Increment(ref _reads);
            return Task.FromResult(Creates.Contains(prepared.ReceiverIdempotencyKey)
                ? new RatelDeskReceiverObservation(RatelDeskReceiverObservationKind.Committed, "incident-receipt-verified",
                    ReceiverWireValidation.Receipt(RatelDeskReceiverFixture.Receipt(prepared), RatelDeskReceiverFixture.Location, prepared))
                : new RatelDeskReceiverObservation(RatelDeskReceiverObservationKind.Missing, "receiver-receipt-missing"));
        }
        public async Task<RatelDeskReceiverObservation> CreateAsync(RatelDeskReceiverPreparationV2 prepared, string bearer, CancellationToken ct)
        {
            Creates.Add(prepared.ReceiverIdempotencyKey);
            Created.TrySetResult();
            return holdCreate ? await _heldResponse.Task.WaitAsync(ct) :
                new(RatelDeskReceiverObservationKind.Committed, "incident-receipt-verified",
                    ReceiverWireValidation.Receipt(RatelDeskReceiverFixture.Receipt(prepared), RatelDeskReceiverFixture.Location, prepared));
        }
    }
}
