// Credentials supplied manually are sent directly on the authenticated viewer
// socket. Saved accounts have no browser-side credential fields.
const active = new WeakMap();
export function close(root) { active.get(root)?.(); }
export function forget() {}

export async function open(root, path, library, saved, onState) {
    close(root);
    const { Guacamole } = await import(new URL(library, document.baseURI));
    const url = new URL(path, document.baseURI);
    if (url.origin !== location.origin || url.protocol !== "https:") throw new Error("HTTPS is required");
    url.protocol = "wss:";
    const tunnel = new Guacamole.Tunnel();
    const parser = new Guacamole.Parser();
    const client = new Guacamole.Client(tunnel);
    const display = client.getDisplay();
    const screen = display.getElement();
    const events = new AbortController();
    const signal = events.signal;
    const state = message => onState.invokeMethodAsync("WindowsStateAsync", message).catch(() => close(root));
    let socket, ended = false, drawn = false;
    const fit = () => {
        if (display.getWidth() && display.getHeight())
            display.scale(Math.min(root.clientWidth / display.getWidth(), root.clientHeight / display.getHeight()));
    };
    const observer = new ResizeObserver(fit);
    function stop() {
        if (ended) return;
        ended = true;
        events.abort();
        observer.disconnect();
        client.disconnect();
        socket?.close();
        screen.remove();
        active.delete(root);
    }
    active.set(root, stop);
    const keyboard = new Guacamole.Keyboard(root);
    keyboard.onkeydown = key => { client.sendKeyEvent(1, key); return false; };
    keyboard.onkeyup = key => client.sendKeyEvent(0, key);
    root.addEventListener("blur", () => keyboard.reset(), { signal });
    window.addEventListener("pagehide", stop, { signal });
    window.addEventListener("blur", () => keyboard.reset(), { signal });
    screen.addEventListener("mousedown", () => root.focus(), { signal });
    const mouse = new Guacamole.Mouse(screen);
    mouse.onEach(["mousedown", "mousemove", "mouseup"], e => client.sendMouseState(e.state, true));
    screen.addEventListener("contextmenu", e => e.preventDefault(), { signal });
    const opcodes = { nop: 0, sync: 1, key: 2, mouse: 3, ack: 4 };
    tunnel.sendMessage = (op, ...args) => {
        if (socket?.readyState !== WebSocket.OPEN || !Object.hasOwn(opcodes, op)) return;
        if (socket.bufferedAmount > 262144) { socket.close(); return; }
        if (op === "ack") args = [args[0], args[2]];
        socket.send(JSON.stringify([opcodes[op], ...args.map(Number)]));
    };
    tunnel.disconnect = () => socket?.close();
    display.onresize = fit;
    parser.oninstruction = (op, args) => {
        tunnel.oninstruction(op, args);
        if (!drawn && ["img", "png", "jpeg"].includes(op)) {
            drawn = true;
            state("connected");
            root.focus();
        }
    };
    tunnel.connect = () => {
        const fields = { Width: Math.round(root.clientWidth), Height: Math.round(root.clientHeight) };
        if (!saved) {
            const form = root.closest(".support-viewer").querySelector("[data-windows-auth]");
            fields.Username = form.querySelector("input[type=text]").value.trim();
            const password = form.querySelector("input[type=password]");
            fields.Password = password.value;
            password.value = "";
        }
        socket = new WebSocket(url, "netratel.windows.v1");
        socket.onopen = () => {
            socket.send(JSON.stringify(fields));
            delete fields.Password;
            delete fields.Username;
            tunnel.setState(Guacamole.Tunnel.State.OPEN);
        };
        socket.onmessage = event => parser.receive(event.data);
        socket.onclose = event => {
            if (ended) return;
            state(event.reason || (drawn ? "disconnected" : "gateway_unavailable"));
            stop();
        };
    };
    root.append(screen);
    observer.observe(root);
    if (saved) client.connect();
    else {
        const form = root.closest(".support-viewer").querySelector("[data-windows-auth]");
        form.hidden = false;
        form.querySelector("input").focus();
        form.addEventListener("submit", e => {
            e.preventDefault();
            form.hidden = true;
            client.connect();
        }, { signal });
    }
}
