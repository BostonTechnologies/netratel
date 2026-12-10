using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Web.Services.Access;
using NetRatel.Web.Services.Search;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class RestrictedFleetBrowserTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Fact]
    public async Task Fleet_and_search_use_the_authorized_current_projection()
    {
        await using var host = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddScoped<IGlobalSearchService, GlobalSearchService>();
            services.AddSingleton<IAccessAdministrationApiService>(new FixtureAccessAdministrationApiService(restricted: true));
        });
        host.ClientDirectory.RestrictedFleet = true;
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1366, Height = 900 } });
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.BaseAddress + "/clients");
        var live = page.GetByTestId("client-card").Filter(new() { HasText = "gateway-agent-01" });
        await Assertions.Expect(live.GetByTestId("client-telemetry-status")).ToContainTextAsync("Live");
        await Assertions.Expect(live).ToContainTextAsync("37.5%");
        await Assertions.Expect(live).ToContainTextAsync("20 of 80 GB used");
        var historicalOnly = page.GetByTestId("client-card").Filter(new() { HasText = "registered-offline-agent" });
        await Assertions.Expect(historicalOnly.GetByTestId("client-telemetry-status")).ToHaveTextAsync("Restricted");
        await Assertions.Expect(historicalOnly.GetByTestId("client-telemetry-grid")).ToHaveCountAsync(0);
        await CaptureAsync(page, "restricted-fleet-after");

        await page.GetByTestId("global-search").ClickAsync();
        var search = page.Locator(".global-search-panel");
        await Assertions.Expect(search.Locator(".global-search-section-list button")).ToHaveTextAsync(["Clients"]);
        await CaptureAsync(page, "restricted-search-empty-after");
        await search.GetByRole(AriaRole.Textbox).FillAsync("gateway");
        await Assertions.Expect(search.Locator(".global-search-result")).ToContainTextAsync("gateway-agent-01");
        await Assertions.Expect(search.Locator(".global-search-group-title")).ToHaveTextAsync(["Clients"]);
        await CaptureAsync(page, "restricted-search-result-after");
    }

    private static Task CaptureAsync(IPage page, string name)
    {
        var root = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.GetFullPath("TestResults/playwright");
        Directory.CreateDirectory(root);
        return page.ScreenshotAsync(new() { Path = Path.Combine(root, name + ".png"), FullPage = true });
    }
}
