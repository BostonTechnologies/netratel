using System.Net;
using System.Net.Sockets;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Sharding;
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
[Trait("category", "manual-integration")]
public sealed class RemoteSupportV3ClusterAuthorityPostgresTests(PostgreSqlPersistenceFixture fixture)
{
    [Fact(Timeout = 90_000)]
    public async Task Three_authority_replicas_fence_an_expired_owner_and_recover_without_its_controller()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await fixture.CreateOrchestratorDatabaseAsync(ct);
        var clusterName = $"support-v3-{Guid.NewGuid():N}";
        await using var first = StartNode(clusterName, db);
        await WaitForMembersAsync(first.System, 1, ct);
        var request = new OpenRemoteSupportV3(41, Guid.NewGuid(), Guid.NewGuid(), new("operator", "login"),
            new(Guid.NewGuid(), 1), new(3, new string('A', 64), 1), "Synthetic authority recovery");
        var key = new RemoteSupportSessionKey(request.TenantId, request.AgentId, AkkaRemoteSupportV3Authority.SessionId(request));
        Assert.Equal(RemoteSupportV3State.AwaitingConsent,
            (await first.AskAsync(new OpenRemoteSupportV3ByKey(key, request), ct)).Session?.State);

        await using var second = StartNode(clusterName, db, first.Port);
        await using var third = StartNode(clusterName, db, first.Port);
        await Task.WhenAll(WaitForMembersAsync(first.System, 3, ct), WaitForMembersAsync(second.System, 3, ct),
            WaitForMembersAsync(third.System, 3, ct));

        var allowed = new RemoteSupportV3AgentChange(key, Guid.NewGuid(), request.Agent, request.Target, RemoteSupportV3AgentAction.AllowView);
        Assert.Equal(RemoteSupportV3State.Preparing,
            (await second.AskAsync(new ChangeRemoteSupportV3(allowed), ct)).Session?.State);
        var ready = allowed with { RequestId = Guid.NewGuid(), Action = RemoteSupportV3AgentAction.Ready };
        Assert.Equal(RemoteSupportV3State.AwaitingFirstFrame,
            (await third.AskAsync(new ChangeRemoteSupportV3(ready), ct)).Session?.State);

        var owner = Guid.NewGuid();
        var acquire = new RemoteSupportV3RelayChange(key, Guid.NewGuid(), owner, 0, RemoteSupportV3RelayAction.Acquire);
        var lease = Assert.IsType<RemoteSupportV3Route>((await first.AskAsync(new ChangeRemoteSupportV3(acquire), ct)).Session?.Route);
        var render = acquire with { Action = RemoteSupportV3RelayAction.FirstRender, RequestId = Guid.NewGuid(), Epoch = lease.Epoch };
        Assert.Equal(RemoteSupportV3State.Viewing, (await second.AskAsync(new ChangeRemoteSupportV3(render), ct)).Session?.State);
        var voice = new RemoteSupportVoiceChange(key, Guid.NewGuid(), owner, lease.Epoch, request.Operator,
            request.Agent, request.Target, Guid.NewGuid(), null);
        Assert.Equal(RemoteSupportV3Disposition.Applied,
            (await third.AskAsync(new ChangeRemoteSupportV3(voice), ct)).Disposition);
        var accepted = voice with { RequestId = Guid.NewGuid(), Signal = VoiceSignal.Accept };
        Assert.Equal(RemoteSupportV3Disposition.Applied,
            (await second.AskAsync(new ChangeRemoteSupportV3(accepted), ct)).Disposition);
        var control = new RequestRemoteSupportV3Control(key, Guid.NewGuid(), owner, lease.Epoch, request.Operator);
        Assert.Equal(RemoteSupportV3Disposition.Applied, (await third.AskAsync(new ChangeRemoteSupportV3(control), ct)).Disposition);
        var approval = new DecideRemoteSupportV3Control(key, Guid.NewGuid(), owner, lease.Epoch, control.RequestId,
            request.Agent, request.Target, true);
        Assert.True((await first.AskAsync(new ChangeRemoteSupportV3(approval), ct)).Session?.Controller?.Granted);

