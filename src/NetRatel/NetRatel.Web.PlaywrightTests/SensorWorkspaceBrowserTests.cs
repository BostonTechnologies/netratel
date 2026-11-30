using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Web.Services.Monitoring;
using Xunit;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("category", "manual-integration")]
public sealed class SensorWorkspaceBrowserTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(1366, 920, "light", 1)]
    [InlineData(390, 844, "dark", 1)]
    [InlineData(1920, 1080, "light", 2)]
    public async Task List_editor_and_detail_reflow_and_preserve_tenant_context(int width, int height, string theme, int zoom)
    {
        await using var fixture = await ClientsManagementFixtureHost.StartAsync(services =>
            services.AddScoped(_ => new SensorApiClient(new SensorFixtureFactory())));
        await using var context = await browser.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            ColorScheme = theme == "dark" ? ColorScheme.Dark : ColorScheme.Light
        });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await Assertions.Expect(page.GetByTestId("signals-workspace-tabs").GetByText("Sensors")).ToHaveAttributeAsync("aria-current", "page");
        await Assertions.Expect(page.Locator(".sensor-table tbody tr")).ToHaveCountAsync(4);
        await Assertions.Expect(page.Locator(".sensor-summary button").First).ToHaveAttributeAsync("aria-pressed", "true");
        var mobile = await page.GetByTestId("mobile-overflow").IsVisibleAsync();
        await page.GetByTestId(mobile ? "mobile-overflow" : "theme-preference-menu").ClickAsync();
        await page.GetByTestId($"{(mobile ? "mobile-theme-option" : "theme-option")}-{theme}").ClickAsync();
        await page.Locator($"html[data-netratel-theme='{theme}']").WaitForAsync();
        if (zoom == 2) await page.EvaluateAsync("() => document.documentElement.style.zoom = '2'");
        await AssertFitsAsync(page);
        await CaptureAsync(page, "list");

        var create = page.GetByRole(AriaRole.Button, new() { Name = "New sensor", Exact = true });
        await create.FocusAsync();
        await Assertions.Expect(create).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "New sensor", Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Next", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByLabel("URL", new() { Exact = true })).ToBeVisibleAsync();
        await AssertFitsAsync(page);
        await CaptureAsync(page, "editor");
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();

        await page.GetByRole(AriaRole.Link, new() { Name = "Storefront health", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Poll diagnostics" })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "View sensor alerts" })).ToHaveAttributeAsync(
            "href", new System.Text.RegularExpressions.Regex("tenantId=17&source=Sensors"));
        await AssertFitsAsync(page);
        await CaptureAsync(page, "detail");
        await page.GetByTestId("sensor-tenant").SelectOptionAsync("18");
        await Assertions.Expect(page).ToHaveURLAsync(fixture.BaseAddress + "/sensors?tenantId=18");
        await Assertions.Expect(page.GetByText("Storefront health", new() { Exact = true })).ToHaveCountAsync(0);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=18&sensorId=" + SensorFixtureFactory.SensorId, new()
            { WaitUntil = WaitUntilState.DOMContentLoaded });
        await Assertions.Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("unavailable in this tenant");
        await Assertions.Expect(page.GetByText("Storefront health", new() { Exact = true })).ToHaveCountAsync(0);
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());

        async Task CaptureAsync(IPage view, string scenario)
        {
            if (Environment.GetEnvironmentVariable("NETRATEL_SENSOR_SCREENSHOTS") is not { Length: > 0 } folder) return;
            Directory.CreateDirectory(folder);
            await view.ScreenshotAsync(new()
            {
                Path = Path.Combine(folder, $"sensors-{scenario}-{width}-{theme}-zoom{100 * zoom}.png"),
                Animations = ScreenshotAnimations.Disabled
            });
        }
    }

    private static async Task AssertFitsAsync(IPage page) =>
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth + 1"));

    private sealed class SensorFixtureFactory : IHttpClientFactory
    {
        internal static readonly Guid SensorId = new("71d574fa-949f-46ce-bbda-52953336ddb1");
        public HttpClient CreateClient(string name) => new(new SyntheticSensors()) { BaseAddress = new("http://fixtures.example.test") };

        private sealed class SyntheticSensors : HttpMessageHandler
        {
            private static readonly DateTimeOffset Time = new(2026, 11, 28, 9, 47, 0, TimeSpan.Zero);
            private static readonly SensorSource Server = new(SensorSourceKind.Server);
            private static readonly SensorSource Client = new(SensorSourceKind.Client, new Guid("d82c2787-2d74-4695-a24d-c60d64e82c14"));
            private static readonly SensorProbeResult Healthy = new(SensorOutcome.Up, SensorFailure.None,
                new(TotalMilliseconds: 31.8, HttpStatus: 200, ResponseBytes: 103));
            private static readonly SensorProbeResult Failed = new(SensorOutcome.Down, SensorFailure.UnexpectedStatus,
                new(TotalMilliseconds: 47.2, HttpStatus: 503));
            private static readonly SensorListItem[] Rows =
            [
                new(SensorId, 2, "Storefront health", SensorKind.Http, Server, "https://health.example.test:443",
                    SensorState.Up, ["storefront"], Time, Healthy, Time.AddMinutes(1), SensorOutcome.Up, Time, Availability24Hours: 99.1),
                new(new("71d574fa-949f-46ce-bbda-52953336ddb2"), 1, "Warehouse API", SensorKind.Http, Client, "http://warehouse.example.test:8080",
                    SensorState.Down, ["internal"], Time, Failed, Time.AddMinutes(1), SensorOutcome.Down, Time, "Warehouse watcher", 96.3),
                new(new("71d574fa-949f-46ce-bbda-52953336ddb3"), 1, "Internal DNS", SensorKind.Dns, Client, "dns://warehouse.example.test:53",
                    SensorState.Unknown, [], Time, new(SensorOutcome.Unknown, SensorFailure.ExecutorUnavailable, new()),
                    Time.AddMinutes(1), SensorOutcome.Up, Time.AddMinutes(-1), "Warehouse watcher", 100),
                new(new("71d574fa-949f-46ce-bbda-52953336ddb4"), 3, "Partner certificate", SensorKind.Tls, Server, "tls://partner.example.test:443",
                    SensorState.Paused, [], null, null, null, null, null)
            ];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!;
                var path = uri.AbsolutePath;
                object? value;
                if (path == "/api/v2/sensors/tenants") value = new SensorTenant[] { new(17, "Example operations"), new(18, "Example warehouse") };
                else if (path.EndsWith("/permissions", StringComparison.Ordinal)) value = new SensorPermissions(true, true, true);
                else if (!path.Contains("/17/", StringComparison.Ordinal)) value = path.EndsWith("/sensors", StringComparison.Ordinal)
                    ? new SensorListPage([], 0, 0, 20) : path.EndsWith("/summary", StringComparison.Ordinal) ? Array.Empty<SensorStateCount>() : null;
                else if (path.EndsWith("/summary", StringComparison.Ordinal))
                    value = Rows.GroupBy(row => row.State).Select(group => new SensorStateCount(group.Key, group.Count())).ToArray();
                else if (path.EndsWith("/alerts", StringComparison.Ordinal))
                    value = new SensorAlertLink[] { new(new("66061446-54e5-4854-a3bf-aacb78aaab32"), "Availability",
                        MonitoringPhase.Recovering, new("923b674e-5727-4969-b406-b4d6b83eb0ef"), "https://support.example.test/incidents/fixture-17") };
                else if (path.EndsWith("/history", StringComparison.Ordinal))
                    value = new SensorHistoryPage([new(Guid.NewGuid(), 2, Server, SensorTrigger.Scheduled, Time, Time, Time, Healthy)], null);
                else if (path.EndsWith("/availability", StringComparison.Ordinal))
                    value = Enumerable.Range(-19, 20).Select(index => new SensorAvailabilityPoint(Time.AddHours(index), Time.AddHours(index + 1),
                        30, index is -5 or -4 ? 27 : 30, index == -5 ? 3 : 0, 25 + index * .25, 45 + index * .5)).ToArray();
                else if (path.EndsWith("/" + SensorId.ToString("D"), StringComparison.Ordinal))
                    value = new SensorDefinition(17, SensorId, 2, 1,
                        new("Storefront health", Server, new HttpSensorTarget("https://health.example.test/status"))
                        {
                            Tags = ["storefront"], Conditions = [new(new("0aa0cb51-00a0-472a-a01a-8bf27a2a3a34"), "Availability")]
                        },
                        Rows[0].TargetLabel, Time.AddDays(-2), Time.AddHours(-1));
                else if (path.EndsWith("/sensors", StringComparison.Ordinal))
                {
                    var query = QueryHelpers.ParseQuery(uri.Query);
                    var rows = query.TryGetValue("search", out var search)
                        ? Rows.Where(row => row.Name.Contains(search.ToString(), StringComparison.OrdinalIgnoreCase)).ToArray() : Rows;
                    value = new SensorListPage(rows, rows.Length, 0, 20);
                }
                else value = null;
                return Task.FromResult(value is null ? new HttpResponseMessage(HttpStatusCode.NotFound) :
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value, value.GetType()) });
            }
        }
    }
}
