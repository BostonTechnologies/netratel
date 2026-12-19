using Microsoft.Playwright;

namespace NetRatel.Web.PlaywrightTests;

public sealed class WindowsViewerTests(ClientsManagementBrowserFixture fixture) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Fact]
    public async Task Fractional_display_edges_stay_inside_the_remote_desktop_and_close_releases_the_viewer()
    {
        await using var context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1366, Height = 850 } });
        var page = await context.NewPageAsync();
        var assets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../NetRatel.Web/wwwroot/js"));
        await page.RouteAsync("https://viewer.example/**", route =>
        {
            var file = new Uri(route.Request.Url).AbsolutePath;
            return file == "/" ? route.FulfillAsync(new()
            {
                ContentType = "text/html",
                Body = """
                    <section class="support-viewer">
                    <button data-viewer-fit>Fit</button>
                    <button data-viewer-maximize><span>Maximize</span></button>
                    <button data-viewer-fullscreen><span>Fullscreen</span></button>
                    <div tabindex="0" class="windows-display" style="width:1201px;height:650px;display:grid;place-items:center;overflow:hidden"></div>
                    <span data-windows-metric="resolution"></span>
                    </section>
                    """
            }) : route.FulfillAsync(new()
            {
                ContentType = "text/javascript",
                Path = Path.Combine(assets, file switch
                {
                    "/viewer.js" => "windows-desktop.js",
                    "/desktop-voice.js" or "/desktop-paste.js" or "/desktop-layout.js" => file[1..],
                    _ => "guacamole/guacamole.js"
                })
            });
        });
        await page.GotoAsync("https://viewer.example/");
        await page.EvaluateAsync("""
            async () => {
                window.sent = [];
                window.WebSocket = class {
                    static OPEN = 1;
                    readyState = 0;
                    constructor() {
                        window.socket = this;
                        setTimeout(() => { this.readyState = 1; this.onopen(); }, 0);
                    }
                    send(text) { sent.push(JSON.parse(text)); }
                    close() { this.readyState = 3; }
                };
                window.root = document.querySelector('.windows-display');
                window.viewer = await import('/viewer.js');
                await viewer.open(root, 'socket', '/lib.js', true, {invokeMethodAsync: async () => {}}, 'fixture');
            }
            """);
        await page.WaitForFunctionAsync("() => sent.length > 0");
        Assert.Equal("""{"Width":1201,"Height":650}""", await page.EvaluateAsync<string>("JSON.stringify(sent[0])"));
        await page.EvaluateAsync("socket.onmessage({data:'4.size,1.0,4.1920,4.1080;4.sync,1.1,1.0;'})");
        await Assertions.Expect(page.Locator("[data-windows-metric=resolution]")).ToHaveTextAsync("1920 × 1080");
        var screen = page.Locator(".windows-display > div").First;
        var box = Assert.IsType<LocatorBoundingBoxResult>(await screen.BoundingBoxAsync());
        await page.Mouse.ClickAsync(box.X + .05f, box.Y + 10);
        Assert.True(await page.EvaluateAsync<bool>("sent.some(m => m[0]===3 && m[1]===0 && m[3]===1)"));
        await page.GetByText("Maximize").ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Restore" })).ToHaveAttributeAsync("aria-pressed", "true");
        await page.GetByText("Fullscreen").ClickAsync();
        await page.GetByText("Exit fullscreen").ClickAsync();
        await page.EvaluateAsync("root.style.width = '590px'");
        await page.WaitForFunctionAsync("() => root.firstElementChild.getBoundingClientRect().width <= 591");
        await page.GetByText("Fit").ClickAsync();
        await Assertions.Expect(page.Locator(".windows-display")).ToBeFocusedAsync();
        await page.EvaluateAsync("viewer.close(root)");
        Assert.True(await page.EvaluateAsync<bool>("socket.readyState === 3 && !root.hasChildNodes()"));
    }
}
