using Microsoft.Playwright;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class DesktopExtensionTests(ClientsManagementBrowserFixture fixture) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Fact]
    public async Task Voice_waits_for_consent_mutes_and_disposes_a_lost_track_without_reopening()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await OpenAsync(context);
        await SyntheticDeviceAsync(page);
        await page.EvaluateAsync("""
            async () => {
                const { bindVoice } = await import('/desktop-voice.js');
                window.voice = bindVoice(document.body, {
                    owner: { invokeMethodAsync: async () => 'AAAA' }, controlPath: '/control'
                });
                voice.available(true);
                window.answer = code => peer.onmessage({ data: Uint8Array.of(code).buffer });
            }
            """);
        var start = page.Locator("[data-voice-start]");
        await start.ClickAsync();
        await page.WaitForFunctionAsync("() => writes.length === 1");
        Assert.Equal(0, await page.EvaluateAsync<int>("opens"));
        await page.EvaluateAsync("() => answer(3)");
        await Assertions.Expect(page.Locator("[data-voice-status]")).ToContainTextAsync("declined");
        await start.ClickAsync();
        await page.WaitForFunctionAsync("() => writes.length === 2");
        await page.EvaluateAsync("() => answer(2)");
        await page.WaitForFunctionAsync("() => writes.at(-1)[0] === 4");
        await page.EvaluateAsync("() => answer(5)");
        await page.WaitForFunctionAsync("() => writes.some(p => p.length === 657 && p.slice(17).some(Boolean))");
        await page.Locator("[data-voice-mute]").ClickAsync();
        await page.WaitForFunctionAsync("() => writes.some(p => p[0] === 1 && !p.slice(17).some(Boolean))");
        await page.EvaluateAsync("() => track.dispatchEvent(new Event('ended'))");
        await Assertions.Expect(start).ToBeVisibleAsync();
        Assert.True(await page.EvaluateAsync<bool>("() => track.readyState === 'ended' && peer.readyState === 3"));
        await page.EvaluateAsync("() => { voice.available(false); voice.available(true); voice.dispose(); }");
        Assert.Equal(1, await page.EvaluateAsync<int>("opens"));
    }

    [Fact]
    public async Task Redirection_requires_a_matching_provider_ready_and_explicit_restart_after_mute()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await OpenAsync(context);
        await SyntheticDeviceAsync(page);
        await page.EvaluateAsync("""
            async () => {
                const { bindVoice } = await import('/desktop-voice.js');
                window.peer = { readyState: 1, bufferedAmount: 0, send: packet =>
                    writes.push(typeof packet === 'string' ? JSON.parse(packet) : packet) };
                window.voice = bindVoice(document.body, { rdp: () => peer });
                voice.available(true);
            }
            """);
        var start = page.Locator("[data-voice-start]");
        await start.ClickAsync();
        await page.WaitForFunctionAsync("() => writes.length === 1");
        await page.EvaluateAsync("() => voice.provider(['mic_ready','2','a'.repeat(32)])");
        Assert.Equal(0, await page.EvaluateAsync<int>("opens"));
        await page.EvaluateAsync("() => voice.provider(['mic_ready','1','b'.repeat(32)])");
        await page.WaitForFunctionAsync("() => writes.length === 7");
        Assert.True(await page.EvaluateAsync<bool>("() => writes[1].length === 677 && writes[1][4] === 187"));
        await page.EvaluateAsync("() => voice.provider(['mic_ack','1'])");
        await page.WaitForFunctionAsync("() => writes.length === 8");
        await page.Locator("[data-voice-mute]").ClickAsync();
        Assert.True(await page.EvaluateAsync<bool>("() => track.readyState === 'ended' && writes.at(-1).join() === '6,2,1'"));
        await page.EvaluateAsync("() => navigator.mediaDevices.getUserMedia = async () => { throw new DOMException('Denied'); }");
        await start.ClickAsync();
        await page.WaitForFunctionAsync("() => writes.at(-1).join() === '6,1,2'");
        await page.EvaluateAsync("() => voice.provider(['mic_ready','2','c'.repeat(32)])");
        await Assertions.Expect(page.Locator("[data-voice-status]")).ToContainTextAsync("denied");
        Assert.True(await page.EvaluateAsync<bool>("() => writes.at(-1).join() === '6,0,2'"));
    }

    private static Task SyntheticDeviceAsync(IPage page) => page.EvaluateAsync("""
            async () => {
                // Chromium worklet loads bypass Playwright's intercepted test origin.
                const source = await (await fetch('/desktop-audio-worklet.js')).blob();
                const load = AudioWorklet.prototype.addModule;
                AudioWorklet.prototype.addModule = async function() {
                    const url = URL.createObjectURL(source);
                    try { await load.call(this, url); } finally { URL.revokeObjectURL(url); }
                };
                window.opens = 0;
                window.writes = [];
                window.WebSocket = class {
                    static OPEN = 1;
                    readyState = 1;
                    bufferedAmount = 0;
                    constructor() { window.peer = this; setTimeout(() => this.onopen(), 0); }
                    send(data) { writes.push(new Uint8Array(data)); }
                    close() { this.readyState = 3; }
                };
                navigator.mediaDevices.getUserMedia = async () => {
                    opens++;
                    const ctx = new AudioContext();
                    const tone = ctx.createOscillator();
                    const device = ctx.createMediaStreamDestination();
                    tone.connect(device);
                    tone.start();
                    window.track = device.stream.getAudioTracks()[0];
                    return device.stream;
                };
            }
            """);

    [Fact]
    public async Task Real_keyboard_paste_is_single_use_and_leaves_local_fields_alone()
    {
        await using var context = await fixture.Browser.NewContextAsync(new() { Permissions = ["clipboard-read", "clipboard-write"] });
        var page = await OpenAsync(context);
        await page.EvaluateAsync("""
            async () => {
                const { bindPaste } = await import('/desktop-paste.js');
                window.sent = [];
                const root = document.querySelector('canvas');
                const paste = bindPaste(document.body, root, new AbortController().signal,
                    (bytes, insert) => { sent.push([new TextDecoder().decode(bytes), insert]); return true; }, () => {});
                paste.setEnabled(true);
                window.chords = 0;
                root.addEventListener('keydown', e => { if (e.code === 'KeyV') chords++; });
                await navigator.clipboard.writeText('café 🛰️\\n\\t42');
                root.focus();
            }
            """);
        await page.Keyboard.PressAsync("Control+v");
        await page.WaitForFunctionAsync("() => sent.length === 1");
        await page.Locator("input").FocusAsync();
        await page.Keyboard.PressAsync("Control+v");
        Assert.True(await page.EvaluateAsync<bool>("""
            () => sent.length === 1 && sent[0][0] === 'café 🛰️\\n\\t42' && sent[0][1] &&
                chords === 0 && document.querySelector('input').value.startsWith('café')
            """));
    }

    [Fact]
    public async Task Denied_clipboard_access_preserves_set_only_intent_and_rejects_oversize_manual_text()
    {
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await OpenAsync(context);
        await page.EvaluateAsync("""
            async () => {
                const { bindPaste } = await import('/desktop-paste.js');
                navigator.clipboard.readText = async () => { throw new DOMException('Denied'); };
                window.sent = [];
                window.paste = bindPaste(document.body, document.querySelector('canvas'),
                    new AbortController().signal, (data, chord) => {
                        sent.push([data.length, chord]); return true;
                    }, () => {});
                paste.setEnabled(true);
            }
            """);
        var box = page.Locator("textarea");
        var send = page.Locator("[data-paste-action=send]");
        await page.Locator("[data-paste-action=set]").ClickAsync();
        await Assertions.Expect(box).ToBeFocusedAsync();
        await box.FillAsync(new string('é', 32769));
        await send.ClickAsync();
        await Assertions.Expect(page.Locator("[data-paste-result]")).ToContainTextAsync("64 KiB");
        Assert.Equal(0, await page.EvaluateAsync<int>("sent.length"));
        await box.FillAsync(new string('é', 32768));
        await send.ClickAsync();
        Assert.True(await page.EvaluateAsync<bool>("() => sent.length === 1 && sent[0][0] === 65536 && !sent[0][1]"));
        await Assertions.Expect(box).ToHaveValueAsync("");
        await page.EvaluateAsync("() => paste.finish('done')");
        await page.Locator("[data-paste-action=insert]").ClickAsync();
        await box.FillAsync("test");
        await send.ClickAsync();
        Assert.True(await page.EvaluateAsync<bool>("() => sent.length === 2 && sent[1][1]"));
    }

    private static async Task<IPage> OpenAsync(IBrowserContext context)
    {
        var page = await context.NewPageAsync();
        var assets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../NetRatel.Web/wwwroot/js"));
        await page.RouteAsync("https://viewer.example/**", route =>
        {
            var file = new Uri(route.Request.Url).AbsolutePath.TrimStart('/');
            return file is "desktop-paste.js" or "desktop-voice.js" or "desktop-audio-worklet.js"
                ? route.FulfillAsync(new() { ContentType = "text/javascript", Path = Path.Combine(assets, file) })
                : route.FulfillAsync(new() { ContentType = "text/html", Body = """
                    <meta charset="utf-8"><canvas tabindex="0"></canvas><input>
                    <button data-paste-action="set">Set</button><button data-paste-action="insert">Insert</button>
                    <div data-paste-panel hidden><textarea></textarea><button data-paste-action="send">Send</button></div>
                    <p data-paste-result></p>
                    <section data-voice="enabled"><button data-voice-start>Call</button>
                        <select data-voice-input></select><select data-voice-output></select>
                        <meter data-voice-level hidden></meter><button data-voice-mute hidden>Mute</button>
                        <button data-voice-stop hidden>Hang up</button><p data-voice-status></p></section>
                    """ });
        });
        await page.GotoAsync("https://viewer.example/");
        return page;
    }
}
