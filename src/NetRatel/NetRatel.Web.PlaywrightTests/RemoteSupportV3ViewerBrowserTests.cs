using Microsoft.Playwright;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class RemoteSupportV3ViewerBrowserTests(ClientsManagementBrowserFixture fixture)
    : IClassFixture<ClientsManagementBrowserFixture>
{
    [Fact]
    public async Task Hidden_paint_is_abandoned_and_reconnect_requires_a_new_ticket()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await OpenHarnessAsync(page);

        await page.WaitForFunctionAsync("() => viewerState === 'connected'");
        await page.EvaluateAsync("() => { haltPaint = true; frame(1, 1); }");
        await Assertions.Expect(page.Locator("canvas")).ToHaveAttributeAsync("data-has-frame", "true");
        await page.EvaluateAsync("() => visibility(true)");
        await page.WaitForFunctionAsync("() => viewerState === 'paused' && sockets[0].messages.some(p => p.getUint32(0) === 0x4e525033)",
            options: new() { PollingInterval = 50 });
        Assert.Equal(0, await page.EvaluateAsync<int>("() => acknowledgements().length"));
        Assert.Equal(1, await page.EvaluateAsync<int>("() => sockets.length"));

        await page.EvaluateAsync("() => { haltPaint = false; visibility(false); frame(1, 2); resume(2); frame(1, 3); }");
        await page.WaitForFunctionAsync("() => acknowledgements().length === 1");
        Assert.Equal(3, await page.EvaluateAsync<int>("() => Number(acknowledgements()[0].getBigInt64(12, true))"));

        await page.EvaluateAsync("() => { failNextTicket = true; sockets[0].onclose(); }");
        await page.WaitForFunctionAsync("() => sockets.length === 2 && viewerState === 'resuming'");
        await page.EvaluateAsync("() => frame(2, 1)");
        await page.WaitForFunctionAsync("() => acknowledgements().length === 2");
        Assert.Equal(2, await page.EvaluateAsync<int>("() => Number(acknowledgements()[1].getBigInt64(4, true))"));
        Assert.Equal(2, await page.EvaluateAsync<int>("() => ticketCount"));
    }

    [Fact]
    public async Task Immersive_exit_returns_to_workspace_without_reconnecting()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await OpenHarnessAsync(page);
        await page.WaitForFunctionAsync("() => viewerState === 'connected'");

        await page.GetByRole(AriaRole.Button, new() { Name = "Fullscreen workspace" }).ClickAsync();
        await page.WaitForFunctionAsync("() => document.fullscreenElement === document.querySelector('.support-viewer')");
        await page.GetByRole(AriaRole.Button, new() { Name = "Immersive fullscreen" }).ClickAsync();
        await Assertions.Expect(page.Locator(".support-viewer.support-immersive")).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(page.Locator(".support-viewer.support-immersive")).ToHaveCountAsync(0);
        Assert.True(await page.EvaluateAsync<bool>("""
            () => document.fullscreenElement === document.querySelector('.support-viewer') ||
                document.querySelector('.support-workspace-expanded') !== null
            """));

        await page.EvaluateAsync("() => frame(1, 1)");
        await page.WaitForFunctionAsync("() => acknowledgements().length === 1");
        Assert.Equal(1, await page.EvaluateAsync<int>("() => sockets.length"));
    }

    private static async Task OpenHarnessAsync(IPage page)
    {
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "remote-support-v3-viewer.js"),
            TestContext.Current.CancellationToken);
        await page.RouteAsync("https://viewer.example/**", route => route.Request.Url.EndsWith("/viewer.js", StringComparison.Ordinal)
            ? route.FulfillAsync(new() { ContentType = "text/javascript", Body = script })
            : route.FulfillAsync(new() { ContentType = "text/html", Body = Harness }));
        await page.GotoAsync("https://viewer.example/");
    }

    private const string Harness = """
        <section class="support-viewer">
            <canvas></canvas>
            <button>Fullscreen workspace</button>
            <button data-immersive-enter>Immersive fullscreen</button>
            <button data-immersive-exit>Exit immersive</button>
        </section>
        <script type="module">
        import { open } from './viewer.js';
        Object.assign(window, { sockets: [], viewerState: '', haltPaint: false, failNextTicket: false, ticketCount: 0 });
        let hidden = false;
        Object.defineProperty(document, 'hidden', { get: () => hidden });
        window.visibility = value => { hidden = value; document.dispatchEvent(new Event('visibilitychange')); };
        const animation = window.requestAnimationFrame.bind(window);
        window.requestAnimationFrame = callback => haltPaint ? 0 : animation(callback);
        window.WebSocket = class {
            static OPEN = 1;
            static CLOSING = 2;
            messages = [];
            readyState = 1;
            constructor() { sockets.push(this); queueMicrotask(() => this.onopen?.()); }
            send(data) {
                if (data instanceof Uint8Array) {
                    const hello = new TextEncoder().encode('NRH3');
                    queueMicrotask(() => this.onmessage?.({ data: hello.buffer }));
                } else {
                    this.messages.push(new DataView(data));
                }
            }
            close() { this.readyState = 2; }
        };
        const sample = document.createElement('canvas');
        sample.width = 32;
        sample.height = 16;
        sample.getContext('2d').fillRect(0, 0, 32, 16);
        const jpeg = Uint8Array.from(atob(sample.toDataURL('image/jpeg').split(',')[1]), c => c.charCodeAt(0));
        function receive(buffer) { sockets.at(-1).onmessage({ data: buffer }); }
        window.frame = (epoch, sequence) => {
            const packet = new Uint8Array(52 + jpeg.length);
            const head = new DataView(packet.buffer);
            head.setUint32(0, 0x4e525333);
            head.setUint32(4, 32, true);
            head.setUint32(8, 16, true);
            head.setBigInt64(12, BigInt(sequence), true);
            head.setBigInt64(20, BigInt(epoch), true);
            head.setBigInt64(28, 1n, true);
            head.setBigInt64(44, BigInt(sequence + 11), true);
            packet.set(jpeg, 52);
            receive(packet.buffer);
        };
        window.resume = generation => {
            const packet = new DataView(new ArrayBuffer(12));
            packet.setUint32(0, 0x4e525633);
            packet.setBigInt64(4, BigInt(generation), true);
            receive(packet.buffer);
        };
        window.acknowledgements = () => sockets.flatMap(s => s.messages).filter(packet => packet.getUint32(0) === 0x4e524133);
        open(document.querySelector('canvas'), document.querySelector('button'), '/viewer', {
            async invokeMethodAsync(method, state) {
                if (method !== 'GetViewerTicketAsync') { viewerState = state; return; }
                if (failNextTicket) { failNextTicket = false; throw new Error('Temporary test circuit loss'); }
                return btoa(String.fromCharCode(++ticketCount).repeat(32));
            }
        }, { sessionId: 'synthetic-session' }, 120000);
        </script>
        """;
}
