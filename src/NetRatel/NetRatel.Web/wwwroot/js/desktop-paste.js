// Clipboard data stays outside Blazor, recovery storage and diagnostic counters.
export function encodePlainText(text) {
    if (!text || text.length > 65536 || /[\0\uD800-\uDFFF]/u.test(text)) return null;
    const bytes = new TextEncoder().encode(text);
    return bytes.length <= 65536 ? bytes : null;
}

export function bindPaste(viewer, surface, signal, send, releaseKeys) {
    const panel = viewer.querySelector('[data-paste-panel]');
    const message = viewer.querySelector('[data-paste-result]');
    const box = panel?.querySelector('textarea');
    const actions = viewer.querySelectorAll('[data-paste-action]');
    let enabled = false, pending = false, generation = 0, timeout, gesture, insert = true;
    function report(value) { if (message) message.textContent = value; }
    function finish(value) {
        clearTimeout(timeout);
        pending = false;
        generation++;
        report(value);
    }
    function setEnabled(value) {
        enabled = value;
        for (const button of actions) button.disabled = !value;
        if (!value) {
            held.clear();
            if (box) { box.value = ''; panel.hidden = true; }
            if (pending) finish('Delivery uncertain. Check the remote app before pasting again.');
            generation++;
        }
    }
    function deliver(value, chord) {
        if (!enabled || pending || signal.aborted || !document.hasFocus() || document.hidden) return;
        const bytes = encodePlainText(value);
        if (!bytes) return report('Use nonempty plain text up to 64 KiB UTF-8, without NUL or invalid Unicode.');
        if (box) { box.value = ''; panel.hidden = true; }
        surface.focus({ preventScroll: true });
        if (document.activeElement !== surface) return;
        held.clear();
        releaseKeys();
        pending = true;
        report('Sending text…');
        timeout = setTimeout(() => finish('Delivery uncertain. Check the app, then use its Paste menu if needed.'), 3000);
        if (!send(bytes, chord)) finish('Focus the desktop and wait for active control.');
    }
    function manual(chord) {
        if (!box || !enabled || pending) return;
        insert = chord;
        panel.hidden = false;
        box.focus();
        report('Paste plain text in the local box, then send.');
    }
    async function action(event) {
        const button = event.target.closest('[data-paste-action]');
        if (!button || !enabled || pending) return;
        const op = button.dataset.pasteAction;
        if (op === 'manual') return manual(true);
        if (op === 'cancel') { box.value = ''; panel.hidden = true; report(''); return; }
        if (op === 'send') return deliver(box.value, insert);
        // Safari does not focus a clicked button by default. Keep the async
        // permission result tied to this action and discard it on focus loss.
        button.focus({ preventScroll: true });
        const current = ++generation;
        const chord = op === 'insert';
        try {
            const value = await navigator.clipboard.readText();
            if (current === generation && document.hasFocus() && document.activeElement === button) deliver(value, chord);
        } catch {
            if (current === generation) manual(chord);
        }
    }
    viewer.addEventListener('click', action, { signal });
    function focused() { return enabled && document.activeElement === surface && document.hasFocus(); }
    // Capture before Guacamole.Keyboard. Leave the browser default enabled
    // until it supplies the real paste event (including Safari's event path).
    // Defer remote modifier-down until we know whether this is a local
    // paste. In particular, forwarding Command alone opens Windows Start.
    const held = new Map();
    let replaying = false;
    function flushModifiers() {
        replaying = true;
        try {
            for (const event of held.values()) surface.dispatchEvent(new KeyboardEvent('keydown', event));
        } finally { held.clear(); replaying = false; }
    }
    function shortcut(e) {
        if (replaying || !focused() || e.target !== surface) return;
        if (e.type === 'keydown' && /^(Control|Meta)(Left|Right)$/.test(e.code)) {
            e.stopImmediatePropagation();
            if (!e.repeat) held.set(e.code, e);
            return;
        }
        if (e.code === 'KeyV' && (e.ctrlKey || e.metaKey) && !e.altKey) held.clear();
        else if (e.type === 'keydown' || e.type === 'keyup') flushModifiers();
        if (e.code !== 'KeyV' || (!(e.ctrlKey || e.metaKey) && !gesture) || e.altKey) return;
        e.stopImmediatePropagation();
        if (e.type === 'keyup' || e.repeat) { e.preventDefault(); return; }
        releaseKeys();
        clearTimeout(gesture);
        gesture = setTimeout(() => { gesture = null; if (focused()) manual(true); }, 500);
    }
    surface.addEventListener('pointerdown', flushModifiers, { signal, capture: true });
    for (const type of ['keydown', 'keypress', 'keyup'])
        surface.addEventListener(type, shortcut, { signal, capture: true });
    surface.addEventListener('paste', event => {
        if (!focused() || event.target !== surface) return;
        event.preventDefault();
        event.stopImmediatePropagation();
        clearTimeout(gesture);
        gesture = null;
        if (!event.clipboardData || event.clipboardData.files.length) return report('Only plain text is supported.');
        deliver(event.clipboardData.getData('text/plain'), true);
    }, { signal, capture: true });
    function blur() { held.clear(); clearTimeout(gesture); gesture = null; generation++; }
    surface.addEventListener('blur', blur, { signal });
    window.addEventListener('blur', blur, { signal });
    signal.addEventListener('abort', () => { blur(); setEnabled(false); });
    setEnabled(false);
    return { setEnabled, finish, focused };
}
