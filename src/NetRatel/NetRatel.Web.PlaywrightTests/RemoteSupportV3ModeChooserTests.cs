using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Web.Services.RemoteSupport;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class RemoteSupportV3ModeChooserTests(ClientsManagementBrowserFixture browser)
    : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(1280, 800)]
    [InlineData(390, 844)]
    public async Task Fleet_support_shows_managed_desktop_and_the_unavailable_Windows_sign_in_mode(int width, int height)
    {
        await using var host = await ClientsManagementFixtureHost.StartAsync(services =>
            services.AddScoped<RemoteSupportV3ApiService>());
        host.ClientDirectory.EnableManagedDesktop = true;
        await using var context = await browser.Browser.NewContextAsync(new()
            { ViewportSize = new() { Width = width, Height = height }, ColorScheme = ColorScheme.Dark });
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.BaseAddress + "/clients", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByRole(AriaRole.Button, new() { Name = "Open remote support", Exact = true }).First.ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Remote Support", Exact = true });
        await Assertions.Expect(dialog.GetByRole(AriaRole.Radio, new() { Name = "Remote Assistance", Exact = true })).ToBeCheckedAsync();
        var desktop = dialog.GetByRole(AriaRole.Radio, new() { Name = "Managed desktop access", Exact = true });
        await Assertions.Expect(desktop).ToBeEnabledAsync();
        var signIn = dialog.GetByRole(AriaRole.Radio, new() { Name = "Managed Remote Access", Exact = true });
        await Assertions.Expect(signIn).ToBeDisabledAsync();
        await Assertions.Expect(dialog.GetByText("Provider unavailable", new() { Exact = true })).ToBeVisibleAsync();
        var target = dialog.GetByRole(AriaRole.Combobox, new() { Name = "Windows session", Exact = true });
        await Assertions.Expect(target).ToMatchAriaSnapshotAsync("""- combobox "Windows session": Windows desktop · Session 2""");
        var request = dialog.GetByRole(AriaRole.Button, new() { Name = "Request view", Exact = true });
        await Assertions.Expect(request).ToBeDisabledAsync();
        var reason = dialog.GetByRole(AriaRole.Textbox, new() { Name = "Reason for support", Exact = true });
        await reason.FillAsync("CCTV display maintenance");
        await reason.PressAsync("Tab");
        await Assertions.Expect(request).ToBeEnabledAsync();
        Assert.True(await dialog.EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth + 1"));
        await SaveScreenshotAsync(page, $"netratel-remote-support-access-modes-{width}.png");

        await desktop.CheckAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Open managed desktop", Exact = true })).ToBeEnabledAsync();
        await Assertions.Expect(target).ToMatchAriaSnapshotAsync("""- combobox "Windows session": DISPLAY-PC\CctvDisplay · Session 8""");
        await Assertions.Expect(dialog.GetByText("Viewing authorized", new() { Exact = true })).ToBeVisibleAsync();
        await SaveScreenshotAsync(page, $"netratel-remote-support-managed-desktop-{width}.png");
    }

    [Fact]
    public async Task Tenant_settings_show_the_saved_policy_and_default_session_limits()
    {
        await using var host = await ClientsManagementFixtureHost.StartAsync();
        host.ClientDirectory.EnableManagedDesktop = true;
        await using var context = await browser.Browser.NewContextAsync(new()
            { ViewportSize = new() { Width = 1440, Height = 950 }, ColorScheme = ColorScheme.Dark });
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.BaseAddress + "/tenants", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByRole(AriaRole.Button, new() { Name = "Manage Visual fixture", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Edit Tenant", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Tab, new() { Name = "Remote Support", Exact = true }).ClickAsync();
        var settings = page.GetByRole(AriaRole.Region, new() { Name = "Remote Support settings", Exact = true });
        await Assertions.Expect(settings.GetByText("Enabled", new() { Exact = true })).ToHaveCountAsync(2);
        await Assertions.Expect(settings.GetByText("Windows sign-in", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(settings.GetByText("Managed desktop access", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(settings.GetByText("No desktop enrollment is needed.", new() { Exact = false })).ToBeVisibleAsync();
        await Assertions.Expect(settings.GetByLabel("Maximum support session")).ToHaveValueAsync("30");
        await Assertions.Expect(settings.GetByLabel("Consent timeout")).ToHaveValueAsync("120");
        await SaveScreenshotAsync(page, "netratel-remote-support-tenant-settings.png");
    }

    private static async Task SaveScreenshotAsync(IPage page, string filename)
    {
        if (Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") is not { Length: > 0 } directory)
            return;
        Directory.CreateDirectory(directory);
        await page.ScreenshotAsync(new() { Path = Path.Combine(directory, filename), Animations = ScreenshotAnimations.Disabled });
    }
}
