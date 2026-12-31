using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Infrastructure.Identity;
using NetRatel.Shared.Contracts;
using Xunit;

[Collection(ApiIntegrationCollection.Name)]
public sealed class ClusterOperationsTests(ApiFactory factory)
{
    private const string Root = "/api/v1/cluster/";
    [Fact]
    [Trait("category", "manual-integration")]
    public async Task Interactive_instance_administration_is_required_for_history_and_stream()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var host = factory.CreateRuntimeSibling(new Dictionary<string, string?> { ["NetRatelAkka:ActorSystemName"] = "ClusterObserver" });
        using var restricted = await host.CreateLocalUserClientAsync("observer@example.test", ApiFactory.LocalAdministratorPassword);
        using var admin = await host.CreateLocalAdministratorClientAsync();
        foreach (var path in new[] { "snapshot", "stream" })
        {
            using var denied = await restricted.GetAsync(Root + path, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        using var invalid = await admin.GetAsync(Root + "snapshot?minutes=999", deadline.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var stream = await admin.GetAsync(Root + "stream", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        stream.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType!.MediaType);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(deadline.Token));
        var first = await FrameAsync(reader, deadline.Token);
        Assert.False(first.Clustered);
        Assert.NotNull(first.Database);
        Assert.NotNull(first.Database.WalLevel);
        Assert.True(first.Database.MaxConnections > first.Database.Reserved);
        Assert.NotNull(first.History);
        Assert.Contains(first.Replicas, r => r.Id == first.Observer && r.DatabaseConnected);
        var second = await FrameAsync(reader, deadline.Token);
        Assert.True(second.Sequence > first.Sequence);
        Assert.Null(second.History);
        using var resume = await admin.GetAsync(Root + "stream?minutes=60", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        resume.EnsureSuccessStatusCode();
        using var resumed = new StreamReader(await resume.Content.ReadAsStreamAsync(deadline.Token));
        var resync = await FrameAsync(resumed, deadline.Token);
        Assert.NotNull(resync.History);
        Assert.True(resync.Sequence >= second.Sequence);

        // Rotate the account revision in the disposable identity store. Both
        // open streams must stop without delivering another privileged frame.
        await using var scope = host.Services.CreateAsyncScope();
        var identities = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var account = await identities.Users.SingleAsync(x => x.Email == ApiFactory.LocalAdministratorEmail, deadline.Token);
        account.AuthorizationRevision++;
        await identities.SaveChangesAsync(deadline.Token);
        await Assert.ThrowsAsync<EndOfStreamException>(() => FrameAsync(reader, deadline.Token));
        await Assert.ThrowsAsync<EndOfStreamException>(() => FrameAsync(resumed, deadline.Token));
    }

    private static async Task<ClusterSnapshot> FrameAsync(StreamReader reader, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            Assert.DoesNotContain("Password=", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("akka.tcp", line, StringComparison.OrdinalIgnoreCase);
            return JsonSerializer.Deserialize<ClusterSnapshot>(line.AsSpan(6), JsonSerializerOptions.Web)!;
        }
        throw new EndOfStreamException();
    }

    [Fact]
    [Trait("category", "manual-integration")]
    public async Task Three_real_members_exchange_pulses_and_survivors_remain_observable_after_leave()
    {
        static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var seed = FreePort();
        var name = "Operations" + Guid.NewGuid().ToString("N");
        ApiFactory Replica(int port) => factory.CreateRuntimeSibling(new Dictionary<string, string?>
        {
            ["NetRatelAkka:ActorSystemName"] = name,
            ["NetRatelAkka:Cluster:HostName"] = "127.0.0.1",
            ["NetRatelAkka:Cluster:Port"] = port.ToString(),
            ["NetRatelAkka:Cluster:SeedNodes:0"] = $"akka.tcp://{name}@127.0.0.1:{seed}",
            ["ClusterOperations:ExpectedReplicas"] = "3"
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        using var a = Replica(seed);
        using var client = await a.CreateLocalAdministratorClientAsync();
        using var b = Replica(FreePort());
        _ = b.Server;
        var original = await ObserveAsync(2);
        var port = FreePort();
        ReplicaSample previous;
        using (var c = Replica(port))
        {
            _ = c.Server;
            var joined = await ObserveAsync(3);
            previous = Assert.Single(joined.Replicas, r => original.Members.All(m => m.Id != r.Id));
        }
        await ObserveAsync(2);
        using var replacement = Replica(port);
        _ = replacement.Server;
        var restarted = await ObserveAsync(3, previous);
        Assert.Single(restarted.Members, m => m.Id == previous.Id);

        async Task<ClusterSnapshot> ObserveAsync(int expected, ReplicaSample? retired = null)
        {
            ClusterSnapshot? current = null;
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
            for (var i = 0; i < 40; i++)
            {
                using var response = await client.GetAsync(Root + "snapshot", deadline.Token);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                {
                    response.EnsureSuccessStatusCode();
                    current = await response.Content.ReadFromJsonAsync<ClusterSnapshot>(deadline.Token);
                    if (current!.Members.Length == expected && current.Members.All(m => m.Status == "Up" && !m.Unreachable &&
                        current.Replicas.Any(r => r.Id == m.Id && r.Fresh(current.At) && r.DatabaseConnected && r.Cpu.HasValue &&
                            r.Ready == true && r.Incarnation != retired?.Incarnation)))
                    {
                        Assert.Single(current.Members.Where(m => m.Leader));
                        Assert.NotNull(current.Database);
                        return current;
                    }
                }
                await poll.WaitForNextTickAsync(deadline.Token);
            }
            throw new Xunit.Sdk.XunitException(
                $"Expected {expected} ready members, got {current?.Members.Length} members and {current?.Replicas.Length} samples");
        }
    }
}
