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

    [Fact]
    public async Task Control_keeps_pending_approval_across_blur_and_requires_a_fresh_frame_before_input()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await OpenHarnessAsync(page);
        await page.WaitForFunctionAsync("() => viewerState === 'connected'");
        await page.EvaluateAsync("() => frame(1, 1)");
        await page.WaitForFunctionAsync("() => acknowledgements().length === 1");
        await page.GetByRole(AriaRole.Button, new() { Name = "Request control" }).ClickAsync();
        await page.WaitForFunctionAsync("() => controlState === 'pending' && sockets.length === 2");
        await page.Keyboard.PressAsync("a");
        Assert.Equal(0, await page.EvaluateAsync<int>("() => sockets[1].messages.length"));

        await page.EvaluateAsync("() => { window.dispatchEvent(new Event('blur')); visibility(true); }");
        await page.WaitForFunctionAsync("() => viewerState === 'paused'");
        Assert.Equal("pending", await page.EvaluateAsync<string>("() => controlState"));
        await page.EvaluateAsync("() => approveControl()");
        await page.WaitForFunctionAsync("() => controlState === 'approved'");
        Assert.Equal(0, await page.EvaluateAsync<int>("() => sockets[1].messages.length"));
        await page.EvaluateAsync("() => { visibility(false); window.dispatchEvent(new Event('focus')); resume(2); }");
        Assert.Equal(0, await page.EvaluateAsync<int>("() => sockets[1].messages.length"));
        await page.EvaluateAsync("() => frame(1, 2)");
        await page.WaitForFunctionAsync("() => controlState === 'ready'");
        Assert.Equal("—", await page.Locator("[data-support-metric='inputAckAge']").TextContentAsync());
        await page.EvaluateAsync("() => inputOutcome = 2");
        await page.Keyboard.PressAsync("a");
        await Assertions.Expect(page.Locator("[data-support-metric='inputNative']")).ToHaveTextAsync("0 / 2 / 0");
        Assert.Equal("ready", await page.EvaluateAsync<string>("() => controlState"));
        await page.EvaluateAsync("() => inputOutcome = 1");
        var bounds = await page.Locator("canvas").BoundingBoxAsync();
        Assert.NotNull(bounds);
        // The 2:1 frame is fitted inside a square. The top letterbox has no input.
        await page.Mouse.MoveAsync(bounds.X + bounds.Width / 2, bounds.Y + 5);
        Assert.Equal(0, await page.EvaluateAsync<int>("() => inputEvents(1).length"));
        await page.Mouse.ClickAsync(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        await page.WaitForFunctionAsync("() => inputEvents(2).length === 1 && inputEvents(3).length === 1 && controlState === 'delivered'");
        await Assertions.Expect(page.Locator("[data-support-metric='inputAckAge']")).ToContainTextAsync("s ago");
        Assert.Equal(32768, await page.EvaluateAsync<int>("() => inputEvents(2)[0].getInt32(24, true)"));
        Assert.Equal(32768, await page.EvaluateAsync<int>("() => inputEvents(2)[0].getInt32(28, true)"));
    }

    [Fact]
    public async Task Active_control_pauses_held_input_on_blur_and_resumes_after_a_new_render_and_native_ack()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await OpenHarnessAsync(page);
        await page.WaitForFunctionAsync("() => viewerState === 'connected'");
        await page.EvaluateAsync("() => frame(1, 1)");
        await page.WaitForFunctionAsync("() => acknowledgements().length === 1");
        await page.GetByRole(AriaRole.Button, new() { Name = "Request control" }).ClickAsync();
        await page.WaitForFunctionAsync("() => controlState === 'pending' && sockets.length === 2");
        await page.EvaluateAsync("() => { approveControl(); frame(1, 2); }");
        await page.WaitForFunctionAsync("() => controlState === 'ready'");

        await page.Locator("canvas").HoverAsync();
        await page.Mouse.DownAsync();
        await page.WaitForFunctionAsync("() => inputEvents(2).length === 1");
        await page.EvaluateAsync("() => { holdInputAcks = true; }");
        await page.Keyboard.DownAsync("a");
        await page.WaitForFunctionAsync("() => inputEvents(6).length === 1");
        await page.GetByRole(AriaRole.Button, new() { Name = "Fullscreen workspace" }).FocusAsync();
        await page.WaitForFunctionAsync("() => controlState === 'paused' && inputEvents(9).length === 1 && sockets[1].readyState === 1");
        Assert.Equal(0, await page.EvaluateAsync<int>("() => Number(inputEvents(9)[0].getBigInt64(8, true))"));
        await page.Keyboard.UpAsync("a");
        await page.Mouse.UpAsync();
        Assert.Equal(0, await page.EvaluateAsync<int>("() => inputEvents(7).length + inputEvents(3).length"));
        await page.EvaluateAsync("() => acknowledgeHeldInput()");

        await page.EvaluateAsync("() => { window.dispatchEvent(new Event('blur')); visibility(true); }");
        await page.WaitForFunctionAsync("() => viewerState === 'paused'");
        await page.Locator(".support-viewport").FocusAsync();
        await page.EvaluateAsync("() => { visibility(false); window.dispatchEvent(new Event('focus')); resume(2); }");
        Assert.Equal("paused", await page.EvaluateAsync<string>("() => controlState"));
        Assert.Equal(1, await page.EvaluateAsync<int>("() => inputEvents(10).length"));
        await page.EvaluateAsync("() => { holdActivationAck = true; frame(1, 3); }");
        await page.WaitForFunctionAsync("() => controlState === 'resuming' && inputEvents(10).length === 2");
        await page.Keyboard.PressAsync("b");
        Assert.Equal(1, await page.EvaluateAsync<int>("() => inputEvents(6).length"));
        await page.EvaluateAsync("() => acknowledgeActivation()");
        await page.WaitForFunctionAsync("() => controlState === 'ready'");
        await page.Keyboard.PressAsync("b");
        await page.WaitForFunctionAsync("() => inputEvents(6).length === 2 && inputEvents(7).length === 1");
        Assert.Equal(1, await page.EvaluateAsync<int>("() => controlTicketCount"));

        await page.Locator("canvas").DispatchEventAsync("pointercancel");
        await page.WaitForFunctionAsync("() => controlState === 'paused' && inputEvents(9).length === 2");
        await page.EvaluateAsync("() => { holdActivationAck = false; frame(1, 4); }");
        await page.WaitForFunctionAsync("() => controlState === 'ready'");
        await page.EvaluateAsync("() => sockets[1].onclose({code: 1008, reason: 'input_frame_stale'})");
        await page.WaitForFunctionAsync("() => controlState === 'input_frame_stale'");
        Assert.Equal("connected", await page.EvaluateAsync<string>("() => viewerState"));
    }

    [Fact]
    public async Task QualitySelectionIsAvailableAfterNegotiationAndRetainedAfterReconnect()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.AddInitScriptAsync("window.captureProfiles = true;");
        await OpenHarnessAsync(page);
        var quality = page.GetByRole(AriaRole.Combobox, new() { Name = "Streaming quality" });
        await Assertions.Expect(quality).ToBeVisibleAsync();
        await quality.SelectOptionAsync("1");
        await page.WaitForFunctionAsync("() => qualityMessages().length === 1");
        Assert.Equal(1, await page.EvaluateAsync<int>("() => qualityMessages()[0].getUint8(4)"));

        await page.EvaluateAsync("() => sockets[0].onclose()");
        await page.WaitForFunctionAsync("() => qualityMessages().length === 2");
        Assert.Equal(1, await page.EvaluateAsync<int>("() => qualityMessages()[1].getUint8(4)"));
        Assert.Equal("1", await quality.InputValueAsync());
    }

    [Fact]
    public async Task DisplaySelectionClearsTheOldViewUntilTheNewTopologyFrameRenders()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await OpenHarnessAsync(page);
        await page.WaitForFunctionAsync("() => viewerState === 'connected'");
        var display = page.GetByRole(AriaRole.Combobox, new() { Name = "Display" });
        await Assertions.Expect(display).ToBeHiddenAsync();
        await page.EvaluateAsync("() => { topology(1, 1, true); frame(1, 1, 1); }");
        await Assertions.Expect(display).ToBeEnabledAsync();
        await Assertions.Expect(display.Locator("option[value='2']")).ToHaveTextAsync("Display 2 · 1440 × 2560");

        await display.SelectOptionAsync("2");
        await Assertions.Expect(display).ToBeDisabledAsync();
        await Assertions.Expect(page.Locator("canvas")).Not.ToHaveAttributeAsync("data-has-frame", "true");
        await page.EvaluateAsync("() => frame(1, 2, 1)");
        Assert.Equal(1, await page.EvaluateAsync<int>("() => acknowledgements().length"));
        Assert.Equal(2, await page.EvaluateAsync<int>("() => selectionMessages()[0].getUint32(20, true)"));

        await page.EvaluateAsync("() => { resume(1); topology(2, 2, true); frame(1, 3, 2); }");
        await page.WaitForFunctionAsync("() => acknowledgements().length === 2");
        Assert.Equal(3, await page.EvaluateAsync<int>("() => Number(acknowledgements()[1].getBigInt64(12, true))"));
        Assert.Equal("2", await display.InputValueAsync());
        await Assertions.Expect(page.Locator("canvas")).ToHaveAttributeAsync("aria-label", "Shared Display 2");

        await page.EvaluateAsync("() => { topology(3, 1, false); frame(1, 4, 3); }");
        await page.WaitForFunctionAsync("() => acknowledgements().length === 3");
        await Assertions.Expect(display).ToBeDisabledAsync();
        Assert.Equal("1", await display.InputValueAsync());
        Assert.Equal(1, await page.EvaluateAsync<int>("() => sockets.length"));
    }

    private static async Task OpenHarnessAsync(IPage page)
    {
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "remote-support-v3-viewer.js"),
            TestContext.Current.CancellationToken);
        var input = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "remote-support-v3-input.js"),
            TestContext.Current.CancellationToken);
        await page.RouteAsync("https://viewer.example/**", route => new Uri(route.Request.Url).AbsolutePath switch
        {
            "/viewer.js" => route.FulfillAsync(new() { ContentType = "text/javascript", Body = script }),
            "/desktop-voice.js" => route.FulfillAsync(new() { ContentType = "text/javascript",
                Path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../NetRatel.Web/wwwroot/js/desktop-voice.js")) }),
            "/desktop-paste.js" => route.FulfillAsync(new() { ContentType = "text/javascript",
                Path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../NetRatel.Web/wwwroot/js/desktop-paste.js")) }),
            "/desktop-layout.js" => route.FulfillAsync(new() { ContentType = "text/javascript",
                Path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../NetRatel.Web/wwwroot/js/desktop-layout.js")) }),
            "/remote-support-v3-input.js" => route.FulfillAsync(new() { ContentType = "text/javascript", Body = input }),
            _ => route.FulfillAsync(new() { ContentType = "text/html", Body = Harness })
        });
        await page.GotoAsync("https://viewer.example/");
    }

    private const string Harness = """
        <section class="support-viewer">
            <div class="support-viewport" tabindex="0">
                <canvas data-fit="true" style="width: 200px; height: 200px; object-fit: contain;"></canvas>
            </div>
            <button>Fullscreen workspace</button>
            <button data-support-control>Request control</button>
            <output data-support-metric="inputAckAge">—</output>
            <output data-support-metric="inputNative">—</output>
            <select aria-label="Display" data-support-display hidden disabled></select>
            <select aria-label="Streaming quality" data-support-quality hidden>
                <option value="0">Automatic</option>
                <option value="1">Low bandwidth</option>
                <option value="2">Balanced</option>
                <option value="3">High clarity</option>
            </select>
            <button data-immersive-enter>Immersive fullscreen</button>
            <button data-immersive-exit>Exit immersive</button>
        </section>
        <script type="module">
        import { open } from './viewer.js';
        Object.assign(window, { sockets: [], viewerState: '', controlState: '', haltPaint: false, failNextTicket: false,
            ticketCount: 0, controlTicketCount: 0, holdActivationAck: false, holdInputAcks: false, inputOutcome: 1 });
        let activationAck;
        const heldInputAcks = [];
        window.acknowledgeActivation = () => activationAck();
        window.acknowledgeHeldInput = () => {
            holdInputAcks = false;
            for (const ack of heldInputAcks.splice(0)) ack();
        };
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
            constructor(url) { this.control = url.pathname === '/control'; sockets.push(this); queueMicrotask(() => this.onopen?.()); }
            send(data) {
                if (data instanceof Uint8Array) {
                    if (this.control) return;
                    const hello = new Uint8Array(window.captureProfiles ? [78, 82, 72, 51, 1] : [78, 82, 72, 51]);
                    queueMicrotask(() => this.onmessage?.({ data: hello.buffer }));
                } else {
                    const message = new DataView(data);
                    this.messages.push(message);
                    if (this.control) {
                        const ack = new DataView(new ArrayBuffer(9));
                        ack.setBigInt64(0, message.getBigInt64(0, true), true);
                        ack.setUint8(8, message.getUint8(36) <= 7 ? inputOutcome : 3);
                        const acknowledge = () => this.onmessage?.({ data: ack.buffer });
                        if (holdInputAcks) heldInputAcks.push(acknowledge);
                        else if (holdActivationAck && message.getUint8(36) === 10) activationAck = acknowledge;
                        else queueMicrotask(acknowledge);
                    }
                }
            }
            close() { this.readyState = 2; }
        };
        const sample = document.createElement('canvas');
        sample.width = 32;
        sample.height = 16;
        sample.getContext('2d').fillRect(0, 0, 32, 16);
        const jpeg = Uint8Array.from(atob(sample.toDataURL('image/jpeg').split(',')[1]), c => c.charCodeAt(0));
        function receive(buffer) { sockets.filter(s => !s.control).at(-1).onmessage({ data: buffer }); }
        window.approveControl = () => {
            const approval = new DataView(new ArrayBuffer(8));
            approval.setUint32(0, 0x4e524333);
            approval.setUint32(4, 300000, true);
            sockets.find(s => s.control).onmessage({ data: approval.buffer });
        };
        window.inputEvents = kind => sockets.filter(s => s.control).flatMap(s => s.messages).filter(p => p.getUint8(36) === kind);
        window.frame = (epoch, sequence, displayGeneration = 1) => {
            const packet = new Uint8Array(52 + jpeg.length);
            const head = new DataView(packet.buffer);
            head.setUint32(0, 0x4e525333);
            head.setUint32(4, 32, true);
            head.setUint32(8, 16, true);
            head.setBigInt64(12, BigInt(sequence), true);
            head.setBigInt64(20, BigInt(epoch), true);
            head.setBigInt64(28, BigInt(displayGeneration), true);
            head.setBigInt64(44, BigInt(sequence + 11), true);
            packet.set(jpeg, 52);
            receive(packet.buffer);
        };
        window.topology = (generation, active, second) => {
            const displays = second ? [[1, 1920, 1080, 1], [2, 1440, 2560, 0]] : [[1, 1920, 1080, 1]];
            const packet = new DataView(new ArrayBuffer(17 + 9 * displays.length));
            packet.setUint32(0, 0x4e524d33);
            packet.setBigInt64(4, BigInt(generation), true);
            packet.setUint32(12, active, true);
            packet.setUint8(16, displays.length);
            for (const [index, [id, width, height, primary]] of displays.entries()) {
                const offset = 17 + index * 9;
                packet.setUint32(offset, id, true);
                packet.setUint16(offset + 4, width, true);
                packet.setUint16(offset + 6, height, true);
                packet.setUint8(offset + 8, primary);
            }
            receive(packet.buffer);
        };
        window.resume = generation => {
            const packet = new DataView(new ArrayBuffer(12));
            packet.setUint32(0, 0x4e525633);
            packet.setBigInt64(4, BigInt(generation), true);
            receive(packet.buffer);
        };
        window.acknowledgements = () => sockets.flatMap(s => s.messages).filter(packet => packet.getUint32(0) === 0x4e524133);
        window.qualityMessages = () => sockets.flatMap(s => s.messages).filter(packet => packet.getUint32(0) === 0x4e525133);
        window.selectionMessages = () => sockets.flatMap(s => s.messages).filter(packet => packet.getUint32(0) === 0x4e524c33);
        open(document.querySelector('canvas'), document.querySelector('button'), '/viewer', {
            async invokeMethodAsync(method, state) {
                if (method === 'ControlStateAsync') { controlState = state; return; }
                if (method === 'GetControlTicketAsync') { controlTicketCount++; return btoa('C'.repeat(32)); }
                if (method !== 'GetViewerTicketAsync') { viewerState = state; return; }
                if (failNextTicket) { failNextTicket = false; throw new Error('Temporary test circuit loss'); }
                return btoa(String.fromCharCode(++ticketCount).repeat(32));
            }
        }, { sessionId: 'synthetic-session' }, 120000, '/control');
        </script>
        """;
}
