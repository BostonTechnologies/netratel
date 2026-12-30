using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using NetRatel.Application.Presence;
using NetRatel.Shared.Contracts.Sensors;
using Xunit;

public sealed partial class AlpineOpenRcAcceptanceTests
{
    private static async Task VerifyDistributedSensorAsync(HttpClient admin, string client, ClientKey key, CancellationToken ct)
    {
        var network = client + "-probe";
        var target = client + "-target";
        // Only these two containers share the bridge. No host route or published port.
        await Docker(["network", "create", "--internal", "--opt",
            "com.docker.network.bridge.gateway_mode_ipv4=isolated", network], ct);
        try
        {
            await Docker(["network", "connect", network, client], ct);
            try
            {
                await Docker(["run", "--rm", "--init", "-d", "--network", network, "--name", target,
                    "alpine:3.22", "sh", "-c", "while true; do nc -l -p 8091 </dev/null >/dev/null; done"], ct);
                try
                {
                    var ip = IPAddress.Parse((await Docker(["inspect", "--format",
                        "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", target], ct)).Trim());
                    await ExerciseSensorAsync(admin, client, key, ip, ct);
                }
                finally { await Docker(["stop", "-t", "2", target], CancellationToken.None); }
            }
            finally { await Docker(["network", "disconnect", network, client], CancellationToken.None); }
        }
        finally { await Docker(["network", "rm", network], CancellationToken.None); }
    }

    private static async Task ExerciseSensorAsync(HttpClient admin, string client, ClientKey key, IPAddress address, CancellationToken ct)
    {
        var route = $"/api/v2/tenants/{key.TenantId}/sensors";
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        using (var server = new TcpClient())
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try { await server.ConnectAsync(address, 8091, timeout.Token); }
            catch (SocketException) { Assert.False(server.Connected); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Assert.True(timeout.IsCancellationRequested); }
            Assert.False(server.Connected);
        }
        async Task WaitForClientAsync()
        {
            while (true)
            {
                var clients = await admin.GetFromJsonAsync<SensorClientOption[]>($"{route}/clients?search={key.AgentId:D}", ct);
                if (clients!.Any(row => row.AgentId == key.AgentId && row.Available &&
                    (row.SupportedKinds & SensorLimits.Capability(SensorKind.Tcp)) != 0)) return;
                await timer.WaitForNextTickAsync(ct);
            }
        }

        async Task ApproveAsync(SensorSettings settings, string network)
        {
            using var proposed = await admin.PostAsJsonAsync($"{route}/target-approval?privateNetworks={Uri.EscapeDataString(network)}", settings, ct);
            proposed.EnsureSuccessStatusCode();
            var review = await proposed.Content.ReadFromJsonAsync<SensorTargetReview>(ct);
            var approval = Assert.IsType<SensorTargetApproval>(review!.SuggestedApproval);
            Assert.Equal(settings.Source, approval.Source);
            using var approved = await admin.PutAsJsonAsync($"{route}/target-policies/{Guid.NewGuid():D}",
                new SensorTargetPolicyWrite(0, approval), ct);
            approved.EnsureSuccessStatusCode();
        }

        await WaitForClientAsync();
        var settings = new SensorSettings("Private TCP fixture", new(SensorSourceKind.Client, key.AgentId),
            new TcpSensorTarget(address.ToString(), 8091), PollIntervalSeconds: 15) { Conditions = [] };
        await ApproveAsync(settings, $"{address}/32");
        using var saved = await admin.PostAsJsonAsync(route, settings, ct);
        saved.EnsureSuccessStatusCode();
        var original = Assert.IsType<SensorDefinition>(await saved.Content.ReadFromJsonAsync<SensorDefinition>(ct));
        var item = $"{route}/{original.SensorId:D}";
        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(3).ToString("O"));
        async Task<SensorSample> NextAsync(SensorDefinition definition, DateTimeOffset since)
        {
            while (true)
            {
                var history = await admin.GetFromJsonAsync<SensorHistoryPage>($"{item}/history?fromUtc={from}&toExclusiveUtc={to}", ct);
                var sample = history!.Items.FirstOrDefault(row => row.Trigger == SensorTrigger.Scheduled &&
                    row.DefinitionRevision == definition.Revision && row.SlotUtc >= since && row.Result.Outcome == SensorOutcome.Up);
                if (sample is not null)
                {
                    Assert.Equal(definition.Settings.Source, sample.Source);
                    Assert.Equal(SensorFailure.None, sample.Result.Failure);
                    Assert.True(sample.Result.Measurements.ConnectMilliseconds >= 0);
                    return sample;
                }
                await timer.WaitForNextTickAsync(ct);
            }
        }

        var before = await NextAsync(original, DateTimeOffset.MinValue);
        await Docker(["exec", client, "rc-service", "netratel-client", "restart"], ct);
        await WaitForClientAsync();
        var after = await NextAsync(original, DateTimeOffset.UtcNow);
        Assert.NotEqual(before.PollId, after.PollId);

        await using var local = new SensorProtocolFixture();
        await local.StartAsync(SensorProtocol.Tcp, ct);
        var onServer = settings with { Source = new(SensorSourceKind.Server), Target = local.Target };
        await ApproveAsync(onServer, local.Network);
        using var changed = await admin.PutAsJsonAsync(item, new SensorWrite(original.Revision, onServer), ct);
        changed.EnsureSuccessStatusCode();
        var updated = Assert.IsType<SensorDefinition>(await changed.Content.ReadFromJsonAsync<SensorDefinition>(ct));
        Assert.Equal(original.SensorId, updated.SensorId);
        Assert.Equal(original.Revision + 1, updated.Revision);
        Assert.Equal(onServer.Source, updated.Settings.Source);
        await NextAsync(updated, DateTimeOffset.MinValue);
        Assert.True(local.ReceivedRequest);
    }
}
