using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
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
        using var administrator = await authority.Host.CreateLocalAdministratorClientAsync();
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors";
        var source = new SensorSource(SensorSourceKind.Server);
        var settings = new SensorSettings("Synthetic HTTP fixture", source, target, Enabled: false,
            PollIntervalSeconds: 15, TimeoutSeconds: 9) { Conditions = [] };
        using var missingReview = await administrator.PostAsJsonAsync(route + "/target-approval", settings, ct);
        missingReview.EnsureSuccessStatusCode();
        Assert.Equal(new SensorTargetReview(false) { Reason = "sensor_private_network_approval_required" },
            await missingReview.Content.ReadFromJsonAsync<SensorTargetReview>(ct));
        using var denied = await administrator.PostAsJsonAsync(route + "/test", settings, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("sensor_target_policy_required",
            (await denied.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString());
        var approval = new SensorTargetPolicyWrite(0,
            new(source, SensorProtocol.Http, url.Host, url.Port) { PrivateNetworks = [$"{address}/32"] });
        using var approved = await administrator.PutAsJsonAsync($"{route}/target-policies/{Guid.NewGuid():D}", approval, ct);
        approved.EnsureSuccessStatusCode();
        using var reviewed = await administrator.PostAsJsonAsync(route + "/target-approval", settings, ct);
        reviewed.EnsureSuccessStatusCode();
        Assert.Equal(new SensorTargetReview(true), await reviewed.Content.ReadFromJsonAsync<SensorTargetReview>(ct));

        using var test = await administrator.PostAsJsonAsync(route + "/test", settings, ct);
        test.EnsureSuccessStatusCode();
        var observation = Assert.IsType<SensorProbeResult>(await test.Content.ReadFromJsonAsync<SensorProbeResult>(ct));
        Assert.Equal(SensorOutcome.Up, observation.Outcome);
        Assert.Equal(200, observation.Measurements.HttpStatus);
        using var created = await administrator.PostAsJsonAsync(route, settings, ct);
        created.EnsureSuccessStatusCode();
        var definition = Assert.IsType<SensorDefinition>(await created.Content.ReadFromJsonAsync<SensorDefinition>(ct));
        Assert.Empty(definition.Settings.Conditions);
        var item = $"{route}/{definition.SensorId:D}";
        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"));
        var range = $"?fromUtc={from}&toExclusiveUtc={to}";
        async Task<SensorHistoryPage> History() => (await administrator.GetFromJsonAsync<SensorHistoryPage>(item + "/history" + range, ct))!;
        async Task<SensorAlertLink[]> Alerts() => (await administrator.GetFromJsonAsync<SensorAlertLink[]>(item + "/alerts", ct))!;

        Assert.Empty((await History()).Items);
        Assert.Empty(await Alerts());
        using var enabled = await administrator.PostAsJsonAsync(item + "/resume", new SensorRevision(definition.Revision), ct);
        enabled.EnsureSuccessStatusCode();
        var running = Assert.IsType<SensorDefinition>(await enabled.Content.ReadFromJsonAsync<SensorDefinition>(ct));
        await EventuallyAsync(async () => (await History()).Items.Any(sample => sample.Result.Outcome == SensorOutcome.Up), ct);
        Assert.Empty(await Alerts());
        var metrics = (await administrator.GetFromJsonAsync<SensorAvailabilityPoint[]>(item + "/availability" + range, ct))!;
        Assert.Contains(metrics, point => point.AvailabilityPercent == 100 && point.P95Milliseconds is not null);
        using var addAlert = await administrator.PutAsJsonAsync(item, new SensorWrite(running.Revision, running.Settings with
        {
            Conditions = [new(SensorValidation.DefaultConditionId, "Availability")]
        }), ct);
        addAlert.EnsureSuccessStatusCode();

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
