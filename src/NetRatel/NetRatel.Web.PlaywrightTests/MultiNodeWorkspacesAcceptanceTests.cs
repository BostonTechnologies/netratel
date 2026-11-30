using Microsoft.Playwright;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class MultiNodeWorkspacesAcceptanceTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(1366, 900, 0, false, 1)]
    [InlineData(390, 844, 1, true, 1)]
    [InlineData(1366, 900, 5, false, 2)]
    [InlineData(1366, 900, 10, true, 1)]
    public async Task Run_inputs_precede_and_node_output_nests_below_its_owner(int width, int height, int inputCount, bool scheduled, int zoom)
    {
        var due = DateTimeOffset.UnixEpoch.AddHours(1);
        var run = JobsRunFixtureStream.Run with
        {
            StartedBy = scheduled ? "scheduler:cron" : "synthetic-operator",
            Scheduling = scheduled ? new(3, due, due.AddSeconds(1), due.AddSeconds(2)) : null,
            InputsJson = null,
            Options = Enumerable.Range(1, inputCount).Select(index => new JobRunOptionDto($"arg-{index}",
                index == 1 ? "[REDACTED]" : new string('x', 180), $"@option.arg-{index}@")).ToArray()
        };
        await using var fixture = await ClientsManagementFixtureHost.StartAsync(services =>
            JobsWorkspaceFixture.Configure(services, multiNode: true, recordedRun: run));
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        await OpenAsync(page, fixture, "/jobs/42/runs/9", width);
        if (zoom == 2)
        {
            var cdp = await context.NewCDPSessionAsync(page);
            await cdp.SendAsync("Emulation.setDeviceMetricsOverride", new()
            { ["width"] = width / zoom, ["height"] = height / zoom, ["deviceScaleFactor"] = zoom, ["mobile"] = false });
        }

        await Assertions.Expect(page.Locator(".job-run-header + .job-run-overview")).ToBeVisibleAsync();
        var details = page.GetByRole(AriaRole.Region, new() { Name = "Run details and inputs" });
        var related = page.GetByRole(AriaRole.Region, new() { Name = "Related automation resources" });
        var detailsBox = (await details.BoundingBoxAsync())!;
        var relatedBox = (await related.BoundingBoxAsync())!;
        if (width >= 1280 && zoom == 1) Assert.True(relatedBox.X >= detailsBox.X + detailsBox.Width);
        else Assert.True(relatedBox.Y >= detailsBox.Y + detailsBox.Height);
        var summary = details.Locator(".job-run-inputs > summary");
        await summary.FocusAsync();
        await summary.PressAsync("Enter");
        await Assertions.Expect(summary.Locator("..")).ToHaveAttributeAsync("open", "");
        await Assertions.Expect(details.Locator(".job-run-options tbody tr")).ToHaveCountAsync(inputCount);
        if (inputCount > 0)
            Assert.True(await details.GetByRole(AriaRole.Region, new() { Name = "Captured run inputs" })
                .EvaluateAsync<bool>("e => e.clientHeight <= Math.min(innerHeight * 0.30, 224) + 1"));
        if (scheduled) await Assertions.Expect(details.GetByText("Dispatch lag")).ToBeVisibleAsync();

        var nodes = page.Locator(".job-run-node-panel");
        await Assertions.Expect(nodes).ToHaveCountAsync(5);
        for (var index = 0; index < 2; index++)
        {
            var node = nodes.Nth(index);
            var header = node.Locator(":scope > .mud-expand-panel-header");
            await header.FocusAsync();
            await header.PressAsync("Enter");
            var steps = node.Locator(".node-run-step");
            await Assertions.Expect(steps).ToHaveCountAsync(2);
            await Assertions.Expect(steps.Nth(0)).ToContainTextAsync("Ordered step 1");
            await Assertions.Expect(steps.Nth(1)).ToContainTextAsync("Ordered step 2");
            var output = node.Locator(".node-run-output").First;
            await Assertions.Expect(output).ToBeVisibleAsync();
            var headerBox = (await header.BoundingBoxAsync())!;
            Assert.True((await steps.First.BoundingBoxAsync())!.X > headerBox.X);
            Assert.True((await output.BoundingBoxAsync())!.X > headerBox.X);
        }
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth + 1"));
        await CaptureAsync(page, $"run-inputs-{inputCount}-{width}-zoom{zoom * 100}");
    }

    [Theory]
    [InlineData(1366, 900, "light", 1d)]
    [InlineData(1366, 900, "dark", 1d)]
    [InlineData(1920, 1080, "light", 1d)]
    [InlineData(768, 1024, "light", 1d)]
    [InlineData(390, 844, "dark", 1d)]
    [InlineData(320, 740, "light", 1d)]
    [InlineData(1366, 900, "light", 2d)]
    public async Task Group_job_and_hostname_run_workspaces_retain_readable_sections_and_isolated_output(
        int width, int height, string theme, double scale)
    {
        ExecutionGroupWriteDto? saved = null;
        await using var fixture = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            NewTaskWorkspaceFixture.AddServices(services);
            new ScriptLibraryWorkspaceFixture().Register(services);
            JobsWorkspaceFixture.Configure(services, 0, multiNode: true, groupSaved: group => saved = group);
        });
        await using var context = await browser.Browser.NewContextAsync(new()
        { ViewportSize = new() { Width = width, Height = height }, HasTouch = width <= 768 });
        await context.AddInitScriptAsync($"localStorage.setItem('netratel.theme.preference', '{theme}');");
        if (scale == 2d) await context.AddInitScriptAsync("document.addEventListener('DOMContentLoaded', () => document.documentElement.style.zoom = '2');");
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(20_000);

        await OpenAsync(page, fixture, "/tenants", width);
        await page.GetByRole(AriaRole.Button, new() { Name = "Manage Visual fixture", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Edit Tenant", Exact = true }).ClickAsync();
        var tenant = page.Locator(".tenant-editor-dialog");
        await tenant.GetByLabel("Tenant name", new() { Exact = true }).WaitForAsync();
        await SectionAsync(tenant, "Tenant section", "HA Groups");
        await tenant.GetByRole(AriaRole.Button, new() { Name = "Edit HA Group Five-node group", Exact = true }).ClickAsync();
        await tenant.GetByRole(AriaRole.Button, new() { Name = "View and edit nodes", Exact = true }).ClickAsync();
        await Assertions.Expect(tenant.Locator(".node-picker-chip")).ToHaveCountAsync(5);
        Assert.Contains("Offline", await tenant.GetByRole(AriaRole.Button, new() { Name = "Select lab-node-05", Exact = true }).GetAttributeAsync("title"));
        await tenant.GetByLabel("Group name", new() { Exact = true }).FillAsync("Reviewed five-node group");
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(tenant).ToBeVisibleAsync();
        if (width >= 768) await page.Mouse.ClickAsync(2, 2);
        await Assertions.Expect(tenant.GetByLabel("Group name", new() { Exact = true })).ToHaveValueAsync("Reviewed five-node group");
        await tenant.GetByRole(AriaRole.Button, new() { Name = "Save group", Exact = true }).ScrollIntoViewIfNeededAsync();
        await tenant.GetByRole(AriaRole.Button, new() { Name = "Save group", Exact = true }).ClickAsync();
        await Assertions.Expect(tenant.GetByText("Group saved · 5 members", new() { Exact = false })).ToBeVisibleAsync();
        Assert.NotNull(saved);
        Assert.Equal(5, saved.AgentIds.Distinct().Count());
        await Assertions.Expect(tenant.GetByRole(AriaRole.Button, new() { Name = "Cancel tenant changes", Exact = true })).ToBeInViewportAsync(new() { Ratio = 1 });
        await Assertions.Expect(tenant.GetByRole(AriaRole.Button, new() { Name = "Save tenant changes", Exact = true })).ToBeInViewportAsync(new() { Ratio = 1 });
        if (width <= 390)
        {
            var bounds = (await tenant.BoundingBoxAsync())!;
            Assert.InRange(bounds.Y, -1, 1);
            Assert.InRange(bounds.Height, height - 2, height + 2);
        }
        await CaptureAsync(page, $"groups-{width}-{theme}-scale{scale}");
        await tenant.GetByRole(AriaRole.Button, new() { Name = "Cancel tenant changes", Exact = true }).ClickAsync();

        await OpenAsync(page, fixture, "/jobs", width);
        await page.GetByRole(AriaRole.Button, new() { Name = "Edit Nightly backup", Exact = true }).ClickAsync();
        var editor = page.Locator(".jobs-edit-dialog");
        await editor.GetByLabel("Job Name", new() { Exact = false }).WaitForAsync();
        await editor.EvaluateAsync("async element => { for (let current = element; current; current = current.parentElement) await Promise.all(current.getAnimations().map(animation => animation.finished)); }");
        var editorBounds = (await editor.BoundingBoxAsync())!;
        Assert.InRange(editorBounds.Width, width - 32 * scale - 4, width + 2);
        Assert.InRange(editorBounds.Height, height - 32 * scale - 4, height + 2);
        if (width <= 959 || width < height)
        {
            Assert.InRange(editorBounds.Width, width - 2, width + 2);
            Assert.InRange(editorBounds.Height, height - 2, height + 2);
        }
        foreach (var section in new[] { "Definition", "Targets", "Execution", "Steps", "Parameters", "Schedule" })
        {
            await SectionAsync(editor, "Job section", section);
            var sectionBounds = (await editor.BoundingBoxAsync())!;
            Assert.InRange(Math.Abs(sectionBounds.Width - editorBounds.Width), 0, 2);
            Assert.InRange(Math.Abs(sectionBounds.Height - editorBounds.Height), 0, 2);
        }
        await SectionAsync(editor, "Job section", "Targets");
        await editor.GetByRole(AriaRole.Button, new() { Name = "Preview targets", Exact = true }).ClickAsync();
        await Assertions.Expect(editor.GetByText("Nodes (5)", new() { Exact = false }).First).ToBeVisibleAsync();
        await editor.GetByRole(AriaRole.Combobox, new() { Name = "Target source", Exact = true }).ClickAsync();
        await page.Locator(".mud-popover-open").GetByText("Node filter", new() { Exact = true }).ClickAsync();
        await editor.GetByLabel("Node filter expression", new() { Exact = true }).FillAsync("tags: TestSystem");
        await editor.GetByRole(AriaRole.Button, new() { Name = "Preview targets", Exact = true }).ClickAsync();
        await Assertions.Expect(editor.Locator(".job-target-preview-chips .mud-chip")).ToHaveCountAsync(5);
        await SectionAsync(editor, "Job section", "Execution");
        await editor.GetByLabel("Thread Count", new() { Exact = true }).FillAsync("100");
        await editor.GetByText("Continue on remaining nodes, then fail the run", new() { Exact = true }).ClickAsync();
        await Assertions.Expect(editor.GetByRole(AriaRole.Tabpanel, new() { Name = "Execution", Exact = true }).GetByText("5 targets · configured 100 · up to 5 active", new() { Exact = false })).ToBeVisibleAsync();
        await editor.GetByLabel("Thread Count", new() { Exact = true }).FocusAsync();
        await page.Keyboard.PressAsync("Tab");
        Assert.True(await editor.EvaluateAsync<bool>("e => e.contains(document.activeElement)"));
        await CaptureAsync(page, $"jobs-execution-{width}-{theme}-scale{scale}");
        await editor.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
        await Assertions.Expect(editor).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Tab, new() { Name = "Recent Runs", Exact = true }).ClickAsync();
        var recent = page.Locator(".jobs-runs-table .mud-table-body .mud-table-row");
        await Assertions.Expect(recent).ToHaveCountAsync(1);
        await Assertions.Expect(recent).ToBeVisibleAsync();
        if (width >= 1280 && scale == 1d) Assert.InRange((await recent.BoundingBoxAsync())!.Height, 20, 44);
        await CaptureAsync(page, $"recent-runs-{width}-{theme}-scale{scale}");

        await OpenAsync(page, fixture, "/jobs/42/runs/9", width);
        await Assertions.Expect(page.Locator(".job-run-node-panel")).ToHaveCountAsync(5);
        var panels = page.Locator(".job-run-node-panel");
        var firstHeader = panels.First.Locator(":scope > .mud-expand-panel-header");
        var headerBounds = (await firstHeader.BoundingBoxAsync())!;
        Assert.InRange(headerBounds.Height, 20 * scale, (width <= 768 ? 50 : 42) * scale);
        var expandBounds = (await firstHeader.Locator(".mud-expand-panel-icon").BoundingBoxAsync())!;
        var nameBounds = (await firstHeader.Locator("strong").BoundingBoxAsync())!;
        Assert.True(expandBounds.X < nameBounds.X, "The compact expansion control belongs on the left.");
        await panels.Nth(0).Locator(":scope > .mud-expand-panel-header").ClickAsync();
        await Assertions.Expect(panels.Nth(0).GetByText("lab-node-01: isolated output", new() { Exact = false })).ToBeVisibleAsync();
        await panels.Nth(1).Locator(":scope > .mud-expand-panel-header").ClickAsync();
        await Assertions.Expect(panels.Nth(1).GetByText("lab-node-02: isolated output", new() { Exact = false })).ToBeVisibleAsync();
        Assert.DoesNotContain("lab-node-02: isolated output", await panels.Nth(0).InnerTextAsync());
        Assert.DoesNotContain("lab-node-01: isolated output", await panels.Nth(1).InnerTextAsync());
        await Assertions.Expect(page.GetByText("Follow selected node", new() { Exact = true })).ToBeVisibleAsync();
        var visibleText = await page.GetByTestId("app-main-content").InnerTextAsync();
        Assert.DoesNotContain("ExplicitNodes", visibleText);
        Assert.DoesNotContain("Native execution #", visibleText);
        await CaptureAsync(page, $"runs-hostnames-{width}-{theme}-scale{scale}");
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }

    [Theory]
    [InlineData(1366, 900, 300, false)]
    [InlineData(390, 844, 300, false)]
    [InlineData(1366, 900, 30, true)]
    public async Task Run_resolves_without_a_preview_step_and_chip_selection_scrolls_without_losing_targets(
        int width, int height, int nodeCount, bool haGroup)
    {
        RunJobRequest? accepted = null;
        await using var fixture = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            NewTaskWorkspaceFixture.AddServices(services);
            new ScriptLibraryWorkspaceFixture().Register(services);
            JobsWorkspaceFixture.Configure(services, 0, multiNode: true, nodeCount: nodeCount, haGroup: haGroup,
                runAccepted: request => accepted = request);
        });
        await using var context = await browser.Browser.NewContextAsync(new()
        { ViewportSize = new() { Width = width, Height = height }, HasTouch = width <= 768 });
        var page = await context.NewPageAsync(); page.SetDefaultTimeout(20_000);
        await OpenAsync(page, fixture, "/jobs", width);
        await page.GetByRole(AriaRole.Button, new() { Name = "Run Nightly backup", Exact = true }).ClickAsync();
        var dialog = page.Locator(".jobs-run-dialog");
        var expected = haGroup ? 2 : 300;
        await Assertions.Expect(dialog.GetByText($"Nodes ({expected})", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Start Run", Exact = true })).ToBeEnabledAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Preview invocation targets", Exact = true })).ToHaveCountAsync(0);
        Assert.Null(accepted);
        await dialog.GetByRole(AriaRole.Button, new() { Name = "View and edit nodes", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.Locator(".node-picker-chip")).ToHaveCountAsync(expected);
        var last = dialog.GetByRole(AriaRole.Button, new() { Name = haGroup ? "Select lab-node-02" : "Select spare-node-300", Exact = true });
        await last.ScrollIntoViewIfNeededAsync();
        var region = dialog.GetByRole(AriaRole.Region, new() { Name = "Selectable nodes", Exact = true });
        if (!haGroup)
        {
            Assert.True(await region.EvaluateAsync<bool>("element => element.scrollHeight > element.clientHeight && element.scrollTop > 0"));
            Assert.InRange((await region.BoundingBoxAsync())!.Height, 30, 332);
        }
        await last.ClickAsync();
        await Assertions.Expect(dialog.GetByText($"Nodes ({expected - 1})", new() { Exact = true })).ToBeVisibleAsync();
        var start = dialog.GetByRole(AriaRole.Button, new() { Name = "Start Run", Exact = true });
        await Assertions.Expect(start).ToBeEnabledAsync();
        await CaptureAsync(page, $"run-chip-selection-{width}-pool{expected}");
        await start.ClickAsync();
        await page.WaitForURLAsync("**/jobs/42/runs/9");
        Assert.NotNull(accepted); Assert.Equal(expected - 1, accepted.SelectedTargetAgentIds!.Count);
        Assert.Equal(64, accepted.ExpectedTargetPlanDigest!.Length);
        Assert.DoesNotContain(Guid.Parse($"4886c6c0-e486-4f59-a006-{(haGroup ? 2 : 300):000000000000}"), accepted.SelectedTargetAgentIds);
    }

    private static async Task SectionAsync(ILocator dialog, string switcherLabel, string name)
    {
        await dialog.WaitForAsync();
        var switcher = dialog.GetByLabel(switcherLabel, new() { Exact = true });
        await switcher.WaitForAsync(new() { State = WaitForSelectorState.Attached });
        if (await switcher.IsVisibleAsync())
        {
            await Assertions.Expect(dialog.GetByRole(AriaRole.Tab)).ToHaveCountAsync(0);
            await switcher.SelectOptionAsync(new SelectOptionValue { Label = name });
        }
        else await dialog.GetByRole(AriaRole.Tab, new() { Name = name, Exact = true }).ClickAsync();
    }
    private static async Task OpenAsync(IPage page, ClientsManagementFixtureHost fixture, string route, int width)
    {
        await page.GotoAsync(fixture.BaseAddress + route, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("app-main-content").WaitForAsync(new() { Timeout = 90_000 });
        await page.Locator("html[data-netratel-theme]").WaitForAsync();
        var drawer = page.GetByTestId("app-navigation-drawer");
        // Each full navigation creates a new drawer. Its viewport subscription
        // closes it on small screens; toggling before that initialization races
        // the automatic close and can reopen it over the workspace.
        await Assertions.Expect(drawer).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(
            width < 1280 ? "mud-drawer--closed" : "mud-drawer--open"));
    }
    private static async Task CaptureAsync(IPage page, string name)
    {
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 1"));
        var root = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.Combine(Directory.GetCurrentDirectory(), "TestResults", "playwright");
        Directory.CreateDirectory(root);
        await page.ScreenshotAsync(new() { Path = Path.Combine(root, name + ".png"), FullPage = await page.Locator(".mud-dialog:visible").CountAsync() == 0, Animations = ScreenshotAnimations.Disabled });
    }
}
