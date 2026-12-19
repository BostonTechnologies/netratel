import { bindPaste } from './desktop-paste.js';
const approvedMessage = 0x4e524333; // NRC3
const deniedMessage = 0x4e524433; // NRD3
const maximumQueue = 48;
const frameFreshnessMs = 2800;
const inputTimeoutMs = 2500;
const maximumLeaseMs = 300_000;
const normalizedMaximum = 65535;
const move = 1;
const buttonDown = 2;
const buttonUp = 3;
const wheel = 4;
const horizontalWheel = 5;
const keyDown = 6;
const keyUp = 7;
const heartbeat = 8;
const suspendInput = 9;
const activateInput = 10;
const buttonMasks = [1, 4, 2, 8, 16];
const relayFailures = new Set(['expired', 'input_revoked', 'input_frame_stale', 'input_relay_rejected',
    'input_relay_unavailable', 'input_native_refused', 'input_higher_integrity', 'input_desktop_unavailable',
    'input_target_changed', 'input_local_priority', 'input_local_stop', 'input_held_release_failed',
    'input_local_priority_unavailable']);
const isRealInput = kind => kind >= move && kind <= keyUp;

// Set 1 scan codes preserve key positions and modifiers in the remote Windows layout.
const scanCodes = new Map([
    ['Escape', 0x01], ['Minus', 0x0c], ['Equal', 0x0d], ['Backspace', 0x0e], ['Tab', 0x0f],
    ['BracketLeft', 0x1a], ['BracketRight', 0x1b], ['Enter', 0x1c], ['ControlLeft', 0x1d],
    ['Semicolon', 0x27], ['Quote', 0x28], ['Backquote', 0x29], ['ShiftLeft', 0x2a], ['Backslash', 0x2b],
    ['Comma', 0x33], ['Period', 0x34], ['Slash', 0x35], ['ShiftRight', 0x36], ['NumpadMultiply', 0x37],
    ['AltLeft', 0x38], ['Space', 0x39], ['CapsLock', 0x3a], ['NumLock', 0x45], ['ScrollLock', 0x46],
    ['Numpad7', 0x47], ['Numpad8', 0x48], ['Numpad9', 0x49], ['NumpadSubtract', 0x4a],
    ['Numpad4', 0x4b], ['Numpad5', 0x4c], ['Numpad6', 0x4d], ['NumpadAdd', 0x4e],
    ['Numpad1', 0x4f], ['Numpad2', 0x50], ['Numpad3', 0x51], ['Numpad0', 0x52], ['NumpadDecimal', 0x53],
    ['IntlBackslash', 0x56], ['F11', 0x57], ['F12', 0x58], ['KanaMode', 0x70],
    ['IntlRo', 0x73], ['Convert', 0x79], ['NonConvert', 0x7b], ['IntlYen', 0x7d], ['NumpadComma', 0x7e],
    ['NumpadEnter', 0x11c], ['ControlRight', 0x11d], ['NumpadDivide', 0x135], ['AltRight', 0x138],
    ['Home', 0x147], ['ArrowUp', 0x148], ['PageUp', 0x149], ['ArrowLeft', 0x14b], ['ArrowRight', 0x14d],
    ['End', 0x14f], ['ArrowDown', 0x150], ['PageDown', 0x151], ['Insert', 0x152], ['Delete', 0x153],
    ['MetaLeft', 0x15b], ['MetaRight', 0x15c], ['ContextMenu', 0x15d]
]);
for (const [row, start] of [['QWERTYUIOP', 0x10], ['ASDFGHJKL', 0x1e], ['ZXCVBNM', 0x2c]]) {
    [...row].forEach((letter, index) => scanCodes.set('Key' + letter, start + index));
}
[...'1234567890'].forEach((number, index) => scanCodes.set('Digit' + number, 0x02 + index));
for (let n = 1; n <= 10; n++) scanCodes.set('F' + n, 0x3a + n);

export function displayPoint(clientX, clientY, rect, frameWidth, frameHeight, fit) {
    if (rect.width <= 0 || rect.height <= 0 || frameWidth <= 0 || frameHeight <= 0) return null;
    const scale = Math.min(rect.width / frameWidth, rect.height / frameHeight);
    const width = fit ? frameWidth * scale : rect.width;
    const height = fit ? frameHeight * scale : rect.height;
    const x = (clientX - rect.left - (rect.width - width) / 2) / width;
    const y = (clientY - rect.top - (rect.height - height) / 2) / height;
    if (x < 0 || x >= 1 || y < 0 || y >= 1) return null;
    return { x: Math.round(x * normalizedMaximum), y: Math.round(y * normalizedMaximum) };
}

