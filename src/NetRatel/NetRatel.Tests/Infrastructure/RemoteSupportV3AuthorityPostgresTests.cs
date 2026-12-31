using Akka.Actor;
using Akka.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Akka.RemoteSupport;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class RemoteSupportV3AuthorityPostgresTests(PostgreSqlPersistenceFixture fixture)
{
    [Fact]
    public async Task Exact_consent_current_owner_and_render_are_required_before_viewing()
    {
        var token = TestContext.Current.CancellationToken;
        await using var services = await CreateStoreAsync(token);
        var store = services.GetRequiredService<RemoteSupportLifecycleStore>();
        // Use the remoting serializer in a local ActorSystem to check the sharding message contracts.
        var system = RemoteSupportTestSystem.Create("remote-support-v3-test",
            ConfigurationFactory.ParseString("akka.actor.serialize-messages = on"));
        try
        {
            var open = Request();
            var key = Key(open);
            var policy = new RemoteSupportV3Policy();
            var props = RemoteSupportSessionActor.V3Props(store, new TestPolicySource(() => policy), TimeSpan.FromSeconds(5), clustered: false);
            var authority = system.ActorOf(RemoteSupportSessionRouterActor.V3Props(null, props));
            var start = new OpenRemoteSupportV3ByKey(key, open);
            Task<RemoteSupportV3Result> Ask(RemoteSupportV3Envelope message) =>
                RemoteSupportWire.AskAsync(authority, message, TimeSpan.FromSeconds(8), token);

            Assert.Equal(RemoteSupportV3Disposition.Rejected, (await Ask(start)).Disposition);
            policy = new(RemoteSupportAccessMode.AttendedControl);
            Assert.Equal(RemoteSupportV3State.AwaitingConsent, (await Ask(start)).Session?.State);
            Assert.Equal(RemoteSupportV3Disposition.Duplicate, (await Ask(start)).Disposition);
            Assert.Null((await Ask(new GetRemoteSupportV3(key with { TenantId = key.TenantId + 1 }, open.Operator))).Session);
            Assert.Null((await Ask(new GetRemoteSupportV3(key, open.Operator with { LoginSession = "different-login" }))).Session);
            Assert.Null(await ((IRemoteSupportLifecycleStore)store).LoadAsync(key, token));

            var owner = Guid.NewGuid();
            var acquire = new RemoteSupportV3RelayChange(key, Guid.NewGuid(), owner, 0, RemoteSupportV3RelayAction.Acquire);
            Assert.Equal(RemoteSupportV3Disposition.Rejected, (await Ask(new ChangeRemoteSupportV3(acquire))).Disposition);
            var approve = new RemoteSupportV3AgentChange(key, Guid.NewGuid(), open.Agent, open.Target, RemoteSupportV3AgentAction.AllowView);
            var wrongTarget = approve with { Target = open.Target with { InventoryGeneration = open.Target.InventoryGeneration + 1 } };
            var wrongAgent = approve with { Agent = open.Agent with { ConnectionEpoch = open.Agent.ConnectionEpoch - 1 } };
            Assert.Equal(RemoteSupportV3Disposition.Rejected, (await Ask(new ChangeRemoteSupportV3(wrongTarget))).Disposition);
            Assert.Equal(RemoteSupportV3Disposition.Rejected, (await Ask(new ChangeRemoteSupportV3(wrongAgent))).Disposition);
            Assert.Equal(RemoteSupportV3State.Preparing, (await Ask(new ChangeRemoteSupportV3(approve))).Session?.State);
            var ready = approve with { RequestId = Guid.NewGuid(), Action = RemoteSupportV3AgentAction.Ready };
            Assert.Equal(RemoteSupportV3State.AwaitingFirstFrame, (await Ask(new ChangeRemoteSupportV3(ready))).Session?.State);
            var acquired = Assert.IsType<RemoteSupportV3Session>((await Ask(new ChangeRemoteSupportV3(acquire))).Session);
            Assert.Equal(RemoteSupportV3State.AwaitingFirstFrame, acquired.State);
            Assert.Equal(1, acquired.RouteEpoch);

            var requestControl = new RequestRemoteSupportV3Control(key, Guid.NewGuid(), owner, acquired.RouteEpoch, open.Operator);
            Assert.Equal(RemoteSupportV3Disposition.Rejected, (await Ask(new ChangeRemoteSupportV3(requestControl))).Disposition);
            var rendered = acquire with { RequestId = Guid.NewGuid(), Epoch = acquired.RouteEpoch, Action = RemoteSupportV3RelayAction.FirstRender };
            Assert.Equal(RemoteSupportV3Disposition.Rejected,
                (await Ask(new ChangeRemoteSupportV3(rendered with { Owner = Guid.NewGuid() }))).Disposition);
            Assert.Equal(RemoteSupportV3State.Viewing, (await Ask(new ChangeRemoteSupportV3(rendered))).Session?.State);
            var pending = Assert.IsType<RemoteSupportV3Session>((await Ask(new ChangeRemoteSupportV3(requestControl))).Session);
            Assert.False(Assert.IsType<RemoteSupportV3Controller>(pending.Controller).Granted);
            Assert.Equal(RemoteSupportV3Disposition.Rejected,
                (await Ask(new ChangeRemoteSupportV3(requestControl with { RequestId = Guid.NewGuid() }))).Disposition);

            var decide = new DecideRemoteSupportV3Control(key, Guid.NewGuid(), owner, acquired.RouteEpoch,
                requestControl.RequestId, open.Agent, open.Target, true);
            Assert.Equal(RemoteSupportV3Disposition.Rejected,
                (await Ask(new ChangeRemoteSupportV3(decide with { Target = wrongTarget.Target }))).Disposition);
            var controlling = Assert.IsType<RemoteSupportV3Session>((await Ask(new ChangeRemoteSupportV3(decide))).Session);
            var granted = Assert.IsType<RemoteSupportV3Controller>(controlling.Controller);
            Assert.True(granted.Granted);
            var expired = Assert.IsType<RemoteSupportV3Commit>(RemoteSupportV3Transitions.Expire(
                controlling with { Controller = granted with { ExpiresAtUtc = controlling.UpdatedAtUtc } },
                controlling.UpdatedAtUtc, policy));
            Assert.Null(expired.After.Controller);
            Assert.Equal(RemoteSupportV3State.Viewing, expired.After.State);
            Assert.Equal(controlling.Route, expired.After.Route);

            var disconnect = rendered with { RequestId = Guid.NewGuid(), Action = RemoteSupportV3RelayAction.Disconnect };
            var suspended = Assert.IsType<RemoteSupportV3Session>((await Ask(new ChangeRemoteSupportV3(disconnect))).Session);
            Assert.Equal(RemoteSupportV3State.Suspended, suspended.State);
            Assert.Null(suspended.Controller);
            var reconnect = ready with
            {
                RequestId = Guid.NewGuid(), Action = RemoteSupportV3AgentAction.Reconnect,
                Agent = new(Guid.NewGuid(), open.Agent.ConnectionEpoch + 1)
            };
            Assert.Equal(RemoteSupportV3State.AwaitingFirstFrame, (await Ask(new ChangeRemoteSupportV3(reconnect))).Session?.State);
            var replacement = acquire with { Owner = Guid.NewGuid(), RequestId = Guid.NewGuid(), Epoch = acquired.RouteEpoch };
            Assert.Equal(2, (await Ask(new ChangeRemoteSupportV3(replacement))).Session?.RouteEpoch);
            Assert.Equal(RemoteSupportV3Disposition.Rejected, (await Ask(new ChangeRemoteSupportV3(rendered))).Disposition);
            var stop = reconnect with { RequestId = Guid.NewGuid(), Action = RemoteSupportV3AgentAction.Stop };
            var ended = Assert.IsType<RemoteSupportV3Session>((await Ask(new ChangeRemoteSupportV3(stop))).Session);
            Assert.Equal(RemoteSupportV3State.Ended, ended.State);
            Assert.Equal("local_stop", ended.FailureCode);
            Assert.Null(ended.Route);
            Assert.Equal(RemoteSupportV3Disposition.Rejected, (await Ask(new ChangeRemoteSupportV3(replacement))).Disposition);

            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var audit = await db.RemoteSupportAuditEvents.OrderBy(row => row.AuditSequence)
                .Select(row => row.EventType).ToArrayAsync(token);
            Assert.Equal(["requested", "awaiting_consent", "view_consent_granted", "target_ready", "route_acquired",
                "first_render", "control_requested", "control_granted", "suspended", "reconnecting", "route_acquired", "ended"], audit);
        }
        finally
        {
            await system.Terminate();
        }
    }

    [Fact]
    public async Task Independent_requests_share_tenant_and_global_admission_limits()
    {
        var token = TestContext.Current.CancellationToken;
        await using var services = await CreateStoreAsync(token);
        var store = services.GetRequiredService<IRemoteSupportV3LifecycleStore>();
        var now = await store.GetTimeAsync(token);
        var policy = new RemoteSupportV3Policy(RemoteSupportAccessMode.ViewOnly);
        var tenant = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => store.OpenAsync(Candidate(Request(), now, policy), token)));
        Assert.Equal(RemoteSupportV3Session.MaximumActiveSessionsPerTenant,
            tenant.Count(result => result.Disposition == RemoteSupportV3Disposition.Applied));
        Assert.Equal(2, tenant.Count(result => result.Disposition == RemoteSupportV3Disposition.CapacityReached));

        var remaining = await Task.WhenAll(Enumerable.Range(50, 12)
            .Select(id => store.OpenAsync(Candidate(Request() with { TenantId = id }, now, policy), token)));
        Assert.Equal(RemoteSupportV3Session.MaximumActiveSessions - RemoteSupportV3Session.MaximumActiveSessionsPerTenant,
            remaining.Count(result => result.Disposition == RemoteSupportV3Disposition.Applied));
        Assert.Equal(6, remaining.Count(result => result.Disposition == RemoteSupportV3Disposition.CapacityReached));
        var admitted = tenant.First(result => result.Disposition == RemoteSupportV3Disposition.Applied).Session!;
        Assert.Equal(RemoteSupportV3Disposition.Duplicate, (await store.OpenAsync(admitted, token)).Disposition);

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal(1, await db.RemoteSupportSessions.Where(row => row.Id == admitted.Key.RemoteSupportSessionId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.State, nameof(RemoteSupportV3State.Viewing))
                .SetProperty(row => row.V3RouteOwner, Guid.NewGuid())
                .SetProperty(row => row.V3RouteEpoch, 1L)
                .SetProperty(row => row.V3RouteExpiresAtUtc, now.AddSeconds(-1)), token));
        var beyondCapacity = Candidate(Request() with { TenantId = 80 }, now, policy);
        Assert.Equal(RemoteSupportV3Disposition.CapacityReached, (await store.OpenAsync(beyondCapacity, token)).Disposition);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(25)]
    [Trait("category", "manual-integration")]
    public async Task Concurrent_lab_admission_reclaims_reservations(int attempts)
    {
        var token = TestContext.Current.CancellationToken;
        await using var services = await CreateStoreAsync(token);
        var store = services.GetRequiredService<IRemoteSupportV3LifecycleStore>();
        var now = await store.GetTimeAsync(token);
        var policy = new RemoteSupportV3Policy(RemoteSupportAccessMode.ViewOnly);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var results = await Task.WhenAll(Enumerable.Range(100, attempts).Select(async tenant =>
        {
            var started = sw.Elapsed;
            var result = await store.OpenAsync(Candidate(Request() with { TenantId = tenant }, now, policy), token);
            return (Result: result, Milliseconds: (sw.Elapsed - started).TotalMilliseconds);
        }));
        var admitted = Math.Min(attempts, RemoteSupportV3Session.MaximumActiveSessions);
        Assert.Equal(admitted, results.Count(row => row.Result.Disposition == RemoteSupportV3Disposition.Applied));
        Assert.Equal(attempts - admitted, results.Count(row => row.Result.Disposition == RemoteSupportV3Disposition.CapacityReached));
        var timings = results.Select(row => row.Milliseconds).Order().ToArray();
        var p50 = timings[(int)Math.Ceiling(timings.Length * .50) - 1];
        var p95 = timings[(int)Math.Ceiling(timings.Length * .95) - 1];
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"PostgreSQL admission only, attempts={attempts} admitted={admitted} p50_ms={p50:F2} p95_ms={p95:F2}");

        foreach (var result in results.Where(row => row.Result.Disposition == RemoteSupportV3Disposition.Applied))
        {
            var session = Assert.IsType<RemoteSupportV3Session>(result.Result.Session);
            var stop = new StopRemoteSupportV3(session.Key, Guid.NewGuid(), session.Operator);
            var ended = RemoteSupportV3Transitions.Apply(session, stop, await store.GetTimeAsync(token), policy);
            Assert.NotNull(ended);
            Assert.Equal(RemoteSupportV3Disposition.Applied, (await store.CommitAsync(ended, token)).Disposition);
        }
        var replacement = await store.OpenAsync(Candidate(Request() with { TenantId = 100 }, await store.GetTimeAsync(token), policy), token);
        Assert.Equal(RemoteSupportV3Disposition.Applied, replacement.Disposition);
    }

    [Fact]
    public async Task Concurrent_reservation_and_lifecycle_commit_each_have_one_winner()
    {
        var token = TestContext.Current.CancellationToken;
        await using var services = await CreateStoreAsync(token);
        var store = services.GetRequiredService<IRemoteSupportV3LifecycleStore>();
        var request = Request();
        var now = await store.GetTimeAsync(token);
        var policy = new RemoteSupportV3Policy(RemoteSupportAccessMode.ViewOnly);
        var first = Candidate(request, now, policy);
        var second = Candidate(request with { RequestId = Guid.NewGuid() }, now, policy);
        var opened = await Task.WhenAll(store.OpenAsync(first, token), store.OpenAsync(second, token));
        Assert.Single(opened, result => result.Disposition == RemoteSupportV3Disposition.TargetBusy);
        var winner = Assert.IsType<RemoteSupportV3Session>(
            Assert.Single(opened, result => result.Disposition == RemoteSupportV3Disposition.Applied).Session);

        var consent = new RemoteSupportV3AgentChange(winner.Key, Guid.NewGuid(), winner.Agent, winner.Target, RemoteSupportV3AgentAction.AllowView);
        var accepted = Assert.IsType<RemoteSupportV3Commit>(RemoteSupportV3Transitions.Apply(winner, consent, now, policy));
        var denied = Assert.IsType<RemoteSupportV3Commit>(RemoteSupportV3Transitions.Apply(winner,
            consent with { RequestId = Guid.NewGuid(), Action = RemoteSupportV3AgentAction.DenyView }, now, policy));
        Assert.Equal(RemoteSupportV3Disposition.Conflict,
            (await store.CommitAsync(accepted with { ApplyBeforeUtc = now }, token)).Disposition);
        var commits = await Task.WhenAll(store.CommitAsync(accepted, token), store.CommitAsync(denied, token));
        var resulting = Assert.IsType<RemoteSupportV3Session>(
            Assert.Single(commits, result => result.Disposition == RemoteSupportV3Disposition.Applied).Session);
        Assert.Single(commits, result => result.Disposition == RemoteSupportV3Disposition.Conflict);
        Assert.Equal(resulting.Revision, (await store.GetAsync(resulting.Key, token))?.Revision);
        var expiry = Assert.IsType<RemoteSupportV3Commit>(RemoteSupportV3Transitions.Expire(
            winner, winner.ConsentDeadlineUtc, policy));
        Assert.Equal(RemoteSupportV3State.Expired, expiry.After.State);
        Assert.Null(expiry.After.Route);

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal(3, await db.RemoteSupportAuditEvents.CountAsync(token));
    }

    private async Task<ServiceProvider> CreateStoreAsync(CancellationToken token)
    {
        var connection = await fixture.CreateOrchestratorDatabaseAsync(token);
        return new ServiceCollection()
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection))
            .AddNetRatelRemoteSupportLifecycle()
            .BuildServiceProvider();
    }

    private static OpenRemoteSupportV3 Request() =>
        new(41, Guid.NewGuid(), Guid.NewGuid(), new("operator-a", "login-a"),
            new(Guid.NewGuid(), 7), new(3, new string('A', 64), 4), "Display test");

    private sealed class TestPolicySource(Func<RemoteSupportV3Policy> current) : IRemoteSupportV3PolicySource
    {
        public Task<RemoteSupportV3Policy> ReadAsync(int tenantId, Guid agentId, CancellationToken cancellationToken) =>
            Task.FromResult(current());
    }

    private static RemoteSupportSessionKey Key(OpenRemoteSupportV3 request) =>
        new(request.TenantId, request.AgentId, AkkaRemoteSupportV3Authority.SessionId(request));

    private static RemoteSupportV3Session Candidate(OpenRemoteSupportV3 request, DateTimeOffset now, RemoteSupportV3Policy policy) =>
        new(Key(request), request.RequestId, request.Operator, request.Agent, request.Target, request.Reason,
            RemoteSupportV3State.AwaitingConsent, 2, now, now, now + policy.Lifetime, now + policy.ConsentTimeout);
}
