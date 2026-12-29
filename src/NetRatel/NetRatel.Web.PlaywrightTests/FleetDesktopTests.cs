using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using NetRatel.Web.Services.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Web.Services.RemoteSupport;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class FleetDesktopTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    private sealed class FixtureVerification(IJSRuntime js) : ILocalVerification
    {
        public async Task<int> VerifyAsync(ElementReference form, CancellationToken cancellationToken) =>
            await js.InvokeAsync<int>("netratelSessionRenewal.verifyLocal", cancellationToken, form, "fixture", "fixture");
    }

    [Fact]
    public async Task Local_verification_preserves_the_draft_and_refreshes_eligibility_without_opening_a_viewer()
    {
        await using var host = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddScoped<RemoteSupportV3ApiService>();
            services.AddScoped<ILocalVerification, FixtureVerification>();
        }, https: true);
        var directory = host.ClientDirectory;
        directory.EnableManagedDesktop = directory.WindowsSignIn = directory.VerifyLocal = true;
        directory.ProfileName = null;
        await using var context = await browser.Browser.NewContextAsync(new()
            { ViewportSize = new() { Width = 1366, Height = 768 }, ColorScheme = ColorScheme.Dark, IgnoreHTTPSErrors = true });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(9000);
        var attempts = 0;
        await page.RouteAsync("**/api/v2/local-auth/reauthenticate", async route =>
        {
            Assert.Equal("1", route.Request.Headers["x-netratel-account-request"]);
            await route.FulfillAsync(new() { Status = ++attempts == 1 ? 400 : 204 });
        });
        await page.RouteAsync("**/auth/session/local-token", route =>
            route.FulfillAsync(new() { Json = new { token = "verification" } }));
        await page.RouteAsync("**/auth/session/local", async route =>
        {
            Assert.Equal("verification", route.Request.Headers["requestverificationtoken"]);
            directory.VerifyLocal = false;
            await route.FulfillAsync(new() { Status = 204 });
        });
        await page.GotoAsync(host.BaseAddress + "/clients", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.AddScriptTagAsync(new() { Url = host.BaseAddress + "/js/session-renewal.js" });
        await page.GetByRole(AriaRole.Button, new() { Name = "Open remote support", Exact = true }).First.ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Remote Support", Exact = true });
        var draft = dialog.GetByLabel("Reason for support");
        await draft.FillAsync("Lab access");
        var verify = dialog.GetByRole(AriaRole.Button, new() { Name = "Verify NetRatel identity" });
        await verify.ClickAsync();
        var modal = page.GetByRole(AriaRole.Dialog, new() { Name = "Verify your NetRatel identity" });
        await modal.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await Assertions.Expect(draft).ToHaveValueAsync("Lab access");
        await verify.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        var password = modal.GetByLabel("NetRatel password");
        await password.WaitForAsync();
        if (Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") is { } output)
            await modal.ScreenshotAsync(new() { Path = Path.Combine(output, "verification.png") });
        await password.FillAsync("fixture");
        await password.PressAsync("Enter");
        await Assertions.Expect(modal.GetByRole(AriaRole.Alert)).ToContainTextAsync("Verification failed");
        await Assertions.Expect(password).ToHaveValueAsync("");
        await password.FillAsync("fixture");
        await password.PressAsync("Enter");
        await Assertions.Expect(modal).ToHaveCountAsync(0);
        await Assertions.Expect(dialog.Locator("h2[tabindex]")).ToBeFocusedAsync();
        await Assertions.Expect(draft).ToHaveValueAsync("Lab access");
        await dialog.GetByRole(AriaRole.Radio, new() { Name = "Managed Remote Access", Exact = true }).CheckAsync();
        await dialog.GetByLabel("Use KeyStore credential").CheckAsync();
        await Assertions.Expect(dialog.GetByText("No eligible saved credentials.")).ToBeVisibleAsync();
        directory.ProfilesDenied = true;
        await dialog.GetByLabel("Refresh credential profiles").ClickAsync();
        await Assertions.Expect(dialog.GetByText("You don’t have permission to use saved credentials for this Client.")).ToBeVisibleAsync();
        await Assertions.Expect(dialog.Locator(".credential-summary")).ToBeDisabledAsync();
        Assert.Equal(2, attempts);
        Assert.EndsWith("/clients", page.Url, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fleet_windows_viewer_retains_display_and_input_across_layouts(bool saved)
    {
        await using var host = await ClientsManagementFixtureHost.StartAsync(s => s.AddScoped<RemoteSupportV3ApiService>(), https: true);
        host.ClientDirectory.EnableManagedDesktop = host.ClientDirectory.WindowsSignIn = true;
        if (saved) host.ClientDirectory.ProfileName = "Fixture credential · Windows support · Test workstations · Maintenance staff · Managed remote administration · Regional operations";
        await using var context = await browser.Browser.NewContextAsync(new()
            { ViewportSize = new() { Width = 1366, Height = 768 }, ColorScheme = saved ? ColorScheme.Dark : ColorScheme.Light, IgnoreHTTPSErrors = true });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(9000);
        await page.AddInitScriptAsync("""
            const Native = WebSocket;
            window.sessions = 0;
            window.messages = [];
            window.WebSocket = class extends Native {
                constructor(url, protocol) {
                    if (protocol !== 'netratel.windows.v1') { super(url, protocol); return; }
                    const socket = { readyState: 0, bufferedAmount: 0, close() {this.readyState = 3;},
                        send(text) { messages.push(JSON.parse(text)); } };
                    sessions++;
                    queueMicrotask(() => {
                        socket.readyState = 1;
                        socket.onopen();
                        socket.onmessage({data:'8.nr-state,8.retrying;8.nr-state,12.tunnel_ready;8.nr-state,17.provider_attached;'});
                        socket.onmessage({data:'4.size,1.0,4.1920,4.1080;4.rect,1.0,1.0,1.0,4.1920,4.1080;5.cfill,2.12,1.0,2.40,2.80,3.122,3.255;4.sync,1.1,1.0;'});
                    });
                    return socket;
                }
            }
            """);
        await page.GotoAsync(host.BaseAddress + "/clients", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByRole(AriaRole.Button, new() { Name = "Open remote support", Exact = true }).First.ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Remote Support", Exact = true });
        await dialog.GetByRole(AriaRole.Radio, new() { Name = "Managed Remote Access", Exact = true }).CheckAsync();
        if (saved)
        {
            await dialog.GetByLabel("Use KeyStore credential").CheckAsync();
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Choose credential" }).ClickAsync();
            var picker = page.GetByRole(AriaRole.Dialog, new() { Name = "Choose KeyStore credential" });
            var search = picker.GetByLabel("Search credentials");
            await search.FillAsync("missing");
            await Assertions.Expect(picker.GetByText("No credentials match this view.")).ToBeVisibleAsync();
            await search.FillAsync("fixture");
            await picker.GetByLabel("Select Fixture credential").ClickAsync();
            await picker.GetByRole(AriaRole.Button, new() { Name = "Apply selection" }).ClickAsync();
            await Assertions.Expect(dialog.Locator(".credential-summary")).ToContainTextAsync("Fixture credential");
        }
        var reason = dialog.GetByLabel("Reason for access");
        await Assertions.Expect(dialog.GetByLabel("Streaming quality")).ToHaveCountAsync(0);
        await Assertions.Expect(Button("Connect")).ToBeDisabledAsync();
        await Assertions.Expect(dialog.GetByText("Enter a reason to enable Connect.")).ToBeVisibleAsync();
        foreach (var width in new[] { 1912, 390, 1366 })
        {
            await page.SetViewportSizeAsync(width, width == 1912 ? 914 : width == 390 ? 844 : 768);
            await Assertions.Expect(Button("Connect")).ToBeInViewportAsync(new() { Ratio = .98f });
            if (width != 390)
            {
                Assert.True(await dialog.Locator(".mud-dialog-content").EvaluateAsync<bool>("e => e.scrollHeight <= e.clientHeight + 1"));
                await Assertions.Expect(reason).ToBeInViewportAsync(new() { Ratio = .98f });
            }
            if (Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") is { } root)
            {
                Directory.CreateDirectory(root);
                await dialog.ScreenshotAsync(new() { Path = Path.Combine(root, $"form-{saved}-{width}.png") });
            }
        }
        await dialog.GetByLabel("Reason for access").FillAsync("Lab access");
        ILocator Button(string name) => dialog.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
        await Assertions.Expect(Button("Connect")).ToBeEnabledAsync();
        if (Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(directory, $"launcher-{saved}.png") });
        }
        await Button("Connect").ClickAsync();
        if (!saved)
        {
            await Button("Sign in").WaitForAsync();
            if (Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") is { } output)
                await dialog.ScreenshotAsync(new() { Path = Path.Combine(output, "login.png") });
            await dialog.Locator("input[autocomplete=off][type=text]").FillAsync("fixture");
            await dialog.Locator("input[type=password]").FillAsync("fixture");
            foreach (var control in new[] { dialog.Locator("input[type=password]"), Button("Sign in") })
                Assert.InRange((await control.BoundingBoxAsync())!.Height, 32, 50);
            await page.Keyboard.PressAsync("Enter");
        }
        await Assertions.Expect(Button("Maximize")).ToBeEnabledAsync();
        await Button("Diagnostics").ClickAsync();
        var display = dialog.Locator(".windows-display");
        var diagnostics = dialog.GetByRole(AriaRole.Region, new() { Name = "Session diagnostics" });
        async Task VerifyLayout()
        {
            await Assertions.Expect(diagnostics).ToBeInViewportAsync(new() { Ratio = .98f });
            await Assertions.Expect(dialog.Locator(".support-footer")).ToBeInViewportAsync(new() { Ratio = .98f });
            await Assertions.Expect(display).ToBeInViewportAsync(new() { Ratio = .98f });
            var size = await display.EvaluateAsync<int[]>("e => [e.clientWidth, e.clientHeight, innerWidth, innerHeight]");
            Assert.True(size[1] > 125 && size[0] > 200, $"Display {size[0]}×{size[1]} at {size[2]}×{size[3]}");
            await Button("Fit").ClickAsync();
            await Assertions.Expect(display).ToBeFocusedAsync();
            var screen = display.Locator(":scope > div").First;
            var box = Assert.IsType<LocatorBoundingBoxResult>(await screen.BoundingBoxAsync());
            await page.Mouse.ClickAsync(box.X + box.Width / 2, box.Y + box.Height / 2);
            await page.WaitForFunctionAsync("""
                () => messages.some(m => m[0] === 3 && Math.abs(m[1]-960)<10 && Math.abs(m[2]-540)<10 && m[3]===1)
                """);
            await page.EvaluateAsync("messages.splice(1)");
        }

        if (saved)
        {
            Assert.Equal("Height,Width", await page.EvaluateAsync<string>("Object.keys(messages[0]).sort().join(',')"));
            var quality = dialog.GetByLabel("Streaming quality");
            await quality.FocusAsync();
            if (Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") is { } root)
                await dialog.Locator(".support-toolbar").ScreenshotAsync(new() { Path = Path.Combine(root, "toolbar.png") });
            await quality.SelectOptionAsync("1");
            await Assertions.Expect(Button("Apply and reconnect")).ToBeVisibleAsync();
            await quality.SelectOptionAsync("0");
            await Assertions.Expect(Button("Apply and reconnect")).ToHaveCountAsync(0);
            await Assertions.Expect(dialog.Locator("[data-windows-auth]")).ToHaveCountAsync(0);
        }
        await VerifyLayout();
        foreach (var (width, height) in new[] { (1280, 800), (390, 844), (700, 430), (1024, 640) })
        {
            await page.SetViewportSizeAsync(width, height);
            var normal = await dialog.EvaluateAsync<int>("d => d.clientWidth");
            await Button("Maximize").ClickAsync();
            await Assertions.Expect(Button("Restore")).ToBeVisibleAsync();
            Assert.True(await dialog.EvaluateAsync<bool>("d => d.clientWidth >= d.parentElement.clientWidth - 1 && !document.fullscreenElement"),
                await dialog.EvaluateAsync<string>("d => [innerWidth,d.clientWidth,d.parentElement.clientWidth,getComputedStyle(d).width,getComputedStyle(d).maxWidth].join('/')"));
            await VerifyLayout();
            await Button("Fullscreen").ClickAsync();
            await Assertions.Expect(Button("Exit fullscreen")).ToBeVisibleAsync();
            await VerifyLayout();
            await Button("Exit fullscreen").ClickAsync();
            await Button("Restore").ClickAsync();
            await Assertions.Expect(Button("Maximize")).ToBeVisibleAsync();
            Assert.Equal(normal, await dialog.EvaluateAsync<int>("d => d.clientWidth"));
            await VerifyLayout();
        }
        await page.SetViewportSizeAsync(1440, 960);
        foreach (var zoom in new[] { "125%", "80%" })
        {
            await page.EvaluateAsync("zoom => document.documentElement.style.zoom = zoom", zoom);
            await VerifyLayout();
        }
        Assert.Equal(1, await page.EvaluateAsync<int>("sessions"));
        await Assertions.Expect(diagnostics.Locator("[data-windows-metric=retries]")).ToHaveTextAsync("1");
        if (saved)
        {
            await dialog.GetByLabel("Streaming quality").SelectOptionAsync("1");
            await Button("Apply and reconnect").ClickAsync();
            await page.WaitForFunctionAsync("() => sessions === 2 && messages.some(m => m.Quality === 1)");
            await Assertions.Expect(Button("Fit")).ToBeEnabledAsync();
        }
    }
}