export function bindAttendedControl(viewer, canvas, relativePath, owner, getRenderedFrame) {
    const url = new URL(relativePath, document.baseURI);
    if (url.origin !== location.origin || url.protocol !== 'https:') {
        throw new Error('Remote control requires its same HTTPS origin.');
    }
    url.protocol = 'wss:';
    url.searchParams.set('inputResults', '1');
    url.searchParams.set('paste', '1');
    const viewport = canvas.closest('.support-viewport');
    const handlers = new AbortController();
    const options = { signal: handlers.signal };
    let control;
    const paste = bindPaste(viewer, viewport, handlers.signal, (bytes, chord) => {
        if (!control?.paste || !windowForeground()) return false;
        const item = { kind: 11, code: Number(chord), x: bytes.length, bytes, issued: Date.now() };
        if (control.active) enqueue(item);
        else { control.pendingPaste = item; waitForCurrentRender(); }
        return true;
    }, () => {
        if (!control) return;
        for (const code of control.pressedKeys) enqueue({ kind: keyUp, code });
        control.pressedKeys.clear();
    });
    let windowFocused = document.hasFocus();
    let pointerOutside = false;
    let lastInputAck;
    let controllerId;
    const emptyCounts = () => ({ observed: 0, sent: 0, acknowledged: 0, injected: 0, noOp: 0, legacy: 0,
        discarded: 0, coalesced: 0, timedOut: 0, hitTest: 0, geometry: 0, excluded: 0 });
    let counts = emptyCounts();

    function report(state) {
        owner.invokeMethodAsync('ControlStateAsync', state).catch(() => {});
    }

    function release(state = 'view') {
        const previous = control;
        if (!previous) return;
        control = undefined;
        paste.setEnabled(false);
        clearTimeout(previous.deadline);
        clearTimeout(previous.expiry);
        clearInterval(previous.heartbeat);
        clearInput(previous);
        if (previous.socket) {
            previous.socket.onopen = previous.socket.onmessage = previous.socket.onerror = previous.socket.onclose = null;
            if (previous.socket.readyState < WebSocket.CLOSING) previous.socket.close();
        }
        report(state);
    }

    function freshFrame(after = -Infinity) {
        const frame = getRenderedFrame();
        return frame && frame.at > after && performance.now() - frame.at < frameFreshnessMs ? frame : null;
    }

    function windowForeground() {
        return windowFocused && document.hasFocus() && !document.hidden;
    }

    function foreground() {
        return windowForeground() && document.activeElement === viewport && !pointerOutside;
    }

    function clearInput(attempt) {
        attempt.pendingPaste = undefined;
        counts.discarded += attempt.queue.filter(item => isRealInput(item.kind)).length;
        attempt.queue.length = 0;
        attempt.pressedButtons.clear();
        attempt.pressedKeys.clear();
        attempt.lastPoint = undefined;
        const pointerId = attempt.pointerId;
        attempt.pointerId = undefined;
        if (pointerId !== undefined && canvas.hasPointerCapture(pointerId)) canvas.releasePointerCapture(pointerId);
        delete canvas.dataset.controlling;
    }

    function pause() {
        const attempt = control;
        if (attempt) attempt.pendingPaste = undefined;
        if (!attempt?.active && !attempt?.activating) return;
        attempt.active = attempt.activating = false;
        clearInput(attempt);
        report('paused');
        // Queue the pause on the input socket even if one native ACK is in flight.
        // The relay preserves wire order, with at most that one event ahead of it.
        send(attempt, { kind: suspendInput });
    }

    function waitForCurrentRender() {
        if (control?.approved && !control.active && !control.activating) control.renderAfter = performance.now();
    }

    function tryActivate() {
        const attempt = control;
        if (!attempt?.approved || attempt.active || attempt.activating || attempt.awaiting.length ||
            !windowForeground()) return;
        if (attempt.requestButton && document.activeElement === attempt.requestButton) {
            viewport.focus({ preventScroll: true });
        }
        const frame = freshFrame(attempt.renderAfter);
        if (!frame || !foreground()) return;
        attempt.requestButton = undefined;
        attempt.activating = true;
        report('resuming');
        send(attempt, { kind: activateInput }, frame);
    }

    async function request(button) {
        if (!windowForeground()) {
            report('focus_required');
            return;
        }
        if (!freshFrame()) {
            report('frame_pending');
            return;
        }
        const attempt = { requestButton: button, sequence: 0n, queue: [], awaiting: [],
            pressedButtons: new Set(), pressedKeys: new Set() };
        counts = emptyCounts();
        controllerId = undefined;
        lastInputAck = undefined;
        control = attempt;
        report('pending');
        try {
            let ticket = await owner.invokeMethodAsync('GetControlTicketAsync');
            if (control !== attempt) return;
            if (!ticket || !windowForeground() || !freshFrame()) {
                release('unavailable');
                return;
            }
            const socket = attempt.socket = new WebSocket(url);
            socket.binaryType = 'arraybuffer';
            attempt.deadline = setTimeout(() => release('unavailable'), 36_000);
            socket.onopen = () => {
                const grant = Uint8Array.from(atob(ticket.replace(/-/g, '+').replace(/_/g, '/')), char => char.charCodeAt(0));
                ticket = '';
                socket.send(grant);
                grant.fill(0);
            };
            socket.onerror = () => release(attempt.approved ? 'input_relay_unavailable' : 'unavailable');
            socket.onclose = event => {
                if (performance.now() >= attempt.expiresAt) release('expired');
                else if (relayFailures.has(event.reason)) release(event.reason);
                else if (event.code === 1008) release('blocked');
                else if (event.code === 1000 && attempt.approved) release('input_revoked');
                else release(attempt.approved ? 'input_relay_unavailable' : 'unavailable');
            };
            socket.onmessage = event => receive(attempt, event.data);
        } catch {
            if (control === attempt) release('unavailable');
        }
    }

    function receive(attempt, bytes) {
        if (attempt !== control || !(bytes instanceof ArrayBuffer)) return;
        const data = new DataView(bytes);
        if (!attempt.approved) {
            if (data.byteLength === 4 && data.getUint32(0) === deniedMessage) {
                release('declined');
                return;
            }
            if ((data.byteLength === 8 || data.byteLength === 24 || data.byteLength === 25) && data.getUint32(0) === approvedMessage) {
                const remaining = data.getUint32(4, true);
                if (remaining <= 0 || remaining > maximumLeaseMs) {
                    release('unavailable');
                    return;
                }
                clearTimeout(attempt.deadline);
                attempt.paste = data.byteLength === 25 && data.getUint8(24) === 1;
                paste.setEnabled(attempt.paste);
                if (data.byteLength >= 24) {
                    const hex = Array.from(new Uint8Array(bytes, 8, 16), value => value.toString(16).padStart(2, '0')).join('');
                    controllerId = [hex.slice(0, 8), hex.slice(8, 12), hex.slice(12, 16), hex.slice(16, 20), hex.slice(20)].join('-');
                }
                attempt.approved = true;
                attempt.expiresAt = performance.now() + remaining;
                attempt.expiry = setTimeout(() => release('expired'), remaining);
                waitForCurrentRender();
                report('approved');
                attempt.heartbeat = setInterval(() => {
                    if (!attempt.active) return;
                    if (!foreground() || !freshFrame()) pause();
                    else if (!attempt.queue.length && !attempt.awaiting.length) enqueue({ kind: heartbeat });
                }, 750);
                return;
            }
        }
        const acknowledged = attempt.awaiting.shift();
        if (!acknowledged || (data.byteLength !== 8 && data.byteLength !== 9) ||
            data.getBigInt64(0, true) !== acknowledged.sequence) {
            release('unavailable');
            return;
        }
        const kind = acknowledged.kind;
        const outcome = data.byteLength === 9 ? data.getUint8(8) : 0;
        if (kind === 11) {
            paste.finish(({
                13: 'Clipboard write refused. Check focus, desktop and clipboard availability.',
                14: 'Windows clipboard written. Use the remote app’s Paste menu when ready.',
                15: 'Windows clipboard written and paste shortcut sent. Check insertion in the app.',
                16: 'Clipboard written. Insertion uncertain. Check the app before using its Paste menu.'
            })[outcome] ?? 'Delivery uncertain. Check the remote app.');
        } else if (data.byteLength === 9 && (isRealInput(kind) ? outcome !== 1 && outcome !== 2 : outcome !== 3)) {
            release('input_relay_rejected');
            return;
        }
        watchAcknowledgements(attempt);
        if (kind === suspendInput) waitForCurrentRender();
        if (kind === activateInput && attempt.activating) {
            if (!foreground() || !freshFrame()) {
                pause();
                return;
            }
            attempt.activating = false;
            attempt.active = true;
            attempt.delivered = false;
            canvas.dataset.controlling = 'true';
            report('ready');
            const item = attempt.pendingPaste;
            attempt.pendingPaste = undefined;
            if (item && Date.now() - item.issued < 2500) enqueue(item);
        }
        if (isRealInput(kind)) {
            counts.acknowledged++;
            lastInputAck = performance.now();
            if (outcome === 1) counts.injected++;
            else if (outcome === 2) counts.noOp++;
            else counts.legacy++;
            if (attempt.active && outcome === 1 && !attempt.delivered) {
                attempt.delivered = true;
                report('delivered');
            } else if (attempt.active && outcome === 0 && !attempt.delivered) report('acknowledged');
        }
        flush(attempt);
    }

    function flush(attempt) {
        if (attempt.awaiting.length || !attempt.active || !attempt.queue.length) return;
        const frame = freshFrame();
        if (!frame || !foreground()) {
            pause();
            return;
        }
        send(attempt, attempt.queue.shift(), frame);
    }

    function watchAcknowledgements(attempt) {
        clearTimeout(attempt.deadline);
        const next = attempt.awaiting[0];
        if (next) attempt.deadline = setTimeout(() => {
            if (isRealInput(next.kind)) counts.timedOut++;
            release('input_ack_timeout');
        }, Math.max(0, next.deadline - performance.now()));
    }

    function send(attempt, item, frame) {
        if (attempt.socket.readyState !== WebSocket.OPEN) {
            release('unavailable');
            return;
        }
        if (performance.now() >= attempt.expiresAt) {
            release('expired');
            return;
        }
        if (item.bytes && Date.now() - item.issued >= 2500) { flush(attempt); return; }
        const data = new DataView(new ArrayBuffer(item.bytes ? 45 + item.bytes.length : 37));
        if (item.bytes) {
            data.setBigInt64(37, BigInt(item.issued), true);
            new Uint8Array(data.buffer, 45).set(item.bytes);
        }
        data.setBigInt64(0, ++attempt.sequence, true);
        data.setBigInt64(8, frame?.sequence ?? 0n, true);
        data.setBigInt64(16, frame?.displayGeneration ?? 0n, true);
        data.setInt32(24, item.x ?? 0, true);
        data.setInt32(28, item.y ?? 0, true);
        data.setInt16(32, item.delta ?? 0, true);
        data.setUint16(34, item.code ?? 0, true);
        data.setUint8(36, item.kind);
        attempt.awaiting.push({ kind: item.kind, sequence: attempt.sequence, deadline: performance.now() + inputTimeoutMs });
        watchAcknowledgements(attempt);
        try {
            attempt.socket.send(data.buffer);
            if (item.bytes) { item.bytes.fill(0); new Uint8Array(data.buffer).fill(0); }
            if (isRealInput(item.kind)) counts.sent++;
        }
        catch { release('input_relay_unavailable'); }
    }

    function enqueue(item) {
        const attempt = control;
        if (!attempt?.active) return;
        const queue = attempt.queue;
        if (item.kind === move && queue.at(-1)?.kind === move) {
            queue[queue.length - 1] = item;
            counts.coalesced++;
        }
        else if (queue.length < maximumQueue) queue.push(item);
        else {
            release('input_queue_full');
            return;
        }
        flush(attempt);
    }

    function point(event) {
        if (document.elementFromPoint(event.clientX, event.clientY) !== canvas) {
            counts.hitTest++;
            return null;
        }
        const position = displayPoint(event.clientX, event.clientY, canvas.getBoundingClientRect(), canvas.width, canvas.height,
            canvas.dataset.fit === 'true');
        if (!position) counts.geometry++;
        return position;
    }

    function pointer(event, kind) {
        if (!control?.active) return;
        counts.observed++;
        if (event.pointerType === 'touch' || (kind !== move && (event.button < 0 || event.button > 4))) {
            counts.excluded++;
            return;
        }
        const inside = point(event);
        if (inside) control.lastPoint = inside;
        const position = kind === buttonUp ? inside ?? control.lastPoint : inside;
        if (!position) return;
        if (kind === buttonDown) {
            canvas.setPointerCapture(event.pointerId);
            control.pointerId = event.pointerId;
            control.pressedButtons.add(event.button);
        }
        if (kind === buttonUp && !control.pressedButtons.delete(event.button)) return;
        event.preventDefault();
        enqueue({ kind, ...position, code: kind === move ? 0 : event.button });
    }

    function scroll(event) {
        if (!control?.active) return;
        counts.observed++;
        const position = point(event);
        if (!position) return;
        event.preventDefault();
        const scale = event.deltaMode === 1 ? 40 : event.deltaMode === 2 ? 360 : 1;
        const delta = value => Math.round(Math.max(-1200, Math.min(1200, value * scale)));
        if (delta(event.deltaY)) enqueue({ kind: wheel, ...position, delta: -delta(event.deltaY) });
        if (delta(event.deltaX)) enqueue({ kind: horizontalWheel, ...position, delta: delta(event.deltaX) });
    }

    function key(event, kind) {
        if (!control?.active) return;
        counts.observed++;
        const code = scanCodes.get(event.code);
        if (event.target !== viewport || !code) {
            counts.excluded++;
            return;
        }
        event.preventDefault();
        event.stopPropagation();
        if (kind === keyUp && !control.pressedKeys.delete(code)) return;
        if (kind === keyDown) {
            if (event.repeat && !control.pressedKeys.has(code)) return;
            control.pressedKeys.add(code);
        }
        enqueue({ kind, code });
    }

    viewer.addEventListener('click', event => {
        const button = event.target.closest('[data-support-control]');
        if (!button || button.disabled) return;
        if (control) release();
        else if (matchMedia('(any-pointer: fine)').matches) void request(button);
        else report('pointer_required');
    }, options);
    window.addEventListener('blur', () => { windowFocused = false; pause(); }, options);
    window.addEventListener('focus', () => { windowFocused = true; waitForCurrentRender(); }, options);
    viewport.addEventListener('blur', pause, options);
    viewport.addEventListener('focus', () => {
        pointerOutside = false;
        if (!control?.requestButton) waitForCurrentRender();
    }, options);
    viewport.addEventListener('pointerenter', () => { pointerOutside = false; waitForCurrentRender(); }, options);
    viewport.addEventListener('pointerleave', () => { pointerOutside = true; pause(); }, options);
    viewport.addEventListener('keydown', event => key(event, keyDown), options);
    viewport.addEventListener('keyup', event => key(event, keyUp), options);
    for (const eventName of ['pointermove', 'pointerdown', 'pointerup', 'wheel']) {
        viewport.addEventListener(eventName, event => {
            if (!control?.active || event.target === canvas) return;
            counts.observed++;
            counts.hitTest++;
        }, { ...options, capture: true, passive: true });
    }
    canvas.addEventListener('pointermove', event => {
        const mask = buttonMasks[event.button];
        // Pointer Events report an extra button transition as a move during a drag.
        pointer(event, mask ? ((event.buttons & mask) ? buttonDown : buttonUp) : move);
    }, options);
    canvas.addEventListener('pointerdown', event => pointer(event, buttonDown), options);
    canvas.addEventListener('pointerup', event => pointer(event, buttonUp), options);
    canvas.addEventListener('pointercancel', pause, options);
    canvas.addEventListener('contextmenu', event => { if (control?.active) event.preventDefault(); }, options);
    canvas.addEventListener('wheel', scroll, { ...options, passive: false });
    return {
        release, pause, rendered: tryActivate,
        diagnostics(now) {
            return {
                inputObserved: String(counts.observed),
                inputDelivery: `${counts.sent} / ${counts.acknowledged}`,
                inputNative: `${counts.injected} / ${counts.noOp} / ${counts.legacy}`,
                inputDiscarded: `${counts.discarded} / ${counts.coalesced} / ${counts.timedOut}`,
                inputController: controllerId ?? '—',
                inputHitTesting: `${counts.hitTest} / ${counts.geometry}`,
                inputExcluded: String(counts.excluded),
                inputAckAge: lastInputAck === undefined ? '—' : `${((now - lastInputAck) / 1000).toFixed(1)} s ago`
            };
        },
        dispose() { release(); handlers.abort(); }
    };
}
