using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts;
using NetRatel.Web.Services.Access;
using NetRatel.Web.Services.SoftwareInventory;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class OperationsWorkspaceTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(1920, 914, false)]
    [InlineData(1366, 768, true)]
    [InlineData(390, 844, true)]
    [InlineData(390, 844, false)]
    public async Task Jobs_and_cluster_adapt_to_available_content_width(int width, int height, bool dark)
    {
        var evidence = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.GetFullPath("TestResults/playwright");
        Directory.CreateDirectory(evidence);
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height },
            HasTouch = width == 390, ColorScheme = dark ? ColorScheme.Dark : ColorScheme.Light });
        var theme = dark ? "dark" : "light";
        await context.AddInitScriptAsync($"localStorage.setItem('netratel.theme.preference', '{theme}');");
        var page = await context.NewPageAsync();
        await using var jobs = await ClientsManagementFixtureHost.StartAsync(services => JobsWorkspaceFixture.Configure(services, jobView: true));
        await page.GotoAsync(jobs.BaseAddress + "/jobs/42");
        await page.Locator(".job-stats-metrics").WaitForAsync();
        await Capture("job", ".job-view");
        await page.GetByRole(AriaRole.Tab, new() { Name = "Activity" }).ClickAsync();
        await Assertions.Expect(page.Locator(".job-activity")).ToBeVisibleAsync();
        await using var cluster = await ClientsManagementFixtureHost.StartAsync(services =>
            services.AddSingleton<IHttpClientFactory>(new ClusterTransport()));
        await page.GotoAsync(cluster.BaseAddress + "/settings/cluster");
        await page.Locator(".nodes .node").Last.WaitForAsync();
        if (width < 600) await page.GetByTestId("mobile-overflow").ClickAsync();
        else await page.GetByRole(AriaRole.Button, new() { Name = "Settings", Exact = true }).ClickAsync();
        await page.GetByText("Cluster", new() { Exact = true }).Last.ClickAsync();
        var other = page.Locator(".node").Last;
        await other.FocusAsync();
        await Assertions.Expect(other).ToHaveAttributeAsync("aria-pressed", "true");
        await Capture("cluster", ".cluster");
        await page.GetByLabel("Performance metric").SelectOptionAsync("Memory");
        await page.GetByRole(AriaRole.Button, new() { Name = "1h", Exact = true }).ClickAsync();
        await Assertions.Expect(other).ToContainTextAsync("Unreachable");
        await Assertions.Expect(page.Locator(".overview")).ToContainTextAsync("Diagnostics unavailable");
        await Assertions.Expect(page.Locator(".overview")).ToContainTextAsync("1 / 2");
        await page.Locator(".legend").PressAsync("ArrowLeft");
        await Assertions.Expect(page.Locator(".legend time")).ToContainTextAsync("UTC");
        await page.EvaluateAsync("Object.defineProperty(document, 'visibilityState', {configurable:true, value:'hidden'}); document.dispatchEvent(new Event('visibilitychange'))");
        await Assertions.Expect(page.Locator(".state")).ToHaveTextAsync("Suspended");
        await page.EvaluateAsync("delete document.visibilityState; document.dispatchEvent(new Event('visibilitychange'))");
        await Assertions.Expect(page.Locator(".state")).ToHaveTextAsync("Live");
        await page.GetByRole(AriaRole.Button, new() { Name = "24h", Exact = true }).ClickAsync();
        await Assertions.Expect(other).ToContainTextAsync("Stale");
        await Assertions.Expect(page.Locator(".overview")).ToContainTextAsync("1 reporting");
        await page.GetByRole(AriaRole.Button, new() { Name = "15m", Exact = true }).ClickAsync();
        await Assertions.Expect(other).ToContainTextAsync("Ready");
        await page.GetByLabel("Pause updates").ClickAsync();
        await page.GetByLabel("Resume updates").ClickAsync();
        await Assertions.Expect(page.Locator(".state")).ToHaveTextAsync("Live");
        await Assertions.Expect(other).ToHaveAttributeAsync("aria-pressed", "true");
        await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();

        async Task Capture(string name, string selector)
        {
            await page.EvaluateAsync("window.scrollTo(0, 0)");
            await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"{name}-{width}-{theme}.png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
            Assert.True(await page.Locator(selector).EvaluateAsync<bool>("el => { const p = el.parentElement, s = getComputedStyle(p); return Math.abs(el.offsetWidth - p.clientWidth + parseFloat(s.paddingLeft) + parseFloat(s.paddingRight)) <= 1; }"));
            Assert.False(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth > innerWidth"));
        }
    }

    [Theory]
    [InlineData(1440)]
    [InlineData(390)]
    public async Task Fleet_heading_is_stationary(int width)
    {
        await using var host = await ClientsManagementFixtureHost.StartAsync(s =>
            s.AddScoped<ISoftwareInventoryApiService, SoftwareInventoryApiService>());
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = 844 } });
        var page = await context.NewPageAsync();
        var evidence = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.GetFullPath("TestResults/playwright");
        Directory.CreateDirectory(evidence);
        var points = new List<string>();
        foreach (var route in new[] { "clients", "tenants", "clients/mgmt", "software-inventory" })
        {
            await page.GotoAsync(host.BaseAddress + "/" + route);
            await page.Locator(".fleet-tabs a[aria-current=page]").WaitForAsync();
            if (route == "clients/mgmt") await page.GetByTestId("automation-settings-button").WaitForAsync();
            var title = page.Locator(".fleet-header h1");
            var point = await title.EvaluateAsync<string>("e => {const r=e.getBoundingClientRect(); return [r.x,r.y,r.height].join(',');}");
            points.Add(point);
            await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"fleet-{route.Replace('/', '-')}-{width}.png"), Animations = ScreenshotAnimations.Disabled });
            if (route == "clients/mgmt")
            {
                await page.GetByTestId("retention-settings-button").ClickAsync();
                var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Artifact retention" });
                await Assertions.Expect(dialog.GetByText("Preview retention")).ToBeVisibleAsync();
                await dialog.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
                await Assertions.Expect(dialog).Not.ToBeVisibleAsync();
            }
            await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
        }
        await File.WriteAllLinesAsync(Path.Combine(evidence, $"fleet-{width}.txt"), points);
        Assert.Single(points.Distinct());
    }

    [Fact]
    public async Task Restricted_users_have_no_cluster_navigation_or_direct_access()
    {
        await using var host = await ClientsManagementFixtureHost.StartAsync(services =>
            services.AddSingleton<IAccessAdministrationApiService>(new FixtureAccessAdministrationApiService(true)));
        var page = await browser.Browser.NewPageAsync();
        try
        {
            await page.GotoAsync(host.BaseAddress + "/settings/cluster");
            await page.GetByText("Only instance administrators can inspect this cluster.").WaitForAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Settings", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("a[href='/settings/cluster'],.nodes")).ToHaveCountAsync(0);
        }
        finally { await page.CloseAsync(); }
    }

    private sealed class LiveFrame(byte[] data) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length) return await new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class ClusterTransport : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new("https://example.test/") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            ReplicaSample Node(string id, int cpu, int agents) => new(id, Guid.NewGuid().ToString("N"), now, "1.2.3",
                null, null, 276000, true, true, 3.1, agents, 3, 12, "Forwarded recently", 0, 1, 2, 30, cpu,
                4, 1800000000, 4294967296, 399000000, 0, 6400, 2345, 0, 22, 0, 7, 32, 0,
                new(4, 2, 10, 0, 0, 0, 1, 2, 8, 150, 2048, 2147483648));
            ReplicaSample[] nodes = [Node("api-north", 28, 16), Node("api-south", 21, 12)];
            var history = nodes.SelectMany((r, i) => Enumerable.Range(0, 90).Where(j => i == 0 || j is < 42 or > 53)
                .Select(j => new ReplicaPoint(r.Id, now.AddSeconds(-10 * (89-j)), r.Cpu + Math.Sin(j/5d+i)*6 + Math.Cos(j/2d)*2,
                    r.WorkingSet, 23, 3, 12, 1900000000, 4500))).ToArray();
            var frame = new ClusterSnapshot(1, now, "Operations lab", true, 2, null, nodes[0].Id,
                nodes.Select((n, i) => new ClusterMember(n.Id, "Up", false, i == 0, ["gateway"], true)).ToArray(), nodes,
                new(now, "16", false, 0, null, 1900000000, 18, 80, 3, 0, 0, true, 13, 2, 2200000, 4, 3, 1, 14, "replica"),
                [new(now, nodes[1].Id, "Observation received", false), new(now.AddMinutes(-3), nodes[1].Id, "Telemetry stale", true)], history);
            // Exercise independent failure states as new subscriptions arrive.
            if (request.RequestUri?.Query == "?minutes=60")
            {
                frame.Members[1] = frame.Members[1] with { Unreachable = true };
                frame = frame with { Database = null };
            }
            if (request.RequestUri?.Query == "?minutes=1440")
                frame.Replicas[1] = frame.Replicas[1] with { At = now.AddMinutes(-1) };
            var data = "data: " + JsonSerializer.Serialize(frame, JsonSerializerOptions.Web) + "\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = request.RequestUri!.AbsolutePath.EndsWith("/snapshot", StringComparison.Ordinal)
                ? JsonContent.Create(frame) : new StreamContent(new LiveFrame(Encoding.UTF8.GetBytes(data))) });
        }
    }
}
