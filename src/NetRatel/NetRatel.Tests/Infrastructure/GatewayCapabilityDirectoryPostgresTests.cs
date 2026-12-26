using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetRatel.API.Gateway;
using NetRatel.Application.Operations;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class GatewayCapabilityDirectoryPostgresTests(PostgreSqlPersistenceFixture fixture)
{
    [Fact]
    public async Task LogLeaseRejectsStaleSameEpochRenewalAndRelease()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(ct);
        await using var provider = Provider(connection, TimeProvider.System);
        var directory = provider.GetRequiredService<GatewayCapabilityDirectory>();
        var client = await AddClientAsync(provider, ct);
        var owner = await ActivateAsync(provider, client, TimeProvider.System, ct);
        var first = NewLease(owner, GatewayCapability.Log, await directory.ReserveGenerationAsync(ct));
        var next = NewLease(owner, GatewayCapability.Log, await directory.ReserveGenerationAsync(ct));
        Assert.True(await directory.PublishAsync(first, ct) > TimeSpan.Zero);
        Assert.True(await directory.SetReadinessAsync(first, new(DateTimeOffset.UtcNow, []), ct));
        Assert.True(await directory.PublishAsync(next, ct) > TimeSpan.Zero);
        Assert.Empty(await directory.ReadAsync([client], ct));
        Assert.Equal(TimeSpan.Zero, await directory.RenewAsync(first, ct));
        await directory.ReleaseAsync(first, ct);
        Assert.Equal(next, await directory.FindAsync(client, GatewayCapability.Log, ct));
        Assert.True(await directory.SetReadinessAsync(next, new(DateTimeOffset.UtcNow, []), ct));
        Assert.Equal(next, Assert.Single(await directory.ReadAsync([client], ct)).Lease);
        await directory.ReleaseAsync(next, ct);
        Assert.Null(await directory.FindAsync(client, GatewayCapability.Log, ct));
    }

    [Fact]
    public async Task ReadinessReturnsOnlyCurrentAdmittedCapabilitiesAndPreservesMetadataAcrossRenewal()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(ct);
        var clock = new TestClock();
        await using var first = Provider(connection, clock);
        await using var second = Provider(connection, clock);
        var writer = first.GetRequiredService<GatewayCapabilityDirectory>();
        var reader = second.GetRequiredService<GatewayCapabilityDirectory>();
        var client = await AddClientAsync(first, ct);
        var foreign = await AddClientAsync(first, ct);
        var pairedForeign = new ClientKey(foreign.TenantId, client.AgentId);
        var owner = await ActivateAsync(first, client, clock, ct);
        var terminal = NewLease(owner, GatewayCapability.Terminal, await writer.ReserveGenerationAsync(ct));
        var file = NewLease(owner, GatewayCapability.File, await writer.ReserveGenerationAsync(ct));
        var terminalMetadata = new GatewayCapabilityReadinessMetadata(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), ["bash", "pwsh"], true, true, false);
        var fileMetadata = new GatewayCapabilityReadinessMetadata(
            new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), ["file-read-range-v1", "file-policy-roots-v1"]);

        Assert.False(await writer.SetReadinessAsync(terminal, terminalMetadata, ct));
        Assert.Empty(await reader.ReadAsync([client, pairedForeign], ct));
        Assert.True(await writer.PublishAsync(terminal, ct) > TimeSpan.Zero);
        Assert.True(await writer.PublishAsync(file, ct) > TimeSpan.Zero);
        Assert.Empty(await reader.ReadAsync([client], ct));
        Assert.False(await writer.SetReadinessAsync(terminal with { InstanceId = Guid.NewGuid() }, terminalMetadata, ct));
        Assert.False(await writer.SetReadinessAsync(terminal with { Owner = owner with { Epoch = owner.Epoch + 1 } }, terminalMetadata, ct));
        Assert.False(await writer.SetReadinessAsync(terminal with { Owner = owner with { Client = pairedForeign } }, terminalMetadata, ct));
        Assert.True(await writer.SetReadinessAsync(terminal, terminalMetadata, ct));
        Assert.True(await writer.SetReadinessAsync(file, fileMetadata, ct));
        var rows = await reader.ReadAsync([client, pairedForeign], ct);
        Assert.Equal(2, rows.Count);
        var observedTerminal = Assert.Single(rows, x => x.Lease.Capability == GatewayCapability.Terminal);
        var observedFile = Assert.Single(rows, x => x.Lease.Capability == GatewayCapability.File);
        Assert.Equal(terminal, observedTerminal.Lease);
        Assert.Equal(file, observedFile.Lease);
        Assert.Equal(terminalMetadata.RegisteredAtUtc, observedTerminal.Metadata.RegisteredAtUtc);
        Assert.Equal(terminalMetadata.NegotiatedValues, observedTerminal.Metadata.NegotiatedValues);
        Assert.True(observedTerminal.Metadata.SupportsIdempotentClose);
        Assert.True(observedTerminal.Metadata.WindowsSavedAccounts);
        Assert.False(observedTerminal.Metadata.UnixSavedAccounts);
        Assert.Equal(fileMetadata.NegotiatedValues, observedFile.Metadata.NegotiatedValues);
        Assert.NotEqual(observedTerminal.Lease.ReplicaId, observedFile.Lease.ReplicaId);

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(await writer.RenewAsync(terminal, ct) > TimeSpan.Zero);
        var renewed = Assert.Single(await reader.ReadAsync([client], ct), x => x.Lease.Capability == GatewayCapability.Terminal);
        Assert.Equal(terminalMetadata.NegotiatedValues, renewed.Metadata.NegotiatedValues);
        Assert.Equal(terminalMetadata.RegisteredAtUtc, renewed.Metadata.RegisteredAtUtc);

        var replacement = NewLease(owner, GatewayCapability.Terminal, await writer.ReserveGenerationAsync(ct));
        Assert.True(await writer.PublishAsync(replacement, ct) > TimeSpan.Zero);
        Assert.False(await writer.SetReadinessAsync(terminal, terminalMetadata, ct));
        Assert.DoesNotContain(await reader.ReadAsync([client], ct), x => x.Lease.Capability == GatewayCapability.Terminal);
        Assert.True(await writer.SetReadinessAsync(replacement, terminalMetadata, ct));
        Assert.Equal(replacement, Assert.Single(await reader.ReadAsync([client], ct), x => x.Lease.Capability == GatewayCapability.Terminal).Lease);

        // An older publisher only replaced lease columns during a rollout.
        // A metadata reader must still ignore the old generation's readiness.
        var legacyReplacement = NewLease(owner, GatewayCapability.Terminal, await writer.ReserveGenerationAsync(ct));
        await using (var scope = first.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "GatewayCapabilityLeases"
                SET "Generation" = {legacyReplacement.Generation}, "RegistrationId" = {legacyReplacement.RegistrationId},
                    "ReplicaId" = {legacyReplacement.ReplicaId}, "InstanceId" = {legacyReplacement.InstanceId}
                WHERE "TenantId" = {client.TenantId} AND "AgentId" = {client.AgentId} AND "Capability" = {(short)GatewayCapability.Terminal}
                """, ct);
            Assert.Equal(1, updated);
        }
        Assert.Equal(GatewayCapability.File, Assert.Single(await reader.ReadAsync([client], ct)).Lease.Capability);
        Assert.True(await writer.SetReadinessAsync(legacyReplacement, terminalMetadata, ct));
        Assert.Equal(legacyReplacement, Assert.Single(await reader.ReadAsync([client], ct), x => x.Lease.Capability == GatewayCapability.Terminal).Lease);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Empty(await reader.ReadAsync([client], ct));
        Assert.False(await writer.SetReadinessAsync(legacyReplacement, terminalMetadata, ct));
    }

    [Fact]
    public async Task Same_epoch_replacement_rejects_late_publish_renew_and_release()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(cancellationToken);
        var clock = new TestClock();
        await using var first = Provider(connection, clock);
        await using var second = Provider(connection, clock);
        var a = first.GetRequiredService<GatewayCapabilityDirectory>();
        var b = second.GetRequiredService<GatewayCapabilityDirectory>();
        var client = await AddClientAsync(first, cancellationToken);
        var owner = await ActivateAsync(first, client, clock, cancellationToken);
        var old = NewLease(owner, GatewayCapability.Terminal, await a.ReserveGenerationAsync(cancellationToken));
        var late = NewLease(owner, GatewayCapability.Terminal, await a.ReserveGenerationAsync(cancellationToken));
        var newRegistration = NewLease(owner, GatewayCapability.Terminal, await b.ReserveGenerationAsync(cancellationToken));
        var file = NewLease(owner, GatewayCapability.File, await a.ReserveGenerationAsync(cancellationToken));

        Assert.True(await a.PublishAsync(old, cancellationToken) > TimeSpan.Zero);
        Assert.True(await a.PublishAsync(file, cancellationToken) > TimeSpan.Zero);
        Assert.True(await b.PublishAsync(newRegistration, cancellationToken) > TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, await a.PublishAsync(late, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await a.RenewAsync(old, cancellationToken));
        await a.ReleaseAsync(old, cancellationToken);

        Assert.Equal(newRegistration, await a.FindAsync(client, GatewayCapability.Terminal, cancellationToken));
        Assert.Equal(file, await b.FindAsync(client, GatewayCapability.File, cancellationToken));
        Assert.True(await b.RenewAsync(newRegistration, cancellationToken) > TimeSpan.Zero);

        await b.ReleaseAsync(newRegistration, cancellationToken);
        Assert.Equal(TimeSpan.Zero, await a.PublishAsync(late, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await b.RenewAsync(newRegistration, cancellationToken));
        Assert.Null(await a.FindAsync(client, GatewayCapability.Terminal, cancellationToken));
        Assert.Equal(file, await b.FindAsync(client, GatewayCapability.File, cancellationToken));
    }

    [Fact]
    public async Task Replaced_presence_expired_lease_and_foreign_tenant_are_rejected()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(cancellationToken);
        var clock = new TestClock();
        await using var provider = Provider(connection, clock);
        var routes = provider.GetRequiredService<GatewayCapabilityDirectory>();
        var client = await AddClientAsync(provider, cancellationToken);
        var foreignTenant = await AddClientAsync(provider, cancellationToken);
        var owner = await ActivateAsync(provider, client, clock, cancellationToken);
        var old = NewLease(owner, GatewayCapability.File, await routes.ReserveGenerationAsync(cancellationToken));
        Assert.True(await routes.PublishAsync(old, cancellationToken) > TimeSpan.Zero);

        var foreignKey = new ClientKey(foreignTenant.TenantId, client.AgentId);
        var foreignLease = NewLease(owner with { Client = foreignKey }, GatewayCapability.File,
            await routes.ReserveGenerationAsync(cancellationToken));
        Assert.Null(await routes.FindAsync(foreignKey, GatewayCapability.File, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await routes.PublishAsync(foreignLease, cancellationToken));

        var replacement = await ActivateAsync(provider, client, clock, cancellationToken);
        Assert.True(replacement.Epoch > owner.Epoch);
        Assert.Null(await routes.FindAsync(client, GatewayCapability.File, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await routes.RenewAsync(old, cancellationToken));

        var current = NewLease(replacement, GatewayCapability.File, await routes.ReserveGenerationAsync(cancellationToken));
        Assert.True(await routes.PublishAsync(current, cancellationToken) > TimeSpan.Zero);
        await routes.ReleaseAsync(old, cancellationToken);
        Assert.Equal(current, await routes.FindAsync(client, GatewayCapability.File, cancellationToken));

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(await routes.FindAsync(client, GatewayCapability.File, cancellationToken));
        Assert.Equal(TimeSpan.Zero, await routes.RenewAsync(current, cancellationToken));
    }

    [Fact]
    public async Task Replaced_lease_retires_the_local_gateway_and_joins_duplex_workers()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(cancellationToken);
        var clock = TimeProvider.System;
        await using var provider = Provider(connection, clock);
        var routes = provider.GetRequiredService<GatewayCapabilityDirectory>();
        var client = await AddClientAsync(provider, cancellationToken);
        var owner = await ActivateAsync(provider, client, clock, cancellationToken);
        var publisher = new GatewayCapabilityLeasePublisher(routes, Guid.NewGuid(), Guid.NewGuid(), clock,
            NullLogger<GatewayCapabilityLeasePublisher>.Instance);
        using var registration = new CancellationTokenSource();
        GatewayCapabilityLease replacement;
        await using (var lease = await publisher.PublishAsync(owner, GatewayCapability.Terminal, Guid.NewGuid(),
            () => !registration.IsCancellationRequested, registration.Cancel, cancellationToken))
        {
            replacement = NewLease(owner, GatewayCapability.Terminal, await routes.ReserveGenerationAsync(cancellationToken));
            Assert.True(await routes.PublishAsync(replacement, cancellationToken) > TimeSpan.Zero);

            var workersStopped = 0;
            var idlePump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Pump(CancellationToken stop)
            {
                try { await idlePump.Task.WaitAsync(stop); }
                finally { Interlocked.Increment(ref workersStopped); }
            }

            var run = GatewayDuplexSession.RunAsync(Pump, Pump, lease.RenewAsync,
                cancellationToken, registration.Token, NullLogger.Instance);
            var result = await Assert.ThrowsAsync<RpcException>(() => run.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken));
            Assert.Equal(StatusCode.Aborted, result.StatusCode);
            Assert.True(registration.IsCancellationRequested);
            Assert.Equal(2, workersStopped);
        }
        Assert.Equal(replacement, await routes.FindAsync(client, GatewayCapability.Terminal, cancellationToken));
    }


    [Fact]
    public async Task Browser_session_mapping_is_immutable_and_forgetting_requires_the_exact_owner()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(ct);
        await using var first = Provider(connection, TimeProvider.System);
        await using var other = Provider(connection, TimeProvider.System);
        var creator = new GatewayBrowserTerminalDirectory(first.GetRequiredService<IServiceScopeFactory>());
        var reader = new GatewayBrowserTerminalDirectory(other.GetRequiredService<IServiceScopeFactory>());
        var client = await AddClientAsync(first, ct);
        var foreign = await AddClientAsync(first, ct);
        var route = new GatewayBrowserTerminalRoute(Guid.NewGuid().ToString("N"), client, 7, Guid.NewGuid(), Guid.NewGuid(),
            "powershell", "fixture-owner", Guid.NewGuid(), 1, 4);

        Assert.False(await creator.RegisterAsync(route with { Client = new ClientKey(foreign.TenantId, client.AgentId) }, ct));
        Assert.Null(await reader.FindAsync(route.SessionId, ct));
        Assert.True(await creator.RegisterAsync(route, ct));
        Assert.True(await reader.RegisterAsync(route, ct));
        Assert.False(await reader.RegisterAsync(route with { MappingRevision = 5 }, ct));
        Assert.False(await reader.RegisterAsync(route with { InstanceId = Guid.NewGuid() }, ct));
        Assert.Equal(route, await reader.FindAsync(route.SessionId, ct));

        await reader.ForgetAsync(route with { Generation = 8 }, ct);
        await reader.ForgetAsync(route with { InstanceId = Guid.NewGuid() }, ct);
        Assert.Equal(route, await creator.FindAsync(route.SessionId, ct));
        await creator.ForgetAsync(route, ct);
        Assert.Null(await reader.FindAsync(route.SessionId, ct));
    }

    [Fact]
    public async Task Concurrent_file_confirm_records_one_dispatch_and_replays_an_unknown_outcome()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(ct);
        await using var provider = Provider(connection, TimeProvider.System);
        var target = await AddClientAsync(provider, ct);
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var firstDb = first.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var secondDb = second.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var creator = new McpOperatorConfirmationService(firstDb);
        var peer = new McpOperatorConfirmationService(secondDb);
        var operation = McpOperatorOperationCatalog.Find("netratel_files", "write_text")!;
        var digest = new string('A', 64);
        var scopes = new HashSet<string>(["netratel.mcp.execute"], StringComparer.Ordinal);
        var access = new McpOperatorAccessRequest(McpOperatorEnvironment.Development,
            new McpOperatorPrincipal("file-qa@example.test", "fixture-client", "fixture-client", new HashSet<string>(), new HashSet<string>(), scopes),
            target.TenantId, target.AgentId, McpOperatorTargetClassification.DevelopmentSafe,
            operation.OperationFamily, "netratel_files/write_text", scopes, operation.ConfirmationClass, "file-confirm", "file-confirm",
            TargetSetDigest: digest, McpResource: "https://mcp.dev.example/mcp", McpInstance: "dev", Tool: "netratel_files");
        var decision = new McpOperatorDecision(true, null, null, [Guid.NewGuid()], new McpOperatorConstraints(), digest, access, 1);
        var payloadHash = GatewayReviewedPlan.Bind("file-mutation-registration/v1", new string('B', 64), Guid.NewGuid());
        var plan = await creator.CreatePlanAsync(new(decision, payloadHash), ct);
        var request = new McpOperatorConfirmationRequest(plan.PlanToken, plan.IdempotencyKey, payloadHash, decision);

        var confirmations = await Task.WhenAll(creator.ConfirmAsync(request, ct), peer.ConfirmAsync(request, ct));
        var admitted = Assert.Single(confirmations, outcome => outcome.IsNewDispatch);
        var concurrent = Assert.Single(confirmations, outcome => outcome.IsReplay);
        Assert.Equal(admitted.IdempotencyId, concurrent.IdempotencyId);
        Assert.Equal(McpOperatorIdempotencyOutcome.Pending, concurrent.Outcome);
        Assert.Equal(1, await firstDb.McpOperatorIdempotencyRecords.CountAsync(ct));

        await creator.CompleteAsync(admitted.IdempotencyId!.Value, McpOperatorIdempotencyOutcome.Unknown, "outcome_unknown", ct);
        secondDb.ChangeTracker.Clear();
        var replay = await peer.ConfirmAsync(request with { ReplayOnly = true }, ct);
        Assert.True(replay.IsReplay);
        Assert.Equal(McpOperatorIdempotencyOutcome.Unknown, replay.Outcome);
        Assert.Equal("outcome_unknown", replay.ResultReference);
        Assert.False((await peer.ConfirmAsync(request, ct)).IsNewDispatch);
    }

    [Fact]
    public async Task ReviewedEnqueueRunsOnceOnTheCurrentLeaseAndRejectsAReplacement()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(ct);
        var clock = TimeProvider.System;
        await using var provider = Provider(connection, clock);
        var directory = provider.GetRequiredService<GatewayCapabilityDirectory>();
        var client = await AddClientAsync(provider, ct);
        var owner = await ActivateAsync(provider, client, clock, ct);
        var first = NewLease(owner, GatewayCapability.Terminal, await directory.ReserveGenerationAsync(ct));
        Assert.True(await directory.PublishAsync(first, ct) > TimeSpan.Zero);

        var starts = 0;
        Task<string> QueueStart(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            starts++;
            return Task.FromResult("queued");
        }

        Assert.Equal("queued", await directory.EnqueueOnCurrentAsync(first, QueueStart, ct));
        var replacement = NewLease(owner, GatewayCapability.Terminal, await directory.ReserveGenerationAsync(ct));
        Assert.True(await directory.PublishAsync(replacement, ct) > TimeSpan.Zero);
        Assert.Null(await directory.EnqueueOnCurrentAsync(first, QueueStart, ct));
        Assert.Equal(1, starts);
    }

    private static GatewayCapabilityLease NewLease(OwnerKey owner, GatewayCapability capability, long generation) =>
        new(owner, capability, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), generation);

    private static ServiceProvider Provider(string connection, TimeProvider clock) => new ServiceCollection()
        .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection))
        .AddSingleton(clock)
        .AddSingleton(new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10)))
        .AddSingleton<IClientConnectionEpochStore, ClientConnectionEpochStore>()
        .AddSingleton<GatewayCapabilityDirectory>()
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    private static async Task<ClientKey> AddClientAsync(ServiceProvider provider, CancellationToken cancellationToken)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var tenant = new Tenant { Name = $"Capability-{Guid.NewGuid():N}" };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(cancellationToken);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, IsEnabled = true, Status = AgentStatus.Active,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.Agents.Add(agent);
        await db.SaveChangesAsync(cancellationToken);
        return new ClientKey(tenant.Id, agent.Id);
    }

    private static async Task<OwnerKey> ActivateAsync(ServiceProvider provider, ClientKey client, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var store = provider.GetRequiredService<IClientConnectionEpochStore>();
        var now = clock.GetUtcNow();
        var admission = await store.ReserveAsync(new AdmissionRequest(client, Guid.NewGuid(), Guid.NewGuid(), 0,
            now, now.AddSeconds(30), now.AddMinutes(10), new PresenceMetadata("test", ["presence"], null)), cancellationToken);
        var reservation = Assert.IsType<Reservation>(admission.Reservation);
        var committed = await store.CommitAsync(reservation, new HeartbeatRequest(reservation.Owner, 1, now), cancellationToken);
        Assert.Equal(OwnershipDisposition.Accepted, committed.Disposition);
        return reservation.Owner;
    }

    private sealed class TestClock : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public void Advance(TimeSpan delta) => _offset += delta;
    }
}
