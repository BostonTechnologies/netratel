using System.Net;
using System.Net.Http.Json;
using AutomationTrace.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("category", "manual-integration")]
public sealed class IncidentReportDesignerBrowserTests(ClientsManagementBrowserFixture browserFixture)
    : IClassFixture<ClientsManagementBrowserFixture>
{
    [Fact]
    public async Task Author_preview_save_reopen_and_select_a_revision_without_sending_an_incident()
    {
        var directory = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? "TestResults/playwright";
        Directory.CreateDirectory(directory);
        await using var fixture = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddSingleton<ClientDirectoryFixtureHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory, LibraryFixture>();
        });
        var connector = Guid.NewGuid();
        fixture.FlowsData.IncidentConnectors = [new(connector, 17, "Synthetic paired helpdesk", true, true, Revision: 1)];
        var flow = Assert.Single(await fixture.FlowsData.ListAsync(17));
        var graph = flow.Draft with { Nodes = flow.Draft.Nodes.Select(node => node.Kind == FlowNodeKind.CreateIncident
            ? node with { ConnectorId = connector, ConnectorRevision = 1 } : node).ToArray() };
        var original = await fixture.FlowsData.SaveAsync(17, flow.Id, new(flow.Revision, flow.Name, graph));
        var action = original.Draft.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident);
        await using var context = await browserFixture.Browser.NewContextAsync(new()
            { ViewportSize = new() { Width = 1500, Height = 1000 }, ColorScheme = ColorScheme.Light });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        var designer = page.GetByTestId("report-designer");
        var preview = designer.FrameLocator("iframe").Locator("body");
        ILocator Button(string name) => designer.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
        Task Capture(string name) => page.ScreenshotAsync(new() { Path = Path.Combine(directory, $"report-{name}.png") });

        try
        {
            var url = $"{fixture.BaseAddress}/flows?tenantId=17&draftId={original.Id:D}&nodeId={action.Id:D}";
            await page.GotoAsync(url);
            await page.GetByLabel("Report format").SelectOptionAsync("netratel");
            await page.GetByTestId("native-report-create").ClickAsync();
            await Assertions.Expect(preview).ToContainTextAsync("4 GiB");
            await designer.GetByLabel("Synthetic sample").SelectOptionAsync("CPU");
            await Assertions.Expect(preview).ToContainTextAsync("96%");
            await Capture("monitoring");
            await Button("Close designer").ClickAsync();
            await Button("Discard changes").ClickAsync();
            await Assertions.Expect(designer).ToHaveCountAsync(0);
            await page.GetByLabel("Alert source", new() { Exact = true }).SelectOptionAsync("sensor");
            await page.GetByTestId("native-report-create").ClickAsync();
            await Assertions.Expect(preview).ToContainTextAsync("503 Service Unavailable");
            await Assertions.Expect(designer.Locator("iframe")).ToHaveAttributeAsync("sandbox", "");
            await designer.GetByLabel("Report name").FillAsync("Storefront availability");
            await Capture("sensor");
            await Button("Paragraph").ClickAsync();
            await designer.GetByLabel("Search source fields").FillAsync("HTTP status");
            await Button("Insert HTTP status").PressAsync("Enter");
            await Assertions.Expect(preview.Locator("p").Filter(new() { HasTextRegex = new("^503$") })).ToHaveCountAsync(1);
            await Button("Bold text").ClickAsync();
            await Assertions.Expect(preview.Locator("strong").Filter(new() { HasTextRegex = new("^503$") })).ToHaveCountAsync(1);
            await Button("Move up").ClickAsync();
            await Assertions.Expect(preview.Locator("p").First).ToHaveTextAsync("503");
            await Button("Condition").ClickAsync();
            await designer.GetByLabel("Show when field is available").SelectOptionAsync("alert.sensorHttpStatus");
            await designer.GetByLabel("Synthetic sample").SelectOptionAsync("DNS failure");
            await Assertions.Expect(preview).ToContainTextAsync("DNS name");
            await Assertions.Expect(preview).Not.ToContainTextAsync("Severity · Critical");
            await Button("Undo").ClickAsync();
            await Assertions.Expect(preview).ToContainTextAsync("Severity · Critical");
            await Button("Redo").ClickAsync();
            await designer.GetByLabel("Synthetic sample").SelectOptionAsync("HTTP 503");
            await Button("History").ClickAsync();
            await designer.GetByLabel("Maximum readings").SelectOptionAsync("3");
            await Assertions.Expect(preview.Locator("table:has(thead) tbody tr")).ToHaveCountAsync(3);
            await designer.GetByLabel("Search source fields").ClearAsync();
            await Button("HTML").ClickAsync();
            await Assertions.Expect(designer.Locator(".monaco-editor")).ToBeVisibleAsync();
            var editor = designer.Locator(".monaco-editor").First;
            await editor.ClickAsync();
            await page.Keyboard.PressAsync("Control+End");
            await page.Keyboard.PressAsync("Enter");
            await page.Keyboard.InsertTextAsync("<p>Follow the response checklist.</p>");
            await Assertions.Expect(preview).ToContainTextAsync("Follow the response checklist.");
            await Button("Toggle preview theme").ClickAsync();
            await Assertions.Expect(preview).ToHaveCSSAsync("background-color", "rgb(21, 31, 45)");
            await Capture("code");
            await Button("Visual").ClickAsync();
            await Assertions.Expect(preview).ToContainTextAsync("Follow the response checklist.");
            await Button("Staff report").ClickAsync();
            await Assertions.Expect(preview).ToContainTextAsync("UnexpectedStatus");
            await Capture("staff");
            await Button("Toggle plain text").ClickAsync();
            await Assertions.Expect(designer.Locator("pre")).ToContainTextAsync("Probe evidence");
            await Button("Toggle plain text").ClickAsync();
            await Button("Save draft").ClickAsync();
            await Assertions.Expect(designer.GetByText("Draft saved.")).ToBeVisibleAsync();
            await Button("Close designer").ClickAsync();
            await Assertions.Expect(designer).ToHaveCountAsync(0);
            await page.GetByTestId("native-report-manage").ClickAsync();
            await page.GetByTestId("native-report-library").GetByText("Storefront availability").ClickAsync();
            await Assertions.Expect(preview).ToContainTextAsync("Follow the response checklist.");
            await Assertions.Expect(preview).Not.ToContainTextAsync("UnexpectedStatus");
            await Button("Publish").ClickAsync();
            await Assertions.Expect(Button("Use revision 1")).ToBeEnabledAsync();
            await designer.GetByLabel("Inspect report revision").SelectOptionAsync("1");
            await Assertions.Expect(Button("Save draft")).ToBeDisabledAsync();
            await designer.GetByLabel("Inspect report revision").SelectOptionAsync("0");
            await Assertions.Expect(Button("Use revision 1")).ToBeEnabledAsync();
            await page.SetViewportSizeAsync(390, 844);
            Assert.True(await designer.EvaluateAsync<bool>("d => d.scrollWidth <= d.clientWidth + 1"));
            await Capture("narrow");
            await Button("Use revision 1").ClickAsync();
            await Assertions.Expect(designer).ToBeHiddenAsync();
            await Assertions.Expect(page.GetByText("Storefront availability · revision 1")).ToBeVisibleAsync();
            // Start another editor session in dark mode and reuse the saved report from the library.
            Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
            await page.CloseAsync();
            page = await context.NewPageAsync();
            page.PageError += (_, error) => errors.Add(error);
            designer = page.GetByTestId("report-designer");
            preview = designer.FrameLocator("iframe").Locator("body");
            await page.SetViewportSizeAsync(1366, 900);
            await page.AddInitScriptAsync("if (window === window.top) localStorage.setItem('netratel.theme.preference', 'dark');");
            await page.GotoAsync(url);
            await page.Locator("html[data-netratel-theme='dark']").WaitForAsync();
            await page.GetByLabel("Report format").SelectOptionAsync("netratel");
            await page.GetByLabel("Alert source", new() { Exact = true }).SelectOptionAsync("sensor");
            await page.GetByTestId("native-report-manage").ClickAsync();
            await page.GetByTestId("native-report-library").GetByText("Storefront availability").ClickAsync();
            await Assertions.Expect(preview).ToContainTextAsync("Follow the response checklist.");
            await Button("Toggle preview theme").ClickAsync();
            await Button("Paragraph").ClickAsync();
            await designer.GetByLabel("Search source fields").FillAsync("Poll interval");
            await Button("Insert Poll interval").DragToAsync(designer.Locator("article.selected"));
            await Assertions.Expect(preview.Locator("p").Filter(new() { HasTextRegex = new("^60$") })).ToHaveCountAsync(1);
            await designer.GetByLabel("Search source fields").ClearAsync();
            await Button("Staff report").ClickAsync();
            await Assertions.Expect(preview).ToContainTextAsync("UnexpectedStatus");
            await Capture("dark");
            await Button("Close designer").ClickAsync();
            await Button("Discard changes").ClickAsync();
            await Assertions.Expect(designer).ToBeHiddenAsync();
            Assert.Equal(0, fixture.FlowsData.PublishCalls);
            Assert.Equal(0, fixture.FlowsData.DryRunCalls);
            Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
            Assert.Empty(errors);
        }
        catch
        {
            await Capture("failure");
            throw;
        }
    }

    // A browser component fixture. The renderer and Flow editor are real. Only HTTP persistence
    // and connector lookup are synthetic, with no dispatch or receiver endpoint.
    private sealed class LibraryFixture(ClientDirectoryFixtureHttpClientFactory other) : HttpMessageHandler, IHttpClientFactory
    {
        private IncidentReportDocument? _document;

        public HttpClient CreateClient(string name) => name == "FlowsApi"
            ? new HttpClient(this, disposeHandler: false) { BaseAddress = new("https://reports.example.test") }
            : other.CreateClient(name);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            const string library = "/api/v2/tenants/17/incident-reports";
            if (path.EndsWith("/incident-templates", StringComparison.Ordinal))
            {
                var standard = new IncidentPresentationReference("standard", "system-alert", "1",
                    AutomationTraceContract.ContextVersion, new('a', 64), new('b', 64));
                return Response(new RatelDeskIncidentPresentationCatalogue(new(AutomationTraceContract.IncidentVersion,
                    AutomationTraceContract.ContextVersion, standard, "https://desk.example.test/create", "https://desk.example.test/catalogue",
                    "https://desk.example.test/preview", "rateldesk.incident-templates.read", "https://desk.example.test"), []));
            }
            if (path == library && request.Method == HttpMethod.Get)
                return Response<IncidentReportSummary[]>(_document is null ? [] : [_document.Summary]);
            if (path == library + "/validate" || path == library + "/preview")
            {
                var preview = (await request.Content!.ReadFromJsonAsync<IncidentReportPreview>(ct))!;
                return path.EndsWith("/validate", StringComparison.Ordinal)
                    ? Response(IncidentReportRenderer.Validate(preview.Definition))
                    : Response(IncidentReportRenderer.Preview(preview.Definition, preview.Sample));
            }
            if (path == library && request.Method == HttpMethod.Post)
            {
                var draft = (await request.Content!.ReadFromJsonAsync<SaveIncidentReport>(ct))!;
                _document = new(new(Guid.NewGuid(), draft.Name, draft.Definition.SourceKind, 1, 0, null, false), draft.Definition);
                return Response(_document);
            }
            if (_document?.Summary is { } report)
            {
                var address = $"{library}/{report.Id:D}";
                if (path == address || path == address + "/revisions/1") return Response(_document);
                if (path == address + "/publish")
                {
                    var change = (await request.Content!.ReadFromJsonAsync<IncidentReportChange>(ct))!;
                    Assert.Equal(report.Version, change.ExpectedVersion);
                    var pin = new IncidentPresentationReference(AuthoredIncidentContract.Mode, $"{report.SourceKind}:{report.Id:D}",
                        "1", AutomationTraceContract.AlertContextVersion, new('c', 64), new('d', 64));
                    _document = _document with { Summary = report with { Version = 2, PublishedRevision = 1, Published = pin } };
                    return Response(_document);
                }
            }
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Response<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
