import { bindVoice } from "./desktop-voice.js";
import { bindPaste } from "./desktop-paste.js";
import { bindDesktopLayout } from "./desktop-layout.js";
// Only the authenticated viewer socket receives manual credentials. Keep input,
// display contents and credential fields out of diagnostics and browser storage.
const active = new WeakMap();
export function close(root) { active.get(root)?.(); }
export function forget() {}

export async function open(root, path, library, saved, onState, session, attachBy, quality = 0, allowPaste = false, allowMic = false) {
    close(root);
    const events = new AbortController();
    const signal = events.signal;
    active.set(root, () => events.abort());
    const { Guacamole } = await import(new URL(library, document.baseURI));
    if (signal.aborted || !root.isConnected) return;
    const url = new URL(path, document.baseURI);
    if (url.origin !== location.origin || url.protocol !== "https:") throw new Error("HTTPS is required");
    url.protocol = "wss:";
    const viewer = root.closest(".support-viewer");
    const form = viewer.querySelector("[data-windows-auth]");
    const tunnel = new Guacamole.Tunnel();
    const parser = new Guacamole.Parser();
    const client = new Guacamole.Client(tunnel);
    const display = client.getDisplay();
    const screen = display.getElement();
    let socket, drawn = false, dirty = false, updates = 0, bytes = 0, sampled = 0;
    const voice = allowMic ? bindVoice(viewer, { rdp: () => socket }) : null;
    let micRedirected = false;
    let started, previous, last, timer, expiry;
    const encoder = new TextEncoder();
    const state = message => onState.invokeMethodAsync("WindowsStateAsync", session, message).catch(stop);
    const metrics = new Map([...viewer.querySelectorAll("[data-windows-metric]")]
        .map(el => [el.dataset.windowsMetric, el]));
    const set = (name, value) => { const el = metrics.get(name); if (el) el.textContent = value; };
    function report() {
        if (started === undefined) return;
        const now = performance.now();
        const elapsed = Math.max(1, now - started);
        const interval = Math.max(1, now - previous);
        const seconds = Math.floor(elapsed / 1000);
        set("duration", Math.floor(seconds / 60) + ":" + String(seconds % 60).padStart(2, "0"));
        set("updates", (updates * 1000 / interval).toFixed(1) + " /s");
        set("throughput", ((bytes - sampled) * 8 / interval / 1000).toFixed(2) + " Mb/s");
        set("average", (bytes * 8 / elapsed / 1000).toFixed(2) + " Mb/s");
        set("bytes", bytes.toLocaleString() + " B");
        if (last) {
            set("activity", last.toISOString().slice(11, 19) + " UTC");
            set("health", signal.aborted ? "Closed" : Date.now() - last.getTime() > 10000 ? "No recent data" : "Receiving");
        }
        sampled = bytes;
        previous = now;
        updates = 0;
    }
    function fit() {
        const w = display.getWidth(), h = display.getHeight();
        if (!w || !h || !root.clientWidth || !root.clientHeight) return;
        display.scale(Math.min(root.clientWidth / w, root.clientHeight / h));
        set("resolution", w + " × " + h);
    }
    const observer = new ResizeObserver(fit);
    function stop() {
        if (signal.aborted) return;
        voice?.dispose();
        events.abort();
        clearInterval(timer);
        clearTimeout(expiry);
        observer.disconnect();
        keyboard.reset();
        keyboard.onkeydown = keyboard.onkeyup = null;
        form?.reset();
        client.disconnect();
        socket?.close();
        screen.remove();
        releaseLayout();
        report();
        set("health", "Closed");
        active.delete(root);
    }
    function finish(reason) {
        if (signal.aborted) return;
        stop();
        state(reason);
    }
    active.set(root, stop);
    let request = 0, insertion, pasteEnabled = false;
    const paste = bindPaste(viewer, root, signal, (text, insert) => {
        if (!drawn || socket?.readyState !== WebSocket.OPEN || socket.bufferedAmount > 65536) return false;
        const packet = new Uint8Array(17 + text.length);
        packet.set(encoder.encode("NRP1"));
        const header = new DataView(packet.buffer);
        header.setInt32(4, ++request, true);
        header.setBigInt64(8, BigInt(Date.now()), true);
        header.setUint8(16, Number(insert));
        packet.set(text, 17);
        insertion = insert ? { request, at: performance.now() } : null;
        socket.send(packet);
        packet.fill(0);
        return true;
    }, () => keyboard.reset());
    const cancelInsert = () => { insertion = null; };
    root.addEventListener("blur", cancelInsert, { signal });
    window.addEventListener("blur", cancelInsert, { signal });
    const keyboard = new Guacamole.Keyboard(root);
    keyboard.onkeydown = key => { client.sendKeyEvent(1, key); return false; };
    keyboard.onkeyup = key => client.sendKeyEvent(0, key);
    root.addEventListener("blur", () => keyboard.reset(), { signal });
    window.addEventListener("pagehide", stop, { signal });
    window.addEventListener("blur", () => keyboard.reset(), { signal });
    screen.addEventListener("mousedown", () => root.focus(), { signal });
    // Guacamole uses offsetParent coordinates, which don't include page zoom
    // or a transformed dialog. Use the same viewport units for both sides.
    let x = 0, y = 0;
    function locate(event) {
        const rect = screen.getBoundingClientRect();
        if (!rect.width || !rect.height) return;
        x = (event.clientX - rect.left) * display.getWidth() / rect.width;
        y = (event.clientY - rect.top) * display.getHeight() / rect.height;
    }
    for (const type of ["mousemove", "mousedown", "mouseup", "wheel"])
        screen.addEventListener(type, locate, { signal, capture: true, passive: true });
    const mouse = new Guacamole.Mouse(screen);
    mouse.onEach(["mousedown", "mousemove", "mouseup"], e => client.sendMouseState({ ...e.state, x, y }));
    screen.addEventListener("contextmenu", e => e.preventDefault(), { signal });
    const releaseLayout = bindDesktopLayout(viewer, viewer.querySelector("[data-viewer-fullscreen]"),
        () => keyboard.reset(), () => { fit(); root.focus(); });

    const opcodes = { nop: 0, sync: 1, key: 2, mouse: 3, ack: 4 };
    tunnel.sendMessage = (op, ...args) => {
        if (signal.aborted || socket?.readyState !== WebSocket.OPEN || !Object.hasOwn(opcodes, op)) return;
        if (socket.bufferedAmount > 262144) { finish("viewer_backpressure"); return; }
        // Fractional offsets at the edge of a centered, scaled display can
        // produce -1 or width after Guacamole maps CSS pixels to remote pixels.
        if (op === "mouse") {
            if (!display.getWidth() || !display.getHeight()) return;
            args[0] = Math.max(0, Math.min(args[0], display.getWidth() - 1, 1919));
            args[1] = Math.max(0, Math.min(args[1], display.getHeight() - 1, 1079));
        }
        if ((op === "key" && args[1]) || (op === "mouse" && args[2])) cancelInsert();
        if (op === "ack") args = [args[0], args[2]];
        socket.send(JSON.stringify([opcodes[op], ...args.map(Number)]));
        // The client sends sync after the display flush. Ignore idle syncs.
        if (op === "sync" && dirty && display.getWidth() && display.getHeight()) {
            dirty = false;
            updates++;
            if (!drawn) {
                drawn = true;
                paste.setEnabled(pasteEnabled);
                voice?.available(micRedirected);
                clearTimeout(expiry);
                fit();
                set("firstDisplay", Math.round(performance.now() - started) + " ms");
                state("connected");
                root.focus();
            }
        }
    };
    tunnel.disconnect = () => socket?.close();
    display.onresize = fit;
    parser.oninstruction = (op, args) => {
        if (op === "nr-state") {
            if (args[0]?.startsWith("mic_")) {
                if (args[0] === "mic_redirected") {
                    micRedirected = true;
                    if (drawn) voice?.available(true);
                }
                void voice?.provider(args);
                return;
            }
            if (args[0] === "paste_enabled") {
                pasteEnabled = true;
                if (drawn) paste.setEnabled(true);
            }
            if (args[0] === "paste_ready" || args[0] === "paste_uncertain") {
                if (Number(args[1]) !== request) return;
                const ready = args[0] === "paste_ready";
                if (ready && insertion?.request === request && performance.now() - insertion.at < 2800 && paste.focused()) {
                    socket.send(JSON.stringify([5, request]));
                    paste.finish("Windows accepted the clipboard format. Paste requested. Check insertion in the app.");
                } else paste.finish(ready ? "Clipboard format accepted. Use the remote app’s Paste menu." :
                    "Clipboard uncertain. Check Windows policy and the app before using its Paste menu.");
                insertion = null;
                return;
            }
            if (args[0] === "retrying") {
                set("retries", "1");
                state("retrying");
            } else if (args[0] === "tunnel_ready") state("connecting");
            else if (args[0] === "provider_attached") set("provider", "Attached");
            return;
        }
        if ((op === "img" && args[2] === "0") ||
            (["png", "jpeg", "cfill"].includes(op) && args[1] === "0") ||
            (op === "copy" && args[6] === "0") || (op === "rect" && args[0] === "0")) dirty = true;
        tunnel.oninstruction(op, args);
    };
    tunnel.connect = () => {
        clearTimeout(expiry);
        expiry = setTimeout(() => finish("viewer_unavailable"), 15000);
        socket = new WebSocket(url, "netratel.windows.v1");
        socket.onopen = () => {
            if (signal.aborted) return;
            clearTimeout(expiry);
            // Allow the server's 30-second setup deadline and close reason to arrive first.
            expiry = setTimeout(() => finish("first_display_timeout"), 40000);
            const fields = { Width: root.clientWidth, Height: root.clientHeight };
            if (allowPaste) fields.Paste = true;
            if (voice) fields.Microphone = true;
            if (quality !== 0) fields.Quality = quality;
            if (!saved) {
                fields.Username = form.querySelector("input[type=text]").value.trim();
                fields.Password = form.querySelector("input[type=password]").value;
                form.reset();
            }
            socket.send(JSON.stringify(fields));
            set("attempts", "1");
            tunnel.setState(Guacamole.Tunnel.State.OPEN);
            started = previous = performance.now();
            timer = setInterval(report, 1000);
        };
        socket.onmessage = event => {
            if (signal.aborted) return;
            // Base64 image chunks are ASCII. Avoid a second full-size allocation.
            bytes += /[^\x00-\x7f]/.test(event.data) ? encoder.encode(event.data).length : event.data.length;
            last = new Date();
            try { parser.receive(event.data); }
            catch { finish("display_error"); }
        };
        socket.onclose = event => finish(/^[a-z_]{1,40}$/.test(event.reason) ? event.reason :
            (drawn ? "transport_interrupted" : "viewer_unavailable"));
    };
    root.append(screen);
    observer.observe(root);
    if (saved) client.connect();
    else {
        expiry = setTimeout(() => finish("reservation_expired"), Math.max(0, attachBy));
        form.hidden = false;
        form.querySelector("input").focus();
        form.addEventListener("submit", e => {
            e.preventDefault();
            form.hidden = true;
            state("connecting");
            client.connect();
        }, { signal, once: true });
    }
}
