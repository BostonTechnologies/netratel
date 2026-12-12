using System.Net;
using System.Net.Http.Json;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class JobViewAcceptanceTests(ClientsManagementBrowserFixture browserFixture)
    : IClassFixture<ClientsManagementBrowserFixture>
{
    [Fact]
    public async Task Dense_tree_opens_the_job_overview_and_activity_reconciles_a_separate_execution()
    {
        var stream = new JobsRunFixtureStream();
        var active = JobsRunFixtureStream.Run with { Id = 81, StartedBy = "mcp-reviewed:fixture-automation" };
        var historical = JobsRunFixtureStream.Run with { Status = JobRunStatusDto.Succeeded, CompletedAtMicros = 12_000_000 };
        var foreign = active with { Id = 82, TenantId = 73 };
        var admitted = 0;
        var startedByView = 0;
        await using var host = await ClientsManagementFixtureHost.StartAsync(services => JobsWorkspaceFixture.Configure(services,
            jobView: true, stream: stream, runAccepted: _ => Interlocked.Increment(ref startedByView), history: _ =>
            {
                var items = Volatile.Read(ref admitted) == 0 ? new[] { historical, foreign } : [active, historical, foreign];
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new PagedJobRunsDto(items, items.Length)) });
            }));
        await using var context = await browserFixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1366, Height = 1000 }, ColorScheme = ColorScheme.Dark });
        await context.AddInitScriptAsync("localStorage.setItem('netratel.theme.preference', 'dark');");
        var page = await context.NewPageAsync();
        var evidence = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.GetFullPath("TestResults/playwright");
        Directory.CreateDirectory(evidence);

        await page.GotoAsync(host.BaseAddress + "/jobs");
        var row = page.GetByRole(AriaRole.Link, new() { Name = "Daily Linux Health Check Check disk usage and services.", Exact = true });
        var tree = page.GetByRole(AriaRole.List, new() { Name = "Job definitions", Exact = true });
        var tenant = tree.Locator(":scope > li").Filter(new()
        { Has = page.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex("^Visual fixture") }) });
        var monitoring = tenant.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex("^Monitoring") });
        await Assertions.Expect(monitoring).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(row).ToHaveCountAsync(0);
        await Assertions.Expect(tree.GetByRole(AriaRole.Link, new() { Name = "Synthetic workflow 05" })).ToBeVisibleAsync();
        await AssertJobCountAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "New Job", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByLabel("Tenant", new() { Exact = true })).ToHaveCountAsync(0);
        Assert.True((await tree.BoundingBoxAsync())!.Y < 180);
        await CaptureAsync("jobs-tree-collapsed");

        await page.GetByRole(AriaRole.Button, new() { Name = "Load more jobs" }).ClickAsync();
        await Assertions.Expect(monitoring).ToHaveAttributeAsync("aria-expanded", "false");
        var search = page.GetByLabel("Search jobs");
        await search.FillAsync("Daily Linux");
        await Assertions.Expect(row).ToBeVisibleAsync();
        await search.FillAsync("");
        await AssertJobCountAsync();
        await Assertions.Expect(monitoring).ToHaveAttributeAsync("aria-expanded", "false");
        await monitoring.ClickAsync();
        await Assertions.Expect(row).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Run Daily Linux Health Check", Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator(".jobs-run-dialog")).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
        await row.ClickAsync();

        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Daily Linux Health Check" })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Purpose" })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByText("Retain the full original description.", new() { Exact = false })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".job-documentation script")).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "Unsafe link" })).ToHaveAttributeAsync("href", "#");
        await Assertions.Expect(page.GetByText(new System.Text.RegularExpressions.Regex(@"^96[.,]7\s*%$"))).ToBeVisibleAsync();
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "job-view-overview.png"), Animations = ScreenshotAnimations.Disabled });
        await CaptureAsync("job-view-stats");
        var reload = await page.ReloadAsync();
        Assert.True(reload?.Ok == true, $"Job View deep link returned {reload?.Status}.");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Daily Linux Health Check" })).ToBeVisibleAsync();

        await page.GetByRole(AriaRole.Tab, new() { Name = "Activity", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "Run 9", Exact = true })).ToBeVisibleAsync();
        Interlocked.Exchange(ref admitted, 1);
        var activeRow = page.Locator("[data-run-id='81']");
        await Assertions.Expect(activeRow).ToContainTextAsync("Running", new() { Timeout = 12_000 });
        await Assertions.Expect(activeRow).ToContainTextAsync("MCP");
        await Assertions.Expect(page.Locator("[data-run-id='82']")).ToHaveCountAsync(0);
        await CaptureAsync("job-view-activity");
        await stream.PublishAsync(active with { CurrentStepOrdinal = 2 });
        await Assertions.Expect(activeRow).ToContainTextAsync("Step 2");
        await stream.PublishAsync(active with { Status = JobRunStatusDto.Succeeded, CompletedAtMicros = 8_000_000 });
        await Assertions.Expect(activeRow).ToContainTextAsync("Succeeded");
        await Assertions.Expect(page.Locator("#blazor-error-ui")).Not.ToBeVisibleAsync();
        Assert.Equal(0, Volatile.Read(ref startedByView));

        Task AssertJobCountAsync() => Assertions.Expect(page.GetByText("90 jobs", new() { Exact = false })).ToBeVisibleAsync();
        Task CaptureAsync(string name) => page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"{name}.png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
    }
}
