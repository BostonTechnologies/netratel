using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;
using NetRatel.Web.Components.Pages.Monitoring;
using NetRatel.Web.Services.Monitoring;
using Xunit;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("category", "manual-integration")]
public sealed class SensorWorkspaceBrowserTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(1920, 1080, "dark", 1)]
    [InlineData(1366, 920, "light", 1)]
    [InlineData(390, 844, "dark", 1)]
    [InlineData(1280, 888, "light", 2)]
    public async Task List_editor_and_detail_reflow_and_preserve_tenant_context(int width, int height, string theme, int zoom)
    {
        await using var fixture = await StartSensorsAsync(new());
        await using var context = zoom == 2 ? await browser.OpenAt200PercentZoomAsync() : await browser.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            ColorScheme = theme == "dark" ? ColorScheme.Dark : ColorScheme.Light
        });
        var page = zoom == 2 ? context.Pages.Single() : await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await Assertions.Expect(page.GetByTestId("signals-workspace-tabs").GetByText("Sensors")).ToHaveAttributeAsync("aria-current", "page");
        await Assertions.Expect(page.Locator(".sensor-table tbody tr")).ToHaveCountAsync(4);
        await Assertions.Expect(page.Locator(".sensor-summary button").First).ToHaveAttributeAsync("aria-pressed", "true");
        var mobile = await page.GetByTestId("mobile-overflow").IsVisibleAsync();
        await page.GetByTestId(mobile ? "mobile-overflow" : "theme-preference-menu").ClickAsync();
        await page.GetByTestId($"{(mobile ? "mobile-theme-option" : "theme-option")}-{theme}").ClickAsync();
        await page.Locator($"html[data-netratel-theme='{theme}']").WaitForAsync();
        if (zoom == 2) Assert.True(await page.EvaluateAsync<double>("() => window.devicePixelRatio") >= 2);
        await AssertFitsAsync(page);
        await CaptureAsync(page, "list");

        var create = page.GetByRole(AriaRole.Button, new() { Name = "New sensor", Exact = true });
        await create.FocusAsync();
        await Assertions.Expect(create).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "New sensor", Exact = true })).ToBeVisibleAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "New sensor" });
        var next = dialog.GetByRole(AriaRole.Button, new() { Name = "Next", Exact = true });
        // Playwright waits for the entrance animation and the button to settle before measuring.
        await next.ClickAsync(new() { Trial = true });
        var general = Assert.IsType<LocatorBoundingBoxResult>(await next.BoundingBoxAsync());
        await dialog.GetByLabel("Name", new() { Exact = true }).FillAsync("Fixture health");
        await next.ClickAsync();
        await Assertions.Expect(dialog.GetByLabel("URL", new() { Exact = true })).ToBeVisibleAsync();
        await AssertActionPositionAsync(next);
        await AssertFitsAsync(page);
        await CaptureAsync(page, "editor");
        await dialog.GetByLabel("URL", new() { Exact = true }).FillAsync("https://status.example.test/health");
        await next.ClickAsync();
        await Assertions.Expect(dialog.GetByLabel("Execution location")).ToBeVisibleAsync();
        await AssertActionPositionAsync(next);
        await next.ClickAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Add condition" })).ToBeVisibleAsync();
        await AssertActionPositionAsync(next);
        await next.ClickAsync();
        var review = dialog.GetByRole(AriaRole.Button, new() { Name = "Approve and save", Exact = true });
        await AssertActionPositionAsync(review);
        var test = dialog.GetByRole(AriaRole.Button, new() { Name = "Approve and test", Exact = true });
        var refresh = dialog.GetByRole(AriaRole.Button, new() { Name = "Check approval again", Exact = true });
        await test.ClickAsync(new() { Trial = true });
        var testBounds = Assert.IsType<LocatorBoundingBoxResult>(await test.BoundingBoxAsync());
        var refreshBounds = Assert.IsType<LocatorBoundingBoxResult>(await refresh.BoundingBoxAsync());
        Assert.InRange(testBounds.Width, 44, 52);
        Assert.InRange(testBounds.Height, 44, 52);
        Assert.InRange(Math.Abs(testBounds.Y - refreshBounds.Y), 0, 1);
        Assert.True(refreshBounds.X >= testBounds.X + testBounds.Width);
        await CaptureAsync(page, "review");
        await test.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(dialog.GetByRole(AriaRole.Status)).ToContainTextAsync("HTTP 200");
        await CaptureAsync(page, "review-result");
        page.Dialog += (_, confirm) => confirm.AcceptAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();

        await page.GetByRole(AriaRole.Link, new() { Name = "Storefront health", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Poll diagnostics" })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "View sensor alerts" })).ToHaveAttributeAsync(
            "href", new System.Text.RegularExpressions.Regex("tenantId=17&source=Sensors"));
        var target = page.GetByRole(AriaRole.Link, new() { Name = "Open target https://health.example.test/status in a new tab" });
        await Assertions.Expect(target).ToHaveAttributeAsync("href", "https://health.example.test/status");
        await Assertions.Expect(target).ToHaveAttributeAsync("target", "_blank");
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "INC-ABC-DEF-GHJ" })).ToHaveAttributeAsync(
            "href", "https://support.example.test/incidents/fixture-17");
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Latest, 212 ms, entire history range" })).ToBeEnabledAsync();
        await AssertFitsAsync(page);
        await CaptureAsync(page, "detail");
        if (zoom == 1)
        {
            await page.GetByRole(AriaRole.Group, new() { Name = "p95 total duration buckets in milliseconds" }).GetByRole(AriaRole.Button).Nth(8).ClickAsync();
            await page.GetByRole(AriaRole.Dialog, new() { Name = "Selected bucket" }).GetByRole(AriaRole.Button, new() { Name = "Close" }).ClickAsync();
            await Assertions.Expect(page.GetByText("Selected window:", new() { Exact = false })).ToBeVisibleAsync();
            await CaptureAsync(page, "detail-filtered");
        }
        await page.GetByRole(AriaRole.Link, new() { Name = "Back to sensors" }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(fixture.BaseAddress + "/sensors?tenantId=17");
        await page.GetByRole(AriaRole.Link, new() { Name = "Storefront health", Exact = true }).ClickAsync();
        await page.GetByTestId("sensor-tenant").GetByRole(AriaRole.Combobox).ClickAsync();
        await page.GetByRole(AriaRole.Option, new() { Name = "Example warehouse", Exact = true }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(fixture.BaseAddress + "/sensors?tenantId=18");
        await Assertions.Expect(page.GetByText("Storefront health", new() { Exact = true })).ToHaveCountAsync(0);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=18&sensorId=" + SensorFixtureFactory.SensorId, new()
            { WaitUntil = WaitUntilState.DOMContentLoaded });
        await Assertions.Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("unavailable in this tenant");
        await Assertions.Expect(page.GetByText("Storefront health", new() { Exact = true })).ToHaveCountAsync(0);
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());

        async Task AssertActionPositionAsync(ILocator action)
        {
            await action.ClickAsync(new() { Trial = true });
            var current = Assert.IsType<LocatorBoundingBoxResult>(await action.BoundingBoxAsync());
            var bounds = Assert.IsType<LocatorBoundingBoxResult>(await dialog.BoundingBoxAsync());
            Assert.InRange(bounds.Y, 0, height);
            Assert.InRange(bounds.Y + bounds.Height, 0, height + 1);
            Assert.InRange(Math.Abs(general.Y - current.Y), 0, 1);
            Assert.InRange(Math.Abs(general.X + general.Width - current.X - current.Width), 0, 1);
        }

        async Task CaptureAsync(IPage view, string scenario)
        {
            var folder = Environment.GetEnvironmentVariable("NETRATEL_SENSOR_SCREENSHOTS") ??
                Path.Combine(AppContext.BaseDirectory, "TestResults", "playwright", "sensors");
            Directory.CreateDirectory(folder);
            await view.ScreenshotAsync(new()
            {
                Path = Path.Combine(folder, $"sensors-{scenario}-{width}-{theme}-zoom{100 * zoom}.png"),
                Animations = ScreenshotAnimations.Disabled,
                FullPage = scenario.StartsWith("detail", StringComparison.Ordinal)
            });
        }
    }

    [Fact]
    public async Task Deleting_the_only_sensor_on_the_last_page_returns_to_the_filtered_results()
    {
        var settings = new SensorSettings("Warehouse TLS", new(SensorSourceKind.Server),
            new TlsSensorTarget("warehouse.example.test", 443));
        var sensors = new SensorFixtureFactory(initialSettings: settings) { FillFirstPage = true };
        await using var fixture = await StartSensorsAsync(sensors);
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1920, Height = 1080 } });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17");
        var search = page.GetByRole(AriaRole.Searchbox);
        var rows = page.Locator(".sensor-table tbody tr");
        await search.FillAsync("no match");
        await search.PressAsync("Enter");
        await Assertions.Expect(page.GetByText("No sensors match the current filters.")).ToBeVisibleAsync();
        await search.FillAsync("Warehouse");
        await search.PressAsync("Enter");
        await Assertions.Expect(rows).ToHaveCountAsync(20);
        var next = page.GetByRole(AriaRole.Button, new() { Name = "Next page" });
        await next.ClickAsync();
        await Assertions.Expect(rows).ToHaveCountAsync(1);
        await rows.GetByRole(AriaRole.Button, new() { Name = "Delete sensor" }).ClickAsync();
        await page.Locator("button").Filter(new() { HasText = "Delete sensor" }).ClickAsync();
        await Assertions.Expect(rows).ToHaveCountAsync(20);
        await Assertions.Expect(search).ToHaveValueAsync("Warehouse");
        await Assertions.Expect(next).ToBeDisabledAsync();
        Assert.Null(sensors.Created);
        await AssertFitsAsync(page);
    }

    [Fact]
    public async Task Wizard_selects_named_clients_and_saves_a_poll_only_server_sensor_before_linking_a_flow()
    {
        var sensors = new SensorFixtureFactory();
        await using var fixture = await StartSensorsAsync(sensors);
        await using var context = await browser.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = 1366, Height = 920 }
        });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17");
        await page.GetByRole(AriaRole.Button, new() { Name = "New sensor", Exact = true }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "New sensor" });
        ILocator Button(string name) => dialog.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
        await dialog.GetByLabel("Name", new() { Exact = true }).FillAsync("Synthetic public health");
        await Button("Next").ClickAsync();
        await dialog.GetByLabel("URL", new() { Exact = true }).FillAsync("https://status.example.test/health");
        await Button("Next").ClickAsync();
        await SelectAsync(page, dialog, "Execution location", "Client");
        var search = dialog.GetByLabel("Find a Client");
        await search.FillAsync("legacy");
        await Assertions.Expect(page.GetByText("Sensor type unsupported", new() { Exact = false })).ToBeVisibleAsync();
        await search.FillAsync("app");
        await page.GetByText("APP-01", new() { Exact = true }).ClickAsync();
        await Assertions.Expect(search).ToHaveValueAsync("APP-01");
        await Button("Next").ClickAsync();
        await Assertions.Expect(dialog.GetByText("Alerts are optional.", new() { Exact = false })).ToBeVisibleAsync();
        await Button("Next").ClickAsync();
        await Assertions.Expect(dialog.GetByText("APP-01 · every 60 seconds", new() { Exact = true })).ToBeVisibleAsync();
        await Button("Back").ClickAsync();
        await Button("Back").ClickAsync();
        await SelectAsync(page, dialog, "Execution location", "Server");
        await Button("Next").ClickAsync();
        await Button("Next").ClickAsync();
        await Button("Approve and test").ClickAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Status)).ToContainTextAsync("HTTP 200");
        await Button("Back").ClickAsync();
        await Button("Back").ClickAsync();
        await Button("Back").ClickAsync();
        await dialog.GetByLabel("URL", new() { Exact = true }).FillAsync("https://updated.example.test/status");
        for (var step = 0; step < 3; step++) await Button("Next").ClickAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Status)).ToHaveCountAsync(0);
        await Assertions.Expect(Button("Approve and save")).ToBeEnabledAsync();
        Assert.Equal("status.example.test", sensors.Approval?.Host);
        await Button("Approve and test").ClickAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Status)).ToContainTextAsync("HTTP 200");
        await Button("Save sensor").ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Synthetic public health", Exact = true })).ToBeVisibleAsync();
        var saved = Assert.IsType<SensorDefinition>(sensors.Created);
        Assert.True(saved.Settings.Enabled);
        Assert.Empty(saved.Settings.Conditions);
        Assert.Equal(SensorSourceKind.Server, saved.Settings.Source.Kind);
        Assert.Equal("updated.example.test", Assert.IsType<SensorTargetApproval>(sensors.Approval).Host);
        Assert.Equal(saved.Settings.Target, sensors.Tested?.Target);

        await page.GetByRole(AriaRole.Button, new() { Name = "Edit sensor", Exact = true }).ClickAsync();
        dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Edit sensor" });
        for (var step = 0; step < 3; step++) await Button("Next").ClickAsync();
        await Button("Add condition").ClickAsync();
        await SelectAsync(page, dialog, "Published flow", "Notify operations · v2");
        await Button("Next").ClickAsync();
        await Button("Save sensor").ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        var updated = Assert.IsType<SensorDefinition>(sensors.Created);
        Assert.Equal(saved.Revision + 1, updated.Revision);
        Assert.Equal(SensorFixtureFactory.FlowId, Assert.Single(updated.Settings.Conditions).PublishedFlowVersionId);
    }

    [Theory]
    [InlineData(SensorProtocol.Http, SensorSourceKind.Server, "HTTP 200")]
    [InlineData(SensorProtocol.Https, SensorSourceKind.Client, "HTTP 200")]
    [InlineData(SensorProtocol.Tcp, SensorSourceKind.Server, "TCP connect duration")]
    [InlineData(SensorProtocol.Dns, SensorSourceKind.Client, "DNS answer count")]
    [InlineData(SensorProtocol.Dns, SensorSourceKind.Server, "DNS answer count")]
    [InlineData(SensorProtocol.Icmp, SensorSourceKind.Server, "ICMP round-trip duration")]
    [InlineData(SensorProtocol.Tls, SensorSourceKind.Client, "Certificate days remaining")]
    public async Task Wizard_approves_tests_saves_displays_history_and_edits_a_fresh_target(
        SensorProtocol protocol, SensorSourceKind location, string resultLabel)
    {
        var publicDns = protocol == SensorProtocol.Dns && location == SensorSourceKind.Server;
        var host = publicDns ? "probe.example.net" : "probe.example.test";
        var resolver = publicDns ? "1.1.1.1" : "10.20.8.53";
        SensorTarget target = protocol switch
        {
            SensorProtocol.Http => new HttpSensorTarget($"http://{host}/health"),
            SensorProtocol.Https => new HttpSensorTarget($"https://{host}/health"),
            SensorProtocol.Tcp => new TcpSensorTarget(host, 8443),
            SensorProtocol.Dns => new DnsSensorTarget(host, SensorDnsRecordType.A) { Resolver = resolver },
            SensorProtocol.Icmp => new IcmpSensorTarget(host),
            _ => new TlsSensorTarget(host, 8443)
        };
        var endpoint = SensorValidation.Endpoint(target);
        var sensors = new SensorFixtureFactory(dnsResolverOptions: publicDns ? [new("Cloudflare", resolver)] : null);
        await using var fixture = await StartSensorsAsync(sensors);
        await using var context = await browser.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17");
        await page.GetByRole(AriaRole.Button, new() { Name = "New sensor", Exact = true }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "New sensor" });
        ILocator Button(string name) => dialog.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
        var kindName = endpoint.Kind == SensorKind.Http ? "HTTP / HTTPS" : endpoint.Kind.ToString().ToUpperInvariant();
        await Button(kindName).ClickAsync();
        await dialog.GetByLabel("Name", new() { Exact = true }).FillAsync("Synthetic probe");
        await Button("Next").ClickAsync();
        var targetLabel = target is HttpSensorTarget ? "URL" : protocol == SensorProtocol.Dns ? "Query hostname" : "Hostname or address";
        var targetValue = target is HttpSensorTarget http ? http.Url : host;
        await dialog.GetByLabel(targetLabel, new() { Exact = true }).FillAsync(targetValue);
        if (protocol is SensorProtocol.Tcp or SensorProtocol.Tls)
            await dialog.GetByLabel("Port", new() { Exact = true }).FillAsync("8443");
        if (protocol == SensorProtocol.Dns)
        {
            var answer = dialog.GetByLabel("Expected answer", new() { Exact = true });
            await answer.FillAsync("invalid.example.test");
            await Button("Next").ClickAsync();
            await Assertions.Expect(dialog.GetByText("Enter a dotted IPv4 address or leave the answer blank.")).ToBeVisibleAsync();
            await answer.FillAsync("");
        }
        await Button("Next").ClickAsync();
        await Assertions.Expect(dialog.GetByLabel("Freshness (seconds)")).ToHaveValueAsync("");
        if (location == SensorSourceKind.Client)
        {
            await SelectAsync(page, dialog, "Execution location", "Client");
            await dialog.GetByLabel("Find a Client").FillAsync("app");
            await page.GetByText("APP-01", new() { Exact = true }).ClickAsync();
        }
        await Button("Next").ClickAsync();
        await Assertions.Expect(dialog.GetByText("Alerts are optional.", new() { Exact = false })).ToBeVisibleAsync();
        await Button("Next").ClickAsync();
        if (protocol == SensorProtocol.Dns)
        {
            var resolverInput = dialog.GetByLabel("DNS resolver IP", new() { Exact = true });
            await Assertions.Expect(resolverInput).ToHaveValueAsync("");
            await Assertions.Expect(Button("Save sensor")).ToBeDisabledAsync();
            if (publicDns)
            {
                await SelectAsync(page, dialog, "Public DNS resolver", $"Cloudflare · {resolver}");
                await Assertions.Expect(resolverInput).ToHaveValueAsync(resolver);
            }
            else
            {
                await resolverInput.FillAsync(resolver);
                await dialog.GetByText("Private resolver network scope", new() { Exact = true }).ClickAsync();
                await dialog.GetByLabel("Approved private CIDRs", new() { Exact = true }).FillAsync(resolver + "/32");
                await Button("Check approval again").ClickAsync();
            }
        }
        await Assertions.Expect(Button("Approve and test")).ToBeEnabledAsync();
        await Assertions.Expect(Button("Approve and save")).ToBeEnabledAsync();
        await Assertions.Expect(dialog.GetByText(protocol == SensorProtocol.Dns ? host : endpoint.Label, new() { Exact = true })).ToBeVisibleAsync();
        if (protocol == SensorProtocol.Dns)
            await Assertions.Expect(dialog.GetByText(resolver, new() { Exact = true })).ToBeVisibleAsync();
        Assert.Null(sensors.Approval);
        Assert.Null(sensors.Tested);
        await Button("Approve and test").ClickAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Status)).ToContainTextAsync(resultLabel);
        await Button("Save sensor").ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        var saved = Assert.IsType<SensorDefinition>(sensors.Created);
        Assert.Equal(target, saved.Settings.Target);
        Assert.Equal(location, saved.Settings.Source.Kind);
        Assert.Empty(saved.Settings.Conditions);
        Assert.Equal((saved.Settings.Source, protocol, host, endpoint.Port),
            (sensors.Approval!.Source, sensors.Approval.Protocol, sensors.Approval.Host, sensors.Approval.Port));
        Assert.Null(saved.Settings.FreshnessSeconds);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Synthetic probe", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByText("No retained poll samples in this window.")).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Back to sensors", Exact = true }).ClickAsync();
        var row = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Synthetic probe" });
        await row.GetByRole(AriaRole.Button, new() { Name = "Run sensor now" }).ClickAsync();
        await row.GetByRole(AriaRole.Link, new() { Name = "Synthetic probe", Exact = true }).ClickAsync();
        var sample = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Manual" });
        await Assertions.Expect(sample).ToContainTextAsync(resultLabel);
        await page.GetByRole(AriaRole.Button, new() { Name = "Edit sensor", Exact = true }).ClickAsync();
        dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Edit sensor" });
        await Button("Next").ClickAsync();
        await Assertions.Expect(dialog.GetByLabel(targetLabel, new() { Exact = true })).ToHaveValueAsync(targetValue);
        for (var step = 0; step < 3; step++) await Button("Next").ClickAsync();
        if (protocol == SensorProtocol.Dns)
            await Assertions.Expect(dialog.GetByLabel("DNS resolver IP", new() { Exact = true })).ToHaveValueAsync(resolver);
        await Button("Save sensor").ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        var updated = Assert.IsType<SensorDefinition>(sensors.Created);
        Assert.Equal(saved.Revision + 1, updated.Revision);
        Assert.Equal(target, updated.Settings.Target);
        Assert.Null(updated.Settings.FreshnessSeconds);
        await page.GetByRole(AriaRole.Link, new() { Name = "Back to sensors", Exact = true }).ClickAsync();
        await row.GetByRole(AriaRole.Button, new() { Name = "Delete sensor" }).ClickAsync();
        await page.Locator("button").Filter(new() { HasText = "Delete sensor" }).ClickAsync();
        await Assertions.Expect(row).ToHaveCountAsync(0);
        Assert.Null(sensors.Created);
    }

    [Fact]
    public async Task Wizard_names_a_historical_pin_disables_wrong_reports_and_keeps_edits_after_rejection()
    {
        var source = new SensorSource(SensorSourceKind.Server);
        var pin = SensorFixtureFactory.HistoricalFlow;
        var settings = new SensorSettings("Synthetic availability", source, new HttpSensorTarget("https://health.example.test/status"))
            { Conditions = [new(Guid.NewGuid(), "Availability", PublishedFlowVersionId: pin)] };
        var sensors = new SensorFixtureFactory(new(source, SensorProtocol.Https, "health.example.test", 443), settings);
        await using var fixture = await StartSensorsAsync(sensors);
        await using var context = await browser.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17&sensorId=" + sensors.Created!.SensorId);
        await page.GetByRole(AriaRole.Button, new() { Name = "Edit sensor", Exact = true }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Edit sensor" });
        var next = dialog.GetByRole(AriaRole.Button, new() { Name = "Next", Exact = true });
        for (var step = 0; step < 3; step++) await next.ClickAsync();
        await Assertions.Expect(dialog).ToContainTextAsync("Active v4");
        await Assertions.Expect(dialog).Not.ToContainTextAsync(pin.ToString());
        await dialog.GetByRole(AriaRole.Combobox, new() { Name = "Published flow", Exact = true }).ClickAsync();
        var options = page.Locator(".mud-popover-open");
        await Assertions.Expect(options.GetByText("Service desk · pinned v3", new() { Exact = true })).ToBeVisibleAsync();
        var wrong = options.Locator(".mud-list-item")
            .Filter(new() { HasText = "Infrastructure monitoring report revision 2 cannot handle sensor alerts" });
        await Assertions.Expect(wrong).ToBeVisibleAsync();
        await Assertions.Expect(wrong).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("disabled"));
        await options.GetByText("Notify operations · v2", new() { Exact = true }).ClickAsync();
        await next.ClickAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save sensor", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog).ToContainTextAsync("revision 2 only supports infrastructure alerts");
        await Assertions.Expect(dialog.GetByRole(AriaRole.Combobox, new() { Name = "Published flow", Exact = true }))
            .ToMatchAriaSnapshotAsync("""- combobox "Published flow": Notify operations · v2""");
        Assert.Equal(pin, Assert.Single(sensors.Created!.Settings.Conditions).PublishedFlowVersionId);
    }

    [Fact]
    public async Task Wizard_preserves_advanced_post_assertion_and_keystore_reference_on_edit()
    {
        var source = new SensorSource(SensorSourceKind.Server);
        var secret = new SecretReference(1, Guid.NewGuid(), "fixture/sensor", null, SecretVersionMode.LatestAtExecution, null);
        var target = new HttpSensorTarget("https://health.example.test/status", SensorHttpMethod.Post, 201, 202,
            "{}", "application/json", RepeatSafePost: true,
            Assertion: new(SensorAssertionKind.JsonScalarEquals, "\"ready\"", "/state"),
            Authentication: new(SensorHttpAuthenticationKind.Header, secret, HeaderName: "X-Fixture-Authorization"))
        { Headers = [new("X-Fixture-Mode", "health")] };
        var settings = new SensorSettings("Synthetic POST", source, target, Enabled: false, FreshnessSeconds: 120) { Conditions = [] };
        var approval = new SensorTargetApproval(source, SensorProtocol.Https, "health.example.test", 443, RepeatSafePostPath: "/status")
        { HttpSecrets = [new(secret, SensorHttpAuthenticationKind.Header, "/status", "X-Fixture-Authorization")] };
        var sensors = new SensorFixtureFactory(approval, settings);
        await using var fixture = await StartSensorsAsync(sensors);
        await using var context = await browser.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17&sensorId=" + sensors.Created!.SensorId);
        await page.GetByRole(AriaRole.Button, new() { Name = "Edit sensor", Exact = true }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Edit sensor" });
        var next = dialog.GetByRole(AriaRole.Button, new() { Name = "Next", Exact = true });
        await next.ClickAsync();
        await Assertions.Expect(dialog.GetByLabel("Request payload")).ToHaveValueAsync("{}");
        await Assertions.Expect(dialog.GetByLabel("Additional headers")).ToHaveValueAsync("X-Fixture-Mode: health");
        await Assertions.Expect(dialog.GetByLabel("JSON pointer")).ToHaveValueAsync("/state");
        await Assertions.Expect(dialog.GetByText(secret.Locator, new() { Exact = true })).ToBeVisibleAsync();
        await dialog.GetByLabel("Maximum status").FillAsync("204");
        await next.ClickAsync();
        await Assertions.Expect(dialog.GetByLabel("Freshness (seconds)")).ToHaveValueAsync("120");
        await next.ClickAsync();
        await next.ClickAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save sensor", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        var saved = Assert.IsType<SensorDefinition>(sensors.Created);
        var http = Assert.IsType<HttpSensorTarget>(saved.Settings.Target);
        Assert.Equal(target with { MaximumStatus = 204, Headers = http.Headers }, http);
        Assert.Equal(Assert.Single(target.Headers), Assert.Single(http.Headers));
        Assert.Equal(120, saved.Settings.FreshnessSeconds);
        Assert.False(saved.Settings.Enabled);
    }

    [Fact]
    public async Task Read_only_details_show_a_paused_client_target_without_a_browser_link()
    {
        var settings = new SensorSettings("Certificate watch", new(SensorSourceKind.Client, Guid.NewGuid()),
            new TlsSensorTarget("certificate.example.test"), Enabled: false) { Conditions = [] };
        var sensors = new SensorFixtureFactory(initialSettings: settings, readOnly: true);
        await using var fixture = await StartSensorsAsync(sensors);
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 390, Height = 844 } });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17&sensorId=" + sensors.Created!.SensorId);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Certificate watch" })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByText("Paused", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByText("Client · Fixture Client", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "Open target", Exact = false })).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Edit sensor" })).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "View sensor alerts" })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Bucket_filter_and_cursor_use_returned_bounds_and_metric_inspection_preserves_them()
    {
        var sensors = new SensorFixtureFactory();
        await using var fixture = await StartSensorsAsync(sensors);
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 390, Height = 844 }, HasTouch = true });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17&sensorId=" + SensorFixtureFactory.SensorId);
        var available = page.GetByRole(AriaRole.Group, new() { Name = "Availability buckets" }).GetByRole(AriaRole.Button);
        var bars = page.GetByRole(AriaRole.Group, new() { Name = "p95 total duration buckets in milliseconds" }).GetByRole(AriaRole.Button);
        var first = available.First;
        try { await first.WaitForAsync(); }
        catch (TimeoutException error)
        {
            throw new InvalidOperationException(await page.Locator("body").AriaSnapshotAsync() + "\n" +
                string.Join('\n', fixture.StartupServerDiagnostics.TakeLast(20)), error);
        }
        await first.FocusAsync();
        await first.PressAsync("Enter");
        var summary = page.GetByRole(AriaRole.Dialog, new() { Name = "Selected bucket" });
        await Assertions.Expect(summary).ToContainTextAsync("End (exclusive)");
        await Assertions.Expect(summary).ToContainTextAsync("Compressed gap slots");
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(summary).ToBeHiddenAsync();
        await Assertions.Expect(first).ToBeFocusedAsync();
        await Assertions.Expect(first).ToHaveAttributeAsync("aria-pressed", "true");
        await Assertions.Expect(bars.First).ToHaveAttributeAsync("aria-pressed", "true");
        await Assertions.Expect(page.GetByText("Manual", new() { Exact = true })).ToBeVisibleAsync();
        var selected = sensors.HistoryRequests.Last();
        Assert.Equal(SensorFixtureFactory.Time.AddHours(-24), selected.FromUtc);
        Assert.Equal(selected.FromUtc.AddHours(1), selected.ToExclusiveUtc);

        await page.GetByRole(AriaRole.Button, new() { Name = "Latest, 212 ms, entire history range" }).TapAsync();
        var metric = page.GetByRole(AriaRole.Dialog, new() { Name = "Latest · entire history range" });
        await Assertions.Expect(metric).ToContainTextAsync("212 ms");
        await metric.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
        await Assertions.Expect(first).ToHaveAttributeAsync("aria-pressed", "true");
        Assert.Equal(selected, sensors.HistoryRequests.Last());
        await page.GetByRole(AriaRole.Button, new() { Name = "Older samples" }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Older samples" })).ToBeHiddenAsync();
        Assert.Equal(selected with { BeforeOrdinal = 31 }, sensors.HistoryRequests.Last());

        await bars.Nth(1).TapAsync();
        await summary.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
        await Assertions.Expect(available.Nth(1)).ToHaveAttributeAsync("aria-pressed", "true");
        await page.GetByRole(AriaRole.Button, new() { Name = "Clear selection" }).ClickAsync();
        await Assertions.Expect(page.GetByText("28 Nov 09:59:00", new() { Exact = false })).ToBeVisibleAsync();
        Assert.Equal(SensorFixtureFactory.Time, sensors.HistoryRequests.Last().ToExclusiveUtc);
        await Assertions.Expect(available.Nth(1)).ToHaveAttributeAsync("aria-pressed", "false");

        await bars.Nth(21).TapAsync();
        await Assertions.Expect(summary).ToContainTextAsync("0 ms");
        await summary.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
        await available.Nth(22).TapAsync();
        await Assertions.Expect(summary).ToContainTextAsync("No scheduled poll slots are retained");
        await summary.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByText("No retained poll samples in this window.")).ToBeVisibleAsync();
        await AssertFitsAsync(page);
    }

    [Fact]
    public async Task An_older_bucket_response_cannot_replace_diagnostics_after_a_range_change()
    {
        var sensors = new SensorFixtureFactory();
        await using var fixture = await StartSensorsAsync(sensors);
        await using var context = await browser.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17&sensorId=" + SensorFixtureFactory.SensorId);
        var first = page.GetByRole(AriaRole.Group, new() { Name = "Availability buckets" }).GetByRole(AriaRole.Button).First;
        await first.ClickAsync();
        var summary = page.GetByRole(AriaRole.Dialog, new() { Name = "Selected bucket" });
        await summary.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
        var (requested, release) = sensors.DelayNextHistory();
        try
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Older samples" }).ClickAsync();
            await requested.WaitAsync(TimeSpan.FromSeconds(15));
            await page.GetByRole(AriaRole.Button, new() { Name = "7 days", Exact = true }).ClickAsync();
            await Assertions.Expect(page.GetByText("28 Nov 09:59:00", new() { Exact = false })).ToBeVisibleAsync();
            Assert.Equal(SensorFixtureFactory.Time.AddDays(-7), sensors.HistoryRequests.Last().FromUtc);
        }
        finally { release.SetResult(); }
        await Assertions.Expect(page.GetByText("28 Nov 09:59:00", new() { Exact = false })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Clear selection" })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Custom_window_is_applied_in_utc_and_survives_refresh()
    {
        var sensors = new SensorFixtureFactory();
        await using var fixture = await StartSensorsAsync(sensors);
        await using var context = await browser.Browser.NewContextAsync(new() { TimezoneId = "America/Los_Angeles" });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        await page.GotoAsync(fixture.BaseAddress + "/sensors?tenantId=17&sensorId=" + SensorFixtureFactory.SensorId);
        var toggle = page.GetByRole(AriaRole.Button, new() { Name = "Custom range", Exact = true });
        await toggle.PressAsync("Enter");
        var initialReads = sensors.HistoryRequests.Count;
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).PressAsync("Enter");
        await Assertions.Expect(toggle).ToBeFocusedAsync();
        Assert.Equal(initialReads, sensors.HistoryRequests.Count);
        await toggle.PressAsync("Enter");
        var dates = page.GetByTestId("sensor-custom-dates").Locator("input");
        await dates.First.FillAsync("2026-11-26");
        await dates.Last.FillAsync("2026-11-27");
        await dates.Last.PressAsync("Tab");
        var start = page.GetByTestId("sensor-custom-start").Locator("input");
        var end = page.GetByTestId("sensor-custom-end").Locator("input");
        await start.FillAsync("23:00");
        await end.FillAsync("00:00");
        await end.PressAsync("Tab");
        await page.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true }).PressAsync("Enter");
        await Assertions.Expect(toggle).ToBeFocusedAsync();
        await Assertions.Expect(page.GetByText("26 Nov 2026 23:00:00 – 27 Nov 2026 00:00:00 UTC")).ToBeVisibleAsync();
        var window = new SensorRangeQuery(new(2026, 11, 26, 23, 0, 0, TimeSpan.Zero), new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(window, sensors.HistoryRequests.Last());
        var before = sensors.HistoryRequests.Count;
        var (refreshed, release) = sensors.DelayNextHistory();
        try
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Refresh history" }).ClickAsync();
            await refreshed.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { release.SetResult(); }
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Latest, 212 ms, entire history range" })).ToBeEnabledAsync();
        Assert.Equal(before + 1, sensors.HistoryRequests.Count);
        Assert.Equal(window, sensors.HistoryRequests.Last());
        await toggle.ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
        Assert.Equal(before + 1, sensors.HistoryRequests.Count);
    }

    [Theory]
    [InlineData(27, null, null, 29, 0)]
    [InlineData(28, 8, 10, 28, 10)]
    [InlineData(27, 23, 0, 28, 0)]
    public void Drafts_resolve_same_day_multi_day_and_midnight_ranges(int firstDay, int? startHour, int? endHour, int finalDay, int finalHour)
    {
        var selectedDates = new MudBlazor.DateRange(new DateTime(2026, 11, firstDay), new DateTime(2026, 11, 28));
        Assert.True(SensorHistoryWindow.TryCustom(selectedDates, startHour is { } start ? TimeSpan.FromHours(start) : null,
            endHour is { } end ? TimeSpan.FromHours(end) : null, out var window, out var error), error);
        Assert.Equal(new DateTimeOffset(2026, 11, firstDay, startHour ?? 0, 0, 0, TimeSpan.Zero), window.FromUtc);
        Assert.Equal(new DateTimeOffset(2026, 11, finalDay, finalHour, 0, 0, TimeSpan.Zero), window.ToExclusiveUtc);
    }

    private static Task<ClientsManagementFixtureHost> StartSensorsAsync(SensorFixtureFactory sensors) =>
        ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddScoped(_ => new SensorApiClient(sensors));
            services.AddSingleton<TimeProvider>(new SensorFixtureClock());
        });

    private static async Task SelectAsync(IPage page, ILocator dialog, string label, string option)
    {
        await dialog.GetByRole(AriaRole.Combobox, new() { Name = label, Exact = true }).ClickAsync();
        await page.Locator(".mud-popover-open").GetByText(option, new() { Exact = true }).ClickAsync();
    }

    private sealed class SensorFixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => SensorFixtureFactory.Time;
    }

    private static async Task AssertFitsAsync(IPage page) =>
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth + 1"));

    internal sealed class SensorFixtureFactory(SensorTargetApproval? initialApproval = null, SensorSettings? initialSettings = null,
        bool readOnly = false, IReadOnlyList<SensorDnsResolverOption>? dnsResolverOptions = null) : IHttpClientFactory
    {
        internal static readonly Guid SensorId = new("71d574fa-949f-46ce-bbda-52953336ddb1");
        internal static readonly Guid HistoricalFlow = new("54a9c044-7cd6-414b-bcbd-1668f4aba242");
        internal static readonly Guid FlowId = new("bbaf3f2c-e570-4a91-a252-01d07d87be57");
        internal static readonly DateTimeOffset Time = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
        private static readonly Guid AvailabilityId = new("0aa0cb51-00a0-472a-a01a-8bf27a2a3a34");
        private static readonly Guid DurationId = new("0aa0cb51-00a0-472a-a01a-8bf27a2a3a35");
        private readonly SyntheticSensors _handler = new(initialApproval, initialSettings, readOnly, dnsResolverOptions);
        public bool FillFirstPage { init => _handler.FillFirstPage = value; }
        public SensorDefinition? Created => _handler.Created;
        public SensorSettings? Tested => _handler.Tested;
        public SensorTargetApproval? Approval => _handler.Approval;
        public ConcurrentQueue<SensorRangeQuery> HistoryRequests => _handler.HistoryRequests;
        public (Task Requested, TaskCompletionSource Release) DelayNextHistory() => _handler.DelayNextHistory();
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false) { BaseAddress = new("http://fixtures.example.test") };

        private sealed class SyntheticSensors(SensorTargetApproval? initialApproval, SensorSettings? initialSettings,
            bool readOnly, IReadOnlyList<SensorDnsResolverOption>? dnsResolverOptions) : HttpMessageHandler
        {
            private static readonly SensorSource Server = new(SensorSourceKind.Server);
            private static readonly SensorSource Client = new(SensorSourceKind.Client, new Guid("d82c2787-2d74-4695-a24d-c60d64e82c14"));
            private static readonly Guid CreatedId = new("d1153ccd-2342-4f3c-863b-e5de3c9ae634");
            public bool FillFirstPage { get; set; }
            public SensorDefinition? Created { get; private set; } = initialSettings is { } settings
                ? new SensorDefinition(17, CreatedId, 1, 1, settings, SensorValidation.Endpoint(settings.Target).Label, Time, Time)
                    { ClientName = settings.Source.Kind == SensorSourceKind.Client ? "Fixture Client" : null } : null;
            public SensorSettings? Tested { get; private set; }
            public SensorTargetApproval? Approval { get; private set; } = initialApproval;
            public ConcurrentQueue<SensorRangeQuery> HistoryRequests { get; } = new();
            private SensorSample? _manual;
            private TaskCompletionSource? _historyRequested, _releaseHistory;

            public (Task Requested, TaskCompletionSource Release) DelayNextHistory()
            {
                _historyRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _releaseHistory = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return (_historyRequested.Task, _releaseHistory);
            }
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

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!;
                var path = uri.AbsolutePath;
                object? value;
                if (path == "/api/v2/sensors/tenants") value = new SensorTenant[] { new(17, "Example operations"), new(18, "Example warehouse") };
                else if (path.EndsWith("/permissions", StringComparison.Ordinal)) value = new SensorPermissions(!readOnly, !readOnly, !readOnly) { CanReadAlerts = !readOnly };
                else if (!path.Contains("/17/", StringComparison.Ordinal)) value = path.EndsWith("/sensors", StringComparison.Ordinal)
                    ? new SensorListPage([], 0, 0, 20) : path.EndsWith("/summary", StringComparison.Ordinal) ? Array.Empty<SensorStateCount>() : null;
                else if (path.EndsWith("/target-approval", StringComparison.Ordinal))
                {
                    var settings = (await request.Content!.ReadFromJsonAsync<SensorSettings>(cancellationToken))!;
                    var endpoint = SensorValidation.Endpoint(settings.Target);
                    var resolver = (settings.Target as DnsSensorTarget)?.Resolver;
                    var review = Approval is { } existing && SensorTargetPolicy.Grants(existing, settings.Source, settings.Target)
                        ? new SensorTargetReview(true) { DnsResolver = existing.DnsResolver }
                        : endpoint.Kind == SensorKind.Dns && resolver is null
                            ? new SensorTargetReview(false) { Reason = "sensor_dns_resolver_required" }
                            : new SensorTargetReview(false, new(settings.Source, endpoint.Protocol, endpoint.Host, endpoint.Port, DnsResolver: resolver)
                            {
                                PrivateNetworks = [.. QueryHelpers.ParseQuery(uri.Query).GetValueOrDefault("privateNetworks").OfType<string>()]
                            }) { DnsResolver = resolver };
                    value = review with
                    {
                        DnsResolverOptions = endpoint.Kind == SensorKind.Dns ? dnsResolverOptions : null
                    };
                }
                else if (path.Contains("/target-policies/", StringComparison.Ordinal))
                {
                    var policy = (await request.Content!.ReadFromJsonAsync<SensorTargetPolicyWrite>(cancellationToken))!;
                    Approval = policy.Approval;
                    value = new SensorTargetPolicyDefinition(Guid.Parse(path[(path.LastIndexOf('/') + 1)..]), 1, policy.Approval);
                }
                else if (path.EndsWith("/test", StringComparison.Ordinal))
                {
                    var settings = (await request.Content!.ReadFromJsonAsync<SensorSettings>(cancellationToken))!;
                    Assert.True(Approval is { } approval && SensorTargetPolicy.Grants(approval, settings.Source, settings.Target));
                    Tested = settings;
                    value = Outcome(settings.Target);
                }
                else if (Created is { } current && path.EndsWith($"/{CreatedId:D}/run", StringComparison.Ordinal))
                {
                    var revision = (await request.Content!.ReadFromJsonAsync<SensorRevision>(cancellationToken))!;
                    Assert.Equal(current.Revision, revision.ExpectedRevision);
                    _manual = new(Guid.NewGuid(), current.Revision, current.Settings.Source, SensorTrigger.Manual,
                        Time, Time, Time, Outcome(current.Settings.Target));
                    value = true;
                }
                else if (path.EndsWith("/clients", StringComparison.Ordinal))
                {
                    var term = QueryHelpers.ParseQuery(uri.Query)["search"].ToString();
                    if (term == "legacy")
                        return Json(new SensorClientOption[] { new(Guid.NewGuid(), "Legacy client", "old", Time, true, 0) });
                    value = term.Contains("app", StringComparison.OrdinalIgnoreCase) || term == Client.AgentId!.Value.ToString("D")
                        ? new SensorClientOption[] { new(Client.AgentId!.Value, "APP-01", "fixture-version", Time, true,
                            SensorLimits.AllKinds) { HostName = "APP-01" } } : Array.Empty<SensorClientOption>();
                }
                else if (path.EndsWith("/published-flows", StringComparison.Ordinal))
                {
                    var options = new List<MonitoringPublishedFlowDto> { new(FlowId, "Notify operations", 2) };
                    if (QueryHelpers.ParseQuery(uri.Query).TryGetValue("pins", out var pins) && pins.Contains(HistoricalFlow.ToString()))
                    {
                        options.Add(new(HistoricalFlow, "Service desk", 3) { ActiveVersion = 4 });
                        options.Add(new(Guid.NewGuid(), "Service desk", 4)
                        {
                            SensorIssue = new("incident_template_source_incompatible", Guid.NewGuid())
                                { Report = "Infrastructure monitoring report", ReportRevision = "2" }
                        });
                    }
                    value = options;
                }
                else if (path.EndsWith("/summary", StringComparison.Ordinal))
                    value = Rows.GroupBy(row => row.State).Select(group => new SensorStateCount(group.Key, group.Count())).ToArray();
                else if (path.EndsWith("/alerts", StringComparison.Ordinal))
                    value = path.Contains(SensorId.ToString("D"), StringComparison.Ordinal) ? new SensorAlertLink[]
                    {
                        new(new("66061446-54e5-4854-a3bf-aacb78aaab32"), "Availability", MonitoringPhase.Recovering,
                            new("923b674e-5727-4969-b406-b4d6b83eb0ef"), "https://support.example.test/incidents/fixture-17")
                        { ConditionId = AvailabilityId, TrackingNumber = "INC-ABC-DEF-GHJ" }
                    } : Array.Empty<SensorAlertLink>();
                else if (path.EndsWith("/history", StringComparison.Ordinal))
                {
                    var range = ReadRange(uri);
                    HistoryRequests.Enqueue(range);
                    if (path.EndsWith($"/{CreatedId:D}/history", StringComparison.Ordinal))
                        return Json(new SensorHistoryPage(_manual is { } sample ? [sample] : [], null));
                    if (Interlocked.Exchange(ref _releaseHistory, null) is { } release)
                    {
                        _historyRequested!.SetResult();
                        await release.Task;
                    }
                    if (range.FromUtc == Time.AddHours(-2) && range.ToExclusiveUtc == Time.AddHours(-1))
                        return Json(new SensorHistoryPage([], null));
                    var stamp = range.ToExclusiveUtc.AddMinutes(-1);
                    value = new SensorHistoryPage(
                    [
                        new(Guid.NewGuid(), 2, Server, SensorTrigger.Manual, stamp, stamp, stamp, Healthy),
                        new(Guid.NewGuid(), 2, Server, SensorTrigger.Scheduled, stamp.AddMinutes(-1), stamp, stamp, Failed)
                    ], range.BeforeOrdinal is null ? 31 : null);
                }
                else if (path.EndsWith("/availability", StringComparison.Ordinal))
                {
                    var range = ReadRange(uri);
                    var step = (range.ToExclusiveUtc - range.FromUtc) / range.Points;
                    value = range.Points == 1 ? new SensorAvailabilityPoint[]
                    {
                        new(range.FromUtc, range.ToExclusiveUtc, 1380, 1375, 3, 198, 346)
                        { DurationSampleCount = 1375, CompressedGapCount = 2, LatestDurationMilliseconds = 212 }
                    } : Enumerable.Range(0, range.Points).Select(index => new SensorAvailabilityPoint(range.FromUtc + step * index,
                        range.FromUtc + step * (index + 1), index == 22 ? 0 : 60, index switch { 0 => 59, 14 => 56, 22 => 0, _ => 60 },
                        index == 14 ? 3 : 0, index switch { 21 => 0, 22 => null, _ => 198 },
                        index switch { 5 => 270, 8 => 540, 9 => 470, 14 => 210, 15 => 355, 21 => 0, 22 => null, _ => 180 + index * 2 })
                    {
                        DurationSampleCount = index switch { 0 => 59, 14 => 56, 22 => 0, _ => 60 },
                        CompressedGapCount = index is 0 or 14 ? 1 : 0,
                        LatestDurationMilliseconds = index switch { 21 => 0, 22 => null, _ => 212 }
                    }).ToArray();
                }
                else if (path.EndsWith("/" + CreatedId.ToString("D"), StringComparison.Ordinal))
                {
                    if (request.Method == HttpMethod.Delete)
                    {
                        var revision = await request.Content!.ReadFromJsonAsync<SensorRevision>(cancellationToken);
                        Assert.Equal(Created!.Revision, revision!.ExpectedRevision);
                        Created = null;
                        return Json(true);
                    }
                    if (request.Method == HttpMethod.Put)
                    {
                        var update = (await request.Content!.ReadFromJsonAsync<SensorWrite>(cancellationToken))!;
                        Assert.Equal(Created!.Revision, update.ExpectedRevision);
                        if (Created.Settings.Conditions.Any(item => item.PublishedFlowVersionId == HistoricalFlow))
                            return new HttpResponseMessage(HttpStatusCode.BadRequest)
                            {
                                Content = JsonContent.Create(new
                                {
                                    code = "incident_template_source_incompatible",
                                    issue = new { code = "incident_template_source_incompatible", report = "Infrastructure monitoring report", reportRevision = "2" }
                                }, new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json"))
                            };
                        Created = Created with { Settings = update.Settings, Revision = Created.Revision + 1 };
                    }
                    value = Created;
                }
                else if (path.EndsWith("/" + SensorId.ToString("D"), StringComparison.Ordinal))
                    value = new SensorDefinition(17, SensorId, 2, 1,
                        new("Storefront health", Server, new HttpSensorTarget("https://health.example.test/status"))
                        {
                            Tags = ["storefront"], Conditions =
                            [
                                new(AvailabilityId, "Endpoint unavailable", Severity: MonitoringSeverity.Critical),
                                new(DurationId, "Slow response", Threshold: new(SensorChannel.TotalMilliseconds, SensorThresholdDirection.Above, 1000, 900))
                            ]
                        },
                        Rows[0].TargetLabel, Time.AddDays(-2), Time.AddHours(-1));
                else if (path.EndsWith("/sensors", StringComparison.Ordinal))
                {
                    if (request.Method == HttpMethod.Post)
                    {
                        var settings = (await request.Content!.ReadFromJsonAsync<SensorSettings>(cancellationToken))!;
                        Assert.True(Approval is { } approval && SensorTargetPolicy.Grants(approval, settings.Source, settings.Target));
                        Created = new(17, CreatedId, 1, 1, settings, SensorValidation.Endpoint(settings.Target).Label, Time, Time);
                        return Json(Created);
                    }
                    var query = QueryHelpers.ParseQuery(uri.Query);
                    var candidates = FillFirstPage
                        ? Rows.Concat(Enumerable.Range(1, 19).Select(index => Rows[1] with
                            { SensorId = new Guid(index, 0, 0, new byte[8]), Name = $"Warehouse {index}" })).ToArray()
                        : Rows;
                    if (Created is { } created)
                    {
                        var kind = SensorValidation.Endpoint(created.Settings.Target).Kind;
                        candidates = [..candidates, new(created.SensorId, created.Revision, created.Settings.Name, kind, created.Settings.Source,
                            created.TargetLabel, SensorState.Unknown, [], null, null, null, null, null, created.ClientName)];
                    }
                    var rows = query.TryGetValue("search", out var search)
                        ? candidates.Where(row => row.Name.Contains(search.ToString(), StringComparison.OrdinalIgnoreCase)).ToArray() : candidates;
                    var offset = int.Parse(query["offset"].ToString(), CultureInfo.InvariantCulture);
                    var size = int.Parse(query["pageSize"].ToString(), CultureInfo.InvariantCulture);
                    value = new SensorListPage(rows.Skip(offset).Take(size).ToArray(), rows.Length, offset, size);
                }
                else value = null;
                return value is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(value);
            }

            private static HttpResponseMessage Json(object value) =>
                new(HttpStatusCode.OK) { Content = JsonContent.Create(value, value.GetType()) };

            private static SensorProbeResult Outcome(SensorTarget target) => target switch
            {
                TcpSensorTarget => Healthy with { Measurements = new(8, ConnectMilliseconds: 7) },
                DnsSensorTarget => Healthy with { Measurements = new(10, DnsAnswers: 1) },
                IcmpSensorTarget => Healthy with { Measurements = new(4, RoundTripMilliseconds: 3) },
                TlsSensorTarget => Healthy with { Measurements = new(20, ConnectMilliseconds: 7,
                    CertificateExpiresAtUtc: Time.AddDays(30), CertificateDaysRemaining: 30) },
                _ => Healthy
            };

            private static SensorRangeQuery ReadRange(Uri uri)
            {
                var query = QueryHelpers.ParseQuery(uri.Query);
                return new(DateTimeOffset.Parse(query["fromUtc"].ToString(), CultureInfo.InvariantCulture),
                    DateTimeOffset.Parse(query["toExclusiveUtc"].ToString(), CultureInfo.InvariantCulture),
                    long.TryParse(query.GetValueOrDefault("beforeOrdinal"), out var before) ? before : null,
                    Points: int.TryParse(query.GetValueOrDefault("points"), out var points) ? points : 24);
            }
        }
    }
}
