extern alias NativeClient;

using System.Net;
using System.Net.Http.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Akka.Configuration;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;
using Xunit;
using NativeSensorGateway = NativeClient::NetRatel.Client.Service.Gateway.AgentSensorGatewayClient;

[Trait("category", "manual-integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class SensorOnboardingProtocolTests(ApiFactory factory)
{
    [Theory]
    [InlineData(SensorProtocol.Http, SensorSourceKind.Server)]
    [InlineData(SensorProtocol.Https, SensorSourceKind.Server)]
    [InlineData(SensorProtocol.Tcp, SensorSourceKind.Server)]
    [InlineData(SensorProtocol.Dns, SensorSourceKind.Server)]
    [InlineData(SensorProtocol.Icmp, SensorSourceKind.Server)]
    [InlineData(SensorProtocol.Tls, SensorSourceKind.Server)]
    [InlineData(SensorProtocol.Http, SensorSourceKind.Client)]
    [InlineData(SensorProtocol.Https, SensorSourceKind.Client)]
    [InlineData(SensorProtocol.Tcp, SensorSourceKind.Client)]
    [InlineData(SensorProtocol.Dns, SensorSourceKind.Client)]
    [InlineData(SensorProtocol.Icmp, SensorSourceKind.Client)]
    [InlineData(SensorProtocol.Tls, SensorSourceKind.Client)]
    public async Task Fresh_target_can_be_reviewed_tested_saved_polled_and_edited(SensorProtocol protocol, SensorSourceKind location)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = lifetime.Token;
        await using var destination = new SensorProtocolFixture();
        await destination.StartAsync(protocol, ct);
        await using var branded = factory.CreateRuntimeSibling(new Dictionary<string, string?>
        { ["Branding:SiteUrl"] = "https://" + SensorProtocolFixture.QueryHost });
        string[] grants = [NetRatelPermissions.SensorRead];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(branded, grants, grants, ct: ct);
        using var administrator = await authority.Host.CreateLocalAdministratorClientAsync();
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors";

        await using var native = location == SensorSourceKind.Client ? await ConnectNativeAsync(authority, ct) : null;
        var source = new SensorSource(location, native?.AgentId);
        if (native is not null)
        {
            var advertised = await WaitAsync(async () =>
                (await administrator.GetFromJsonAsync<SensorClientOption[]>($"{route}/clients?search={native.AgentId:D}", ct))!
                .SingleOrDefault(client => client.Available), ct);
            Assert.NotEqual(0u, advertised.SupportedKinds & SensorLimits.Capability(SensorValidation.Endpoint(destination.Target).Kind));
        }
        var settings = new SensorSettings("First-use fixture", source, destination.Target, TimeoutSeconds: 20) { Conditions = [] };
        var reviewPath = $"{route}/target-approval?privateNetworks={Uri.EscapeDataString(destination.Network)}";
        Assert.Empty((await administrator.GetFromJsonAsync<SensorTargetPolicyDefinition[]>(route + "/target-policies", ct))!);
        using var reviewed = await administrator.PostAsJsonAsync(reviewPath, settings, ct);
        var review = await ReplyAsync<SensorTargetReview>(reviewed, ct);
        Assert.False(review.Approved);
        var approval = Assert.IsType<SensorTargetApproval>(review.SuggestedApproval);
        var endpoint = SensorValidation.Endpoint(settings.Target);
        Assert.Equal((source, protocol, endpoint.Host, endpoint.Port), (approval.Source, approval.Protocol, approval.Host, approval.Port));
        Assert.Equal((settings.Target as DnsSensorTarget)?.Resolver, approval.DnsResolver);
        Assert.Equal(destination.Network, Assert.Single(approval.PrivateNetworks));
        Assert.Empty((await administrator.GetFromJsonAsync<SensorTargetPolicyDefinition[]>(route + "/target-policies", ct))!);
        Assert.False(destination.ReceivedRequest);
        using var denied = await administrator.PostAsJsonAsync(route + "/test", settings, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.False(destination.ReceivedRequest);

        var policyId = Guid.NewGuid();
        var policyRoute = $"{route}/target-policies/{policyId:D}";
        using var approved = await administrator.PutAsJsonAsync(policyRoute, new SensorTargetPolicyWrite(0, approval), ct);
        var policy = await ReplyAsync<SensorTargetPolicyDefinition>(approved, ct);
        using var test = await administrator.PostAsJsonAsync(route + "/test", settings, ct);
        AssertMeasurements(protocol, await ReplyAsync<SensorProbeResult>(test, ct));
        using var saved = await administrator.PostAsJsonAsync(route, settings, ct);
        var created = await ReplyAsync<SensorDefinition>(saved, ct);
        var item = $"{route}/{created.SensorId:D}";
        var persisted = Assert.IsType<SensorDefinition>(await administrator.GetFromJsonAsync<SensorDefinition>(item, ct));
        Assert.Equal(settings.Target, persisted.Settings.Target);
        Assert.Equal(source, persisted.Settings.Source);
        Assert.Empty(persisted.Settings.Conditions);
        var currentPolicy = Assert.Single((await administrator.GetFromJsonAsync<SensorTargetPolicyDefinition[]>(route + "/target-policies", ct))!);
        Assert.Equal((policyId, policy.Revision, approval.DnsResolver), (currentPolicy.PolicyId, currentPolicy.Revision, currentPolicy.Approval.DnsResolver));
        Assert.Equal(destination.Network, Assert.Single(currentPolicy.Approval.PrivateNetworks));

        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"));
        var history = $"{item}/history?fromUtc={from}&toExclusiveUtc={to}";
        using var run = await administrator.PostAsJsonAsync(item + "/run", new SensorRevision(created.Revision), ct);
        run.EnsureSuccessStatusCode();
        var sample = await WaitAsync(async () => (await administrator.GetFromJsonAsync<SensorHistoryPage>(history, ct))!
            .Items.FirstOrDefault(row => row.Result.Outcome != SensorOutcome.Unknown), ct);
        Assert.Equal(source, sample.Source);
        Assert.Equal(created.Revision, sample.DefinitionRevision);
        AssertMeasurements(protocol, sample.Result);

        using var readReview = await administrator.PostAsJsonAsync(route + "/target-approval", persisted.Settings, ct);
        Assert.True((await ReplyAsync<SensorTargetReview>(readReview, ct)).Approved);
        using var edited = await administrator.PutAsJsonAsync(item,
            new SensorWrite(created.Revision, persisted.Settings with { Name = "Edited fixture", Enabled = false }), ct);
        var updated = await ReplyAsync<SensorDefinition>(edited, ct);
        Assert.Equal(created.Revision + 1, updated.Revision);
        Assert.Equal("Edited fixture", updated.Settings.Name);
        Assert.Equal(settings.Target, updated.Settings.Target);
        Assert.Contains((await administrator.GetFromJsonAsync<SensorHistoryPage>(history, ct))!.Items, row => row.PollId == sample.PollId);
    }

    [Theory]
    [InlineData(SensorProtocol.Tcp)]
    [InlineData(SensorProtocol.Dns)]
    [InlineData(SensorProtocol.Icmp)]
    [InlineData(SensorProtocol.Tls)]
    public async Task Tenant_operator_can_reuse_reviewed_endpoint_and_read_a_scheduled_measurement(SensorProtocol protocol)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = lifetime.Token;
        await using var destination = new SensorProtocolFixture();
        await destination.StartAsync(protocol, ct);
        await using var branded = factory.CreateRuntimeSibling(new Dictionary<string, string?>
        { ["Branding:SiteUrl"] = "https://" + SensorProtocolFixture.QueryHost });
        string[] grants = [NetRatelPermissions.SensorRead, NetRatelPermissions.SensorRun, NetRatelPermissions.SensorManage];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(branded, grants, grants, ct: ct);
        using var administrator = await authority.Host.CreateLocalAdministratorClientAsync();
        var tenantOperator = authority.LocalAccount;
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors";
        var settings = new SensorSettings("Scheduled fixture", new(SensorSourceKind.Server), destination.Target,
            PollIntervalSeconds: 15, TimeoutSeconds: 9) { Conditions = [] };
        var reviewPath = $"{route}/target-approval?privateNetworks={Uri.EscapeDataString(destination.Network)}";
        using var blocked = await tenantOperator.PostAsJsonAsync(reviewPath, settings, ct);
        var review = await ReplyAsync<SensorTargetReview>(blocked, ct);
        Assert.False(review.Approved);
        Assert.Null(review.SuggestedApproval);
        Assert.Equal("sensor_target_approval_permission_required", review.Reason);
        using var proposal = await administrator.PostAsJsonAsync(reviewPath, settings, ct);
        var approval = Assert.IsType<SensorTargetApproval>((await ReplyAsync<SensorTargetReview>(proposal, ct)).SuggestedApproval);
        Assert.False(destination.ReceivedRequest);
        Assert.Equal(destination.Network, Assert.Single(approval.PrivateNetworks));
        using var approved = await administrator.PutAsJsonAsync($"{route}/target-policies/{Guid.NewGuid():D}",
            new SensorTargetPolicyWrite(0, approval), ct);
        approved.EnsureSuccessStatusCode();
        using var accepted = await tenantOperator.PostAsJsonAsync(route + "/target-approval", settings, ct);
        Assert.True((await ReplyAsync<SensorTargetReview>(accepted, ct)).Approved);
        using var test = await tenantOperator.PostAsJsonAsync(route + "/test", settings, ct);
        AssertMeasurements(protocol, await ReplyAsync<SensorProbeResult>(test, ct));

        using var saved = await administrator.PostAsJsonAsync(route, settings, ct);
        var created = await ReplyAsync<SensorDefinition>(saved, ct);
        Assert.Equal(settings.Target, created.Settings.Target);
        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"));
        var history = $"{route}/{created.SensorId:D}/history?fromUtc={from}&toExclusiveUtc={to}";
        var sample = await WaitAsync(async () => (await tenantOperator.GetFromJsonAsync<SensorHistoryPage>(history, ct))!
            .Items.FirstOrDefault(row => row.Trigger == SensorTrigger.Scheduled), ct);
        Assert.Equal(settings.Source, sample.Source);
        Assert.Equal(created.Revision, sample.DefinitionRevision);
        AssertMeasurements(protocol, sample.Result);
    }

    [Fact]
    public async Task Tls_fixture_rejects_an_untrusted_chain_and_records_expiry()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = lifetime.Token;
        await using var destination = new SensorProtocolFixture();
        await destination.StartAsync(SensorProtocol.Tls, ct, trustCertificate: false);
        var source = new SensorSource(SensorSourceKind.Server);
        var target = Assert.IsType<TlsSensorTarget>(destination.Target);
        var approval = new SensorTargetApproval(source, SensorProtocol.Tls, target.Host, target.Port)
        { PrivateNetworks = [destination.Network] };
        var result = await new SensorProbeRunner(TimeProvider.System).RunAsync(
            new("Untrusted fixture", source, target), approval,
            SensorAddressPolicy.FromConfiguration(approval.PrivateNetworks, [], []), null, _ => Task.FromResult(true), ct);
        Assert.Equal((SensorOutcome.Down, SensorFailure.TlsUntrusted), (result.Outcome, result.Failure));
        Assert.True(result.Measurements.CertificateDaysRemaining > 0);
    }

    private static async Task<T> ReplyAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}");
        return (await response.Content.ReadFromJsonAsync<T>(ct))!;
    }

    private static void AssertMeasurements(SensorProtocol protocol, SensorProbeResult result)
    {
        Assert.Equal((SensorOutcome.Up, SensorFailure.None), (result.Outcome, result.Failure));
        Assert.True(result.Measurements.TotalMilliseconds >= 0);
        switch (protocol)
        {
            case SensorProtocol.Http or SensorProtocol.Https: Assert.Equal(200, result.Measurements.HttpStatus); break;
            case SensorProtocol.Tcp: Assert.True(result.Measurements.ConnectMilliseconds >= 0); break;
            case SensorProtocol.Dns: Assert.Equal(1, result.Measurements.DnsAnswers); break;
            case SensorProtocol.Icmp: Assert.True(result.Measurements.RoundTripMilliseconds >= 0); break;
            case SensorProtocol.Tls:
                Assert.True(result.Measurements.ConnectMilliseconds >= 0);
                Assert.True(result.Measurements.CertificateDaysRemaining > 0);
                Assert.True(result.Measurements.CertificateExpiresAtUtc > DateTimeOffset.UtcNow);
                break;
        }
    }

    private static async Task<T> WaitAsync<T>(Func<Task<T?>> read, CancellationToken ct) where T : class
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        do
        {
            if (await read() is { } value) return value;
        }
        while (await timer.WaitForNextTickAsync(ct));
        throw new InvalidOperationException("The expected sensor observation did not arrive.");
    }

    private static async Task<NativeSession> ConnectNativeAsync(CurrentPermissionApiFixture authority, CancellationToken ct)
    {
        var host = authority.Host;
        var id = Guid.NewGuid();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Agents.Add(new()
            {
                Id = id, TenantId = authority.TenantId, Name = "Sensor fixture Client", IsEnabled = true,
                Status = AgentStatus.Active, CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }

        var channel = GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions { HttpHandler = host.Server.CreateHandler() });
        var token = host.CreateAgentBearerToken(authority.TenantId, id);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var presence = new AgentGateway.AgentGatewayClient(channel)
            .Connect(new Metadata { { "Authorization", $"Bearer {token}" } }, cancellationToken: lifetime.Token);
        try
        {
            await presence.RequestStream.WriteAsync(new AgentFrame
            {
                ProtocolVersion = NetRatelAkkaOptions.ProtocolVersion, TenantId = authority.TenantId, ClientId = id.ToString("D"),
                ConnectionId = Guid.NewGuid().ToString("D"), OperationId = Guid.NewGuid().ToString("D"),
                Hello = new ConnectHello { AgentVersion = "sensor-fixture" }
            }, ct);
            Assert.True(await presence.ResponseStream.MoveNext(ct));
            var accepted = presence.ResponseStream.Current;
            Assert.NotNull(accepted.Connected);
            await HeartbeatAsync(presence, accepted, 1, ct);
            var client = new NativeSensorGateway(new() { Endpoint = "https://localhost" }, "sensor-fixture", Console.WriteLine);
            var work = Task.WhenAll(
                MaintainPresenceAsync(presence, accepted, lifetime.Token),
                client.RunForPresenceSessionAsync(new AgentSensorGateway.AgentSensorGatewayClient(channel),
                    new(authority.TenantId, id, accepted.ConnectionEpoch, Guid.Parse(accepted.ConnectionId)), token, lifetime.Token));
            return new(id, channel, presence, work, lifetime);
        }
        catch
        {
            await lifetime.CancelAsync();
            lifetime.Dispose();
            presence.Dispose();
            channel.Dispose();
            throw;
        }
    }

    private static async Task MaintainPresenceAsync(AsyncDuplexStreamingCall<AgentFrame, GatewayFrame> presence,
        GatewayFrame accepted, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(accepted.Connected.HeartbeatIntervalSeconds));
        ulong sequence = 1;
        while (await timer.WaitForNextTickAsync(ct))
            await HeartbeatAsync(presence, accepted, ++sequence, ct);
    }

    private static async Task HeartbeatAsync(AsyncDuplexStreamingCall<AgentFrame, GatewayFrame> presence,
        GatewayFrame accepted, ulong sequence, CancellationToken ct)
    {
        await presence.RequestStream.WriteAsync(new AgentFrame
        {
            ProtocolVersion = NetRatelAkkaOptions.ProtocolVersion, TenantId = accepted.TenantId, ClientId = accepted.ClientId,
            ConnectionEpoch = accepted.ConnectionEpoch, ConnectionId = accepted.ConnectionId,
            OperationId = Guid.NewGuid().ToString("D"), Sequence = sequence, Heartbeat = new PresenceHeartbeat()
        }, ct);
        Assert.True(await presence.ResponseStream.MoveNext(ct));
        Assert.NotNull(presence.ResponseStream.Current.HeartbeatAccepted);
    }

    private sealed class NativeSession(Guid id, GrpcChannel channel, AsyncDuplexStreamingCall<AgentFrame, GatewayFrame> presence,
        Task work, CancellationTokenSource lifetime) : IAsyncDisposable
    {
        public Guid AgentId { get; } = id;

        public async ValueTask DisposeAsync()
        {
            await lifetime.CancelAsync();
            try { await work; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            catch (RpcException error) when (lifetime.IsCancellationRequested && error.StatusCode == StatusCode.Cancelled) { return; }
            finally
            {
                presence.Dispose();
                channel.Dispose();
                lifetime.Dispose();
            }
        }
    }
}
