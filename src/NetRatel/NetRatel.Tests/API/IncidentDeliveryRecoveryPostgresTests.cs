using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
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

        var worker = Assert.Single(firstReplica.GetServices<IHostedService>());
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

        var newWorker = Assert.Single(restarted.GetServices<IHostedService>());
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
        var worker = Assert.Single(replica.GetServices<IHostedService>());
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

    private static ServiceProvider Services(string connection, Receiver receiver)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System)
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection))
            .AddSingleton<FlowPersistenceService>().AddScoped<IEffectiveAccessService, Access>();
        services.AddRatelDeskConnector().AddRatelDeskReceiverAdapter(new ConfigurationBuilder().Build());
        services.AddSingleton<IRatelDeskConnectorStore>(receiver).AddSingleton<IRatelDeskConnectorBindingStore>(receiver)
            .AddSingleton<IRatelDeskConnectorAuthorization>(receiver).AddSingleton<IRatelDeskOutboundBindingResolver>(receiver)
            .AddSingleton<IRatelDeskReceiverTransport>(receiver).AddSingleton<IRatelDeskConnectorReadiness>(receiver);
        return services.BuildServiceProvider();
    }

    private static async Task<(IncidentDeliveryId Id, FlowIncidentActionDraft Draft)> SeedAsync(OrchestratorDbContext db, int tenant,
        FlowActionStatus status, FlowRunStatus runStatus, string code)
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
                FlowVersionId = version, OccurredAtUtc = now, Data = draft.Event.Data! with { RuleName = "Disk warning", ObservedAtUtc = now } }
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

    private sealed class Access : IEffectiveAccessService
    {
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantId == Tenant && (permission is NetRatelPermissions.FlowRead or NetRatelPermissions.MonitoringRead ||
                principal.FindFirst("netratel_principal_id")?.Value == "operator-1" &&
                permission is NetRatelPermissions.FlowExecute or NetRatelPermissions.SecretUse));
        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Receiver(bool holdCreate = true) : IRatelDeskConnectorStore, IRatelDeskConnectorBindingStore, IRatelDeskConnectorAuthorization,
        IRatelDeskOutboundBindingResolver, IRatelDeskReceiverTransport, IRatelDeskConnectorReadiness
    {
        private readonly RatelDeskConnectorState _retired = RatelDeskReceiverFixture.Connector() with
        { Revision = 2, Configuration = RatelDeskReceiverFixture.Connector().Configuration with { Enabled = false } };
        internal RatelDeskConnectorState Replacement { get; } = RatelDeskReceiverFixture.Connector() with
        { Id = Guid.NewGuid(), Revision = 2 };
        internal ConcurrentBag<string> Creates { get; } = [];
        internal TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<RatelDeskReceiverObservation> _heldResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;
        internal int ReceiptReads => _reads;

        public Task<RatelDeskConnectorState?> GetAsync(int tenantId, Guid id, CancellationToken ct) =>
            Task.FromResult(tenantId == Tenant ? id == _retired.Id ? _retired : id == Replacement.Id ? Replacement : null : null);
        public Task<IReadOnlyList<RatelDeskConnectorState>> ListAsync(int tenantId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RatelDeskConnectorState>>(tenantId == Tenant ? [_retired, Replacement] : []);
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
        public Task<RatelDeskVerifiedCapability> CapabilitiesAsync(RatelDeskSemanticPeer peer, string bearer, CancellationToken ct) =>
            Task.FromResult(ReceiverWireValidation.Capability(RatelDeskReceiverFixture.Capability(peer), peer, DateTimeOffset.UtcNow));
        public Task ValidateTargetsAsync(RatelDeskSemanticPeer peer, RatelDeskVerifiedCapability capability, string bearer, CancellationToken ct) =>
            Task.CompletedTask;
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
