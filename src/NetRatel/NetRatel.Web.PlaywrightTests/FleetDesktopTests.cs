using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Web.Services.RemoteSupport;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class FleetDesktopTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fleet_windows_viewer_retains_display_and_input_across_layouts(bool saved)
    {
        await using var host = await ClientsManagementFixtureHost.StartAsync(s => s.AddScoped<RemoteSupportV3ApiService>(), https: true);
        host.ClientDirectory.EnableManagedDesktop = host.ClientDirectory.WindowsSignIn = true;
        await using var context = await browser.Browser.NewContextAsync(new()
            { ViewportSize = new() { Width = 1280, Height = 800 }, ColorScheme = saved ? ColorScheme.Dark : ColorScheme.Light, IgnoreHTTPSErrors = true });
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
            var search = dialog.GetByLabel("Search credentials");
            await search.FillAsync("missing");
            await Assertions.Expect(dialog.GetByText("No matching credentials.")).ToBeVisibleAsync();
            await search.FillAsync("fixture");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Fixture credential" }).ClickAsync();
            await Assertions.Expect(dialog.Locator(".credential-choice")).ToHaveAttributeAsync("aria-pressed", "true");
            await dialog.GetByLabel("Streaming quality").SelectOptionAsync("1");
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
            await dialog.Locator("input[autocomplete=off][type=text]").FillAsync("fixture");
            await dialog.Locator("input[type=password]").FillAsync("fixture");
            await Button("Sign in").ClickAsync();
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
            Assert.True(await display.EvaluateAsync<bool>("e => e.clientHeight > 125 && e.clientWidth > 200"));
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
            Assert.Equal("Height,Quality,Width", await page.EvaluateAsync<string>("Object.keys(messages[0]).sort().join(',')"));
            Assert.Equal(1, await page.EvaluateAsync<int>("messages[0].Quality"));
            await Assertions.Expect(dialog.Locator("[data-windows-auth]")).ToHaveCountAsync(0);
        }
        await VerifyLayout();
        foreach (var (width, height) in new[] { (1280, 800), (390, 844), (1024, 640) })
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
    }
}
