using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;
using Xunit;

[Trait("category", "manual-integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class SensorServerFixtureTests(ApiFactory factory)
{
    [Fact]
    public async Task Scheduled_HTTP_observations_raise_deduplicate_and_recover_the_same_occurrence()
    {
        var address = FixtureAddress();
        var status = 200;
        var endpoint = WebApplication.CreateSlimBuilder();
        endpoint.WebHost.ConfigureKestrel(server => server.Listen(address, 0));
        await using var synthetic = endpoint.Build();
        synthetic.MapGet("/health", () => Results.StatusCode(Volatile.Read(ref status)));
        await synthetic.StartAsync();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = lifetime.Token;
        var url = new Uri(synthetic.Urls.Single());
        var target = new HttpSensorTarget(new Uri(url, "/health").AbsoluteUri);
        string[] grants = [NetRatelPermissions.SensorRead, NetRatelPermissions.SensorManage,
            NetRatelPermissions.SensorRun, NetRatelPermissions.SensorTargetPolicyManage, NetRatelPermissions.MonitoringRead];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory, grants, grants, ct: ct);
        using var credential = authority.CredentialClient();
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors";
        var source = new SensorSource(SensorSourceKind.Server);
        var approval = new SensorTargetPolicyWrite(0,
            new(source, SensorProtocol.Http, url.Host, url.Port) { PrivateNetworks = [$"{address}/32"] });
        using var approved = await credential.PutAsJsonAsync($"{route}/target-policies/{Guid.NewGuid():D}", approval, ct);
        approved.EnsureSuccessStatusCode();

        var settings = new SensorSettings("Synthetic HTTP fixture", source, target, Enabled: false,
            PollIntervalSeconds: 15, TimeoutSeconds: 9);
        using var created = await credential.PostAsJsonAsync(route, settings, ct);
        created.EnsureSuccessStatusCode();
        var definition = Assert.IsType<SensorDefinition>(await created.Content.ReadFromJsonAsync<SensorDefinition>(ct));
        var item = $"{route}/{definition.SensorId:D}";
        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"));
        var range = $"?fromUtc={from}&toExclusiveUtc={to}";
        async Task<SensorHistoryPage> History() => (await credential.GetFromJsonAsync<SensorHistoryPage>(item + "/history" + range, ct))!;
        async Task<SensorAlertLink[]> Alerts() => (await credential.GetFromJsonAsync<SensorAlertLink[]>(item + "/alerts", ct))!;

        using var test = await credential.PostAsJsonAsync(route + "/test", settings, ct);
        test.EnsureSuccessStatusCode();
        Assert.Equal(SensorOutcome.Up, (await test.Content.ReadFromJsonAsync<SensorProbeResult>(ct))!.Outcome);
        Assert.Empty((await History()).Items);
        Assert.Empty(await Alerts());
        using var enabled = await credential.PostAsJsonAsync(item + "/resume", new SensorRevision(definition.Revision), ct);
        enabled.EnsureSuccessStatusCode();
        await EventuallyAsync(async () => (await History()).Items.Any(sample => sample.Result.Outcome == SensorOutcome.Up), ct);
        var metrics = (await credential.GetFromJsonAsync<SensorAvailabilityPoint[]>(item + "/availability" + range, ct))!;
        Assert.Contains(metrics, point => point.AvailabilityPercent == 100 && point.P95Milliseconds is not null);

        Volatile.Write(ref status, 503);
        await EventuallyAsync(async () => (await Alerts()).Length == 1, ct);
        var raised = Assert.Single(await Alerts());
        Assert.True((await History()).Items.Take(3).All(sample => sample.Result.Measurements.HttpStatus == 503));
        await EventuallyAsync(async () => (await History()).Items.Count(sample => sample.Result.Outcome == SensorOutcome.Down) >= 4, ct);
        Assert.Equal(raised.OccurrenceId, Assert.Single(await Alerts()).OccurrenceId);

        Volatile.Write(ref status, 200);
        await EventuallyAsync(async () => (await Alerts()).Length == 0, ct);
        Assert.All((await History()).Items.Take(2), sample => Assert.Equal(SensorOutcome.Up, sample.Result.Outcome));
        Volatile.Write(ref status, 503);
        await EventuallyAsync(async () => (await Alerts()).Length == 1, ct);
        Assert.NotEqual(raised.OccurrenceId, Assert.Single(await Alerts()).OccurrenceId);
        await synthetic.StopAsync(ct);
    }

    private static IPAddress FixtureAddress()
    {
        var privateAddresses = SensorAddressPolicy.FromConfiguration(["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"], [], []);
        return NetworkInterface.GetAllNetworkInterfaces().SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address).First(address => address.AddressFamily == AddressFamily.InterNetwork &&
                privateAddresses.AllowsAddress(address) && !IPAddress.IsLoopback(address));
    }

    private static async Task EventuallyAsync(Func<Task<bool>> ready, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (await ready()) return;
        }
        throw new InvalidOperationException("Sensor observation did not arrive.");
    }
}
