using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Web.Services.Authentication;
using NetRatel.Web.Services.SoftwareInventory;
using NetRatel.Web.Services.Tenants;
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
        await using var app = await StartAsync();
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
        var managed = dialog.GetByLabel("Managed Remote Access", new() { Exact = true });
        await managed.CheckAsync();
        await dialog.GetByLabel("Include every device in this tenant").CheckAsync();
        await Assertions.Expect(dialog.GetByText("Unsaved changes", new() { Exact = true })).ToBeVisibleAsync();
        var verify = dialog.GetByRole(AriaRole.Button, new() { Name = "Verify NetRatel identity" });
        await verify.ClickAsync();
        var prompt = page.GetByRole(AriaRole.Dialog, new() { Name = "Verify your NetRatel identity" });
        await prompt.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await Assertions.Expect(managed).ToBeCheckedAsync();
        await verify.ClickAsync();
        await prompt.GetByLabel("NetRatel password").FillAsync("synthetic-fixture");
        await prompt.GetByRole(AriaRole.Button, new() { Name = "Verify", Exact = true }).ClickAsync();
        await Assertions.Expect(verify).ToHaveCountAsync(0);
        await Assertions.Expect(dialog.GetByText("Unsaved changes", new() { Exact = true })).ToBeVisibleAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save Remote Support settings" }).ClickAsync();
        await Assertions.Expect(dialog.GetByText("Remote Support settings saved.")).ToBeVisibleAsync();
        await page.ReloadAsync();
        dialog = await OpenSettingsAsync(page);
        await Assertions.Expect(dialog.GetByLabel("Managed Remote Access", new() { Exact = true })).ToBeCheckedAsync();
        await Assertions.Expect(dialog.GetByLabel("Include every device in this tenant")).ToBeCheckedAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Save Remote Support settings" })).ToBeDisabledAsync();
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }

    [Theory]
    [InlineData(1440, 900)]
    [InlineData(390, 844)]
    public async Task All_sections_keep_the_same_frame_and_preserve_per_mode_choices(int width, int height)
    {
        await using var app = await StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        await page.GotoAsync(app.BaseAddress + "/tenants");
        var dialog = await OpenSettingsAsync(page);
        ILocator Option(string mode, string label) => dialog.GetByRole(AriaRole.Group, new() { Name = mode, Exact = true })
            .GetByRole(AriaRole.Combobox, new() { Name = label, Exact = true });
        var choices = new[]
        {
            ("Attended support", "Text paste", "False"),
            ("Attended support", "Two-way voice", "True"),
            ("Windows sign-in", "Text paste", "True"),
            ("Windows sign-in", "Microphone redirection", "True"),
            ("Managed desktop", "Text paste", "True")
        };
        var paste = Option("Attended support", "Text paste");
        await Assertions.Expect(paste.Locator("option:checked")).ToHaveTextAsync("Server default (On)");
        foreach (var (mode, label, value) in choices)
            await Option(mode, label).SelectOptionAsync(value);
        await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Verify NetRatel identity" })).ToBeVisibleAsync();

        await dialog.Locator(".support-extension-modes").ScrollIntoViewIfNeededAsync();
        var switcher = dialog.GetByLabel("Tenant section", new() { Exact = true });
        var mobile = await switcher.IsVisibleAsync();
        var tabs = dialog.Locator(".tenant-editor-sections > .mud-tabs-tabbar").GetByRole(AriaRole.Tab);
        var bar = mobile ? switcher : dialog.Locator(".tenant-editor-sections > .mud-tabs-tabbar");
        await Assertions.Expect(mobile ? switcher.Locator("option") : tabs).ToHaveCountAsync(8);
        var frame = (await dialog.BoundingBoxAsync())!;
        Assert.InRange(frame.Height, height * .85, height);
        Assert.InRange(frame.Width, width * .85, width);
        await Assertions.Expect(bar).ToBeInViewportAsync();
        var top = (await bar.BoundingBoxAsync())!.Y;
        foreach (var index in new[] { 0, 1, 2, 3, 4, 5, 7, 6 })
        {
            if (mobile)
                await switcher.SelectOptionAsync(index.ToString());
            else
                await tabs.Nth(index).ClickAsync();
            await Assertions.Expect(dialog.Locator(".tenant-editor-sections > .mud-tabs-tabbar .mud-tab").Nth(index))
                .ToHaveAttributeAsync("aria-selected", "true");
            var current = (await dialog.BoundingBoxAsync())!;
            Assert.Equal((frame.X, frame.Y, frame.Width, frame.Height), (current.X, current.Y, current.Width, current.Height));
            Assert.Equal(top, (await bar.BoundingBoxAsync())!.Y);
        }
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
        var discard = page.GetByRole(AriaRole.Dialog, new() { Name = "Unsaved tenant drafts" });
        await Assertions.Expect(discard).ToContainTextAsync("Remote Support");
        await discard.GetByRole(AriaRole.Button, new() { Name = "Keep editing" }).ClickAsync();
        await Assertions.Expect(paste).ToHaveValueAsync("False");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save Remote Support settings" }).ClickAsync();
        var prompt = page.GetByRole(AriaRole.Dialog, new() { Name = "Verify your NetRatel identity" });
        await prompt.GetByLabel("NetRatel password").FillAsync("synthetic-fixture");
        await prompt.GetByRole(AriaRole.Button, new() { Name = "Verify", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.GetByText("Remote Support settings saved.")).ToBeVisibleAsync();
        await page.ReloadAsync();
        dialog = await OpenSettingsAsync(page);
        foreach (var (mode, label, value) in choices)
            await Assertions.Expect(Option(mode, label)).ToHaveValueAsync(value);
        await Option("Attended support", "Text paste").SelectOptionAsync("");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save Remote Support settings" }).ClickAsync();
        await Assertions.Expect(dialog.GetByText("Remote Support settings saved.")).ToBeVisibleAsync();
        await Assertions.Expect(Option("Attended support", "Text paste").Locator("option:checked")).ToHaveTextAsync("Server default (On)");
        await Assertions.Expect(Option("Windows sign-in", "Microphone redirection")).ToHaveValueAsync("True");
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }

    private static Task<ClientsManagementFixtureHost> StartAsync() => ClientsManagementFixtureHost.StartAsync(services =>
    {
        services.AddSingleton<IHttpClientFactory, SettingsClients>();
        services.AddScoped<ILocalVerification, VerifyAccount>();
        services.AddScoped<ISoftwareInventoryApiService, SoftwareInventoryApiService>();
        services.AddScoped<SecretVaultApi>();
    });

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

    private sealed class VerifyAccount : ILocalVerification
    {
        public Task<int> VerifyAsync(ElementReference form, CancellationToken cancellationToken) => Task.FromResult(204);
    }

    private sealed class SettingsClients(ClientDirectoryFixtureData directory) : IHttpClientFactory
    {
        private RemoteSupportAccessMode _mode;
        private ManagedAccessPolicy _managed = new();
        private RemoteSupportExtensionSettings _extensions = new();

        public HttpClient CreateClient(string name) => new(new SettingsHandler(this)) { BaseAddress = new("https://netratel.test") };

        private sealed class SettingsHandler(SettingsClients owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.RequestUri?.AbsolutePath == "/api/v2/tenants/7/software-inventory/policy")
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new NetRatel.Shared.Contracts.SoftwareInventory.SoftwareInventoryPolicy()) };
                if (request.RequestUri?.AbsolutePath.StartsWith("/api/v2/tenants/7/jobs/retention/") == true)
                    return new(HttpStatusCode.NotFound);
                if (request.RequestUri?.AbsolutePath != "/api/v2/tenants/7/remote-support/settings")
                    return owner._directory.Respond(request);
                if (request.Method == HttpMethod.Put)
                {
                    var update = await request.Content!.ReadFromJsonAsync<UpdateRemoteSupportSettings>(ct);
                    owner._mode = Assert.IsType<RemoteSupportAccessMode>(update?.Mode);
                    if (update?.ManagedAccess is { } policy) owner._managed = policy;
                    if (update?.Extensions is { } extensions) owner._extensions = extensions;
                    return new(HttpStatusCode.NoContent);
                }
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new RemoteSupportSettings(owner._mode, true, true, [])
                    {
                        ManagedAccess = owner._managed, LocalReauthentication = true, ManagedVerificationRequired = true,
                        Extensions = owner._extensions, ExtensionDefaults = new() { AttendedPaste = true }
                    })
                };
            }
        }

        private readonly ClientDirectoryFixtureData _directory = directory;
    }
}
