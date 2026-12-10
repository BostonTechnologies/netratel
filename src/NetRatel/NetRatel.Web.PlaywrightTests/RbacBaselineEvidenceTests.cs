using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Web.Services.Access;
using NetRatel.Web.Services.Monitoring;
using NetRatel.Web.Services.Search;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class RbacBaselineEvidenceTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Fact]
    public async Task Capture_Fleet_search_and_Monitoring_before_changes()
    {
        var monitoring = new FixtureMonitoringApi();
        var permissionRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permissionsReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitoring.ReadPermissions = async (tenant, ct) =>
        {
            permissionRequested.TrySetResult();
            await permissionsReady.Task.WaitAsync(ct);
            return new(tenant, false, false, false, false, false, false)
            { CanReadAlerts = true, CanReadAlertHistory = true, CanReadMetrics = false };
        };
        await using var host = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddScoped<IGlobalSearchService, GlobalSearchService>();
            services.AddSingleton<IAccessAdministrationApiService>(new FixtureAccessAdministrationApiService(restricted: true));
            services.AddSingleton<IMonitoringApiService>(monitoring);
        });
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1366, Height = 900 } });
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.BaseAddress + "/clients");
        await Assertions.Expect(page.GetByTestId("client-card").First).ToBeVisibleAsync();
        await CaptureAsync(page, "beta41-fleet");

        await page.GetByTestId("global-search").ClickAsync();
        var search = page.Locator(".global-search-panel");
        await Assertions.Expect(search.GetByText("Scripts", new() { Exact = true })).ToBeVisibleAsync();
        await CaptureAsync(page, "beta41-search");

        await page.EvaluateAsync("() => Blazor.navigateTo('/monitoring?tenantId=1&view=active')");
        try
        {
            await permissionRequested.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Assertions.Expect(page.GetByTestId("monitoring-tab-manage")).ToBeVisibleAsync();
            await CaptureAsync(page, "beta41-monitoring-awaiting-permissions");
        }
        finally
        {
            permissionsReady.TrySetResult();
        }
        await Assertions.Expect(page.GetByTestId("monitoring-tab-manage")).ToHaveCountAsync(0);
    }

    private static Task CaptureAsync(IPage page, string name)
    {
        var root = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.GetFullPath("TestResults/playwright");
        Directory.CreateDirectory(root);
        return page.ScreenshotAsync(new() { Path = Path.Combine(root, name + ".png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
    }
}