        await first.System.Terminate().WaitAsync(ct);
        await Task.WhenAll(WaitForMembersAsync(second.System, 2, ct), WaitForMembersAsync(third.System, 2, ct));
        using var expiry = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await second.Store.GetTimeAsync(ct) < lease.ExpiresAtUtc)
            Assert.True(await expiry.WaitForNextTickAsync(ct));

        var suspended = Assert.IsType<RemoteSupportV3Session>((await second.AskAsync(new GetRemoteSupportV3(key, request.Operator), ct)).Session);
        Assert.Equal(RemoteSupportV3State.Suspended, suspended.State);
        Assert.Null(suspended.Controller);
        var stale = render with { RequestId = Guid.NewGuid(), Action = RemoteSupportV3RelayAction.Renew };
        Assert.Equal(RemoteSupportV3Disposition.Rejected, (await third.AskAsync(new ChangeRemoteSupportV3(stale), ct)).Disposition);
        var replacementOwner = Guid.NewGuid();
        var replacement = acquire with { RequestId = Guid.NewGuid(), Owner = replacementOwner, Epoch = lease.Epoch };
        var reopened = Assert.IsType<RemoteSupportV3Session>((await third.AskAsync(new ChangeRemoteSupportV3(replacement), ct)).Session);
        Assert.Equal(RemoteSupportV3State.AwaitingFirstFrame, reopened.State);
        Assert.Equal(lease.Epoch + 1, reopened.RouteEpoch);
        Assert.Null(reopened.Controller);
        var late = voice with { RequestId = Guid.NewGuid(), Signal = VoiceSignal.Ready };
        Assert.Equal(RemoteSupportV3Disposition.Rejected,
            (await third.AskAsync(new ChangeRemoteSupportV3(late), ct)).Disposition);
        Assert.Equal(RemoteSupportV3Disposition.Rejected,
            (await second.AskAsync(new ChangeRemoteSupportV3(approval with { RequestId = Guid.NewGuid() }), ct)).Disposition);
    }

    private static Node StartNode(string name, string connection, int? seedPort = null)
    {
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var config = ConfigurationFactory.ParseString($$"""
            akka {
              actor.provider = "Akka.Cluster.ClusterActorRefProvider, Akka.Cluster"
              remote.dot-netty.tcp.hostname = "127.0.0.1"
              remote.dot-netty.tcp.port = {{port}}
              cluster.seed-nodes = ["akka.tcp://{{name}}@127.0.0.1:{{seedPort ?? port}}"]
              cluster.downing-provider-class = "Akka.Cluster.SBR.SplitBrainResolverProvider, Akka.Cluster"
              cluster.split-brain-resolver.stable-after = 5s
              cluster.sharding.state-store-mode = ddata
              loglevel = WARNING
            }
            """);
        var services = new ServiceCollection().AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection))
            .AddNetRatelRemoteSupportLifecycle().BuildServiceProvider();
        var store = services.GetRequiredService<IRemoteSupportV3LifecycleStore>();
        var system = ActorSystem.Create(name, config);
        var entity = RemoteSupportSessionActor.V3Props(store, new Policy(), TimeSpan.FromSeconds(5), clustered: true);
        var region = ClusterSharding.Get(system).Start(RemoteSupportV3MessageExtractor.RegionName, entity,
            ClusterShardingSettings.Create(system), new RemoteSupportV3MessageExtractor());
        return new Node(system, services, system.ActorOf(RemoteSupportSessionRouterActor.V3Props(region, entity)), store, port);
    }

    private static async Task WaitForMembersAsync(ActorSystem system, int count, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (Cluster.Get(system).State.Members.Count(member => member.Status == MemberStatus.Up) != count)
            Assert.True(await tick.WaitForNextTickAsync(deadline.Token));
    }

    private sealed record Node(ActorSystem System, ServiceProvider Services, IActorRef Router, IRemoteSupportV3LifecycleStore Store,
        int Port) : IAsyncDisposable
    {
        public Task<RemoteSupportV3Result> AskAsync(RemoteSupportV3Envelope change, CancellationToken ct) =>
            Router.Ask<RemoteSupportV3Result>(change, TimeSpan.FromSeconds(25), ct);

        public async ValueTask DisposeAsync()
        {
            await System.Terminate();
            await Services.DisposeAsync();
        }
    }

    private sealed class Policy : IRemoteSupportV3PolicySource
    {
        public Task<RemoteSupportV3Policy> ReadAsync(int tenantId, Guid agentId, CancellationToken cancellationToken) =>
            Task.FromResult(new RemoteSupportV3Policy(RemoteSupportAccessMode.AttendedControl) { RouteLease = TimeSpan.FromSeconds(8) });
    }
}
