using AutomationTrace.Contracts;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("category", "manual-integration")]
public sealed class RatelDeskQueuePickerBrowserTests(ClientsManagementBrowserFixture browserFixture) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(390, 844)]
    [InlineData(1366, 768)]
    public async Task Search_select_save_and_convert_a_route_by_keyboard(int width, int height)
    {
        await using var fixture = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddSingleton<ClientDirectoryFixtureHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory, QueueFixtures>();
        });
        var connector = Guid.NewGuid();
        fixture.FlowsData.IncidentConnectors = [new(connector, 17, "Synthetic paired helpdesk", true, true, Revision: 1)];
        await using var context = await browserFixture.Browser.NewContextAsync(new()
        { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        await page.GotoAsync(fixture.BaseAddress + "/flows?tenantId=17");
        await page.GetByTestId("flow-edit").First.ClickAsync();
        await Assertions.Expect(page.GetByTestId("flow-close")).ToBeFocusedAsync();
        await page.Locator("[data-node-kind=CreateIncident] [data-testid=flow-node-settings]").ClickAsync();
        await Assertions.Expect(page.GetByTestId("flow-properties").Locator(":scope > header")).ToBeFocusedAsync();
        await page.GetByTestId("flow-connector").ClickAsync();
        await page.Locator($"[data-connector-id='{connector:D}']").ClickAsync();
        await page.GetByTestId("flow-configuration-apply").ClickAsync();
        var picker = page.GetByRole(AriaRole.Button, new() { Name = "Assign to support group or queue" });
        await Assertions.Expect(picker).ToBeEnabledAsync();
        await picker.FocusAsync();
        await Assertions.Expect(picker).ToBeFocusedAsync();
        await picker.PressAsync("Enter");
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Assign to support group or queue" });
        var search = dialog.GetByLabel("Search approved groups");
        await Assertions.Expect(search).ToBeVisibleAsync();
        await search.FillAsync("Regional 121");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Regional 121" }).PressAsync("Enter");
        await dialog.GetByTestId("flow-configuration-apply").ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(picker).ToHaveTextAsync("Regional 121");
        await page.GetByTestId("flow-convert-action-group").ClickAsync();
        await page.GetByTestId("flow-manage-action-group").ClickAsync();
        await Assertions.Expect(picker).ToHaveTextAsync("Regional 121");
        await page.Keyboard.PressAsync("Escape");
        await page.GetByTestId("flow-save").ClickAsync();
        await Assertions.Expect(page.GetByTestId("flow-result")).ToContainTextAsync("Draft saved");
        Assert.Equal("regional-121", fixture.FlowsData.SavedGraph!.Nodes.Single(node => node.Kind == FlowNodeKind.ActionGroup)
            .Actions!.Single().SupportGroup!.Id);
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }

    [Theory]
    [InlineData(1366, 768, 1, false)]
    [InlineData(390, 844, 1, true)]
    [InlineData(640, 400, 2, true)]
    public async Task Synthetic_report_opens_in_native_top_layer_and_restores_focus(int width, int height, int scale, bool fullscreen)
    {
        await using var fixture = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddSingleton<ClientDirectoryFixtureHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory, QueueFixtures>();
        });
        var connector = Guid.NewGuid();
        fixture.FlowsData.IncidentConnectors = [new(connector, 17, "Synthetic paired helpdesk", true, true, Revision: 1)];
        var definition = Assert.Single(await fixture.FlowsData.ListAsync(17));
        var graph = definition.Draft with { Nodes = definition.Draft.Nodes.Select(node => node.Kind == FlowNodeKind.CreateIncident
            ? node with { ConnectorId = connector, ConnectorRevision = 1, IncidentPresentation = QueueHandler.ReportTemplate } : node).ToArray() };
        var saved = await fixture.FlowsData.SaveAsync(17, definition.Id, new(definition.Revision, definition.Name, graph));
        var incident = saved.Draft.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident);
        var saves = fixture.FlowsData.SaveCalls;

        await using var context = scale == 2 ? await browserFixture.OpenAt200PercentZoomAsync() :
            await browserFixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
        await page.GotoAsync($"{fixture.BaseAddress}/flows?tenantId=17&draftId={saved.Id:D}&nodeId={incident.Id:D}");
        Assert.Equal(scale, await page.EvaluateAsync<double>("window.devicePixelRatio"));
        if (fullscreen)
        {
            await page.GetByTestId("flow-focus").ClickAsync();
            await Assertions.Expect(page.GetByTestId("flow-focus")).ToHaveAttributeAsync("aria-pressed", "true");
        }
        var launcher = page.GetByTestId("incident-report-preview");
        await launcher.FocusAsync();
        await launcher.PressAsync("Enter");
        var report = page.GetByTestId("incident-report-dialog");
        await Assertions.Expect(report).ToBeVisibleAsync();
        await Assertions.Expect(report.GetByText("Synthetic capacity incident")).ToBeVisibleAsync();
        await Assertions.Expect(report.Locator("iframe")).ToHaveAttributeAsync("sandbox", "");
        await Assertions.Expect(report.FrameLocator("iframe").GetByText("Synthetic incident evidence")).ToBeVisibleAsync();
        await Assertions.Expect(report.Locator("[data-flow-dialog-title]")).ToBeFocusedAsync();
        var directory = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? "TestResults/playwright";
        Directory.CreateDirectory(directory);
        await ClientsManagementBrowserFixture.CaptureViewportAsync(page, Path.Combine(directory, $"flow-report-{width}x{height}.png"), nativeZoom: scale == 2);
        var nodes = await page.GetByTestId("flow-node-title").CountAsync();
        await page.Keyboard.PressAsync("Delete");
        await page.Keyboard.PressAsync("Control+z");
        await Assertions.Expect(page.GetByTestId("flow-node-title")).ToHaveCountAsync(nodes);
        for (var index = 0; index < 5; index++)
        {
            await page.Keyboard.PressAsync("Tab");
            Assert.True(await report.EvaluateAsync<bool>("dialog => dialog.contains(document.activeElement)"));
        }
        var bounds = (await report.BoundingBoxAsync())!;
        Assert.InRange(bounds.Width, Math.Min(width - 40, 900), width);
        Assert.InRange(bounds.Height, 1, await page.EvaluateAsync<float>("window.innerHeight"));
        Assert.InRange(bounds.X, 1, width - bounds.Width);
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(report).ToBeHiddenAsync();
        await Assertions.Expect(launcher).ToBeFocusedAsync();
        await Assertions.Expect(page.GetByTestId("flow-save")).ToBeDisabledAsync();

        await page.GetByTestId("flow-convert-action-group").ClickAsync();
        await page.GetByTestId("flow-manage-action-group").ClickAsync();
        var group = page.GetByRole(AriaRole.Dialog, new() { Name = "Manage actions", Exact = true });
        await launcher.ClickAsync();
        await Assertions.Expect(report).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(report).ToBeHiddenAsync();
        await Assertions.Expect(group).ToBeVisibleAsync();
        await Assertions.Expect(launcher).ToBeFocusedAsync();
        Assert.Equal(saves, fixture.FlowsData.SaveCalls);
        Assert.Equal(0, fixture.FlowsData.PublishCalls);
        Assert.Equal(0, fixture.FlowsData.DryRunCalls);
    }

    private sealed class QueueFixtures(ClientDirectoryFixtureHttpClientFactory other) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => name == "FlowsApi"
            ? new HttpClient(new QueueHandler()) { BaseAddress = new("https://queue-fixture.example.test") } : other.CreateClient(name);
    }

    private sealed class QueueHandler : HttpMessageHandler
    {
        private static readonly RatelDeskSupportGroup[] Groups = Enumerable.Range(1, 125)
            .Select(index => new RatelDeskSupportGroup($"regional-{index}", $"Regional {index:000}")).ToArray();

        internal static IncidentPresentationReference ReportTemplate { get; } =
            new("template", "synthetic-capacity", "3", AutomationTraceContract.ContextVersion, new('a', 64), new('b', 64));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/incident-templates/preview", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new IncidentTemplatePreview("Synthetic capacity incident", "Synthetic",
                        "<h1>Synthetic incident evidence</h1><p>Capacity threshold crossed on synthetic-node.example.test.</p>",
                        "Synthetic evidence", ReportTemplate))
                });
            if (path.EndsWith("/incident-templates", StringComparison.Ordinal))
            {
                var capability = new RatelDeskIncidentPresentationCapability(AutomationTraceContract.IncidentVersion, AutomationTraceContract.ContextVersion,
                    ReportTemplate with { Mode = "standard" }, "https://desk.example.test/create", "https://desk.example.test/catalogue",
                    "https://desk.example.test/preview", "rateldesk.incident-templates.read", "https://desk.example.test");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new RatelDeskIncidentPresentationCatalogue(capability,
                        [new(ReportTemplate.TemplateId, "Synthetic capacity report", "demo", "netratel-internal-incident",
                            ["monitoring"], ReportTemplate, false, false)]))
                });
            }
            if (!path.EndsWith("/support-groups", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            var term = query.TryGetValue("q", out var search) ? search.ToString() : "";
            var groups = Groups.Where(group => group.Name.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                (!query.TryGetValue("id", out var id) || group.Id == id.ToString()))
                .Take(int.Parse(query["take"].ToString(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new RatelDeskSupportGroupResult(RatelDeskSupportGroupStatus.Available, "queue-lookup-verified", groups)) });
        }
    }
}
