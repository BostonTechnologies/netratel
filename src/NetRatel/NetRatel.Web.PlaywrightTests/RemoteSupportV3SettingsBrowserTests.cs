using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class RemoteSupportV3SettingsBrowserTests(ClientsManagementBrowserFixture browser)
    : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(1280, 800)]
    [InlineData(390, 844)]
    public async Task Tenant_settings_fit_and_save_with_a_small_keyboard_accessible_button(int width, int height)
    {
        await using var app = await ClientsManagementFixtureHost.StartAsync(services =>
            services.AddSingleton<IHttpClientFactory, SettingsClients>());
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        await page.GotoAsync(app.BaseAddress + "/tenants");
        var dialog = await OpenSettingsAsync(page);
        var access = dialog.GetByRole(AriaRole.Combobox, new() { Name = "Tenant access", Exact = true });
        var save = dialog.GetByRole(AriaRole.Button, new() { Name = "Save Remote Support settings", Exact = true });
        await Assertions.Expect(access).ToHaveTextAsync("Disabled");
        await Assertions.Expect(save).ToBeDisabledAsync();

        var bounds = await access.BoundingBoxAsync();
        var saveBounds = await save.BoundingBoxAsync();
        Assert.NotNull(bounds);
        Assert.NotNull(saveBounds);
        Assert.InRange(bounds.Width, 100, 432);
        Assert.InRange(saveBounds.Width, 24, 48);
        Assert.True(bounds.X >= 0 && saveBounds.X + saveBounds.Width <= width);

        await access.PressAsync("Space");
        await page.GetByRole(AriaRole.Option, new() { Name = "All devices · View only", Exact = true }).ClickAsync();
        await Assertions.Expect(save).ToBeEnabledAsync();
        await save.PressAsync("Enter");
        await Assertions.Expect(dialog.GetByText("Remote Support settings saved.")).ToBeVisibleAsync();
        await Assertions.Expect(save).ToBeDisabledAsync();

        await page.ReloadAsync();
        dialog = await OpenSettingsAsync(page);
        await Assertions.Expect(dialog.GetByRole(AriaRole.Combobox, new() { Name = "Tenant access", Exact = true }))
            .ToHaveTextAsync("All devices · View only");
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }

    private static async Task<ILocator> OpenSettingsAsync(IPage page)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "Manage Visual fixture", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Edit Tenant", Exact = true }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog);
        var sections = dialog.GetByLabel("Tenant section", new() { Exact = true });
        await sections.WaitForAsync(new() { State = WaitForSelectorState.Attached });
        if (await sections.IsVisibleAsync())
            await sections.SelectOptionAsync(new SelectOptionValue { Label = "Remote Support" });
        else
            await dialog.GetByRole(AriaRole.Tab, new() { Name = "Remote Support", Exact = true }).ClickAsync();
        return dialog;
    }

    private sealed class SettingsClients(ClientDirectoryFixtureData directory) : IHttpClientFactory
    {
        private RemoteSupportAccessMode _mode;

        public HttpClient CreateClient(string name) => new(new SettingsHandler(this)) { BaseAddress = new("https://netratel.test") };

        private sealed class SettingsHandler(SettingsClients owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.RequestUri?.AbsolutePath != "/api/v2/tenants/7/remote-support/settings")
                    return owner._directory.Respond(request);
                if (request.Method == HttpMethod.Put)
                {
                    var update = await request.Content!.ReadFromJsonAsync<UpdateRemoteSupportSettings>(ct);
                    owner._mode = Assert.IsType<RemoteSupportAccessMode>(update?.Mode);
                    return new(HttpStatusCode.NoContent);
                }
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new RemoteSupportSettings(owner._mode, true, true, [])) };
            }
        }

        private readonly ClientDirectoryFixtureData _directory = directory;
    }
}
