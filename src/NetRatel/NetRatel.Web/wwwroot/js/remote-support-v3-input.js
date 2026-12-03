const activeMessage = 0x4e524333; // NRC3
const deniedMessage = 0x4e524433; // NRD3
const maximumQueue = 48;
const frameFreshnessMs = 2800;
const inputTimeoutMs = 2500;
const activationTimeoutMs = 18_000;
const normalizedMaximum = 65535;
const move = 1;
const buttonDown = 2;
const buttonUp = 3;
const wheel = 4;
const horizontalWheel = 5;
const keyDown = 6;
const keyUp = 7;
const heartbeat = 8;
const buttonMasks = [1, 4, 2, 8, 16];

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
    const viewport = canvas.closest('.support-viewport');
    const handlers = new AbortController();
    const options = { signal: handlers.signal };
    let control;

    function report(state) {
        owner.invokeMethodAsync('ControlStateAsync', state).catch(() => {});
    }

    function release(state = 'view') {
        const previous = control;
        if (!previous) return;
        control = undefined;
        clearTimeout(previous.deadline);
        clearInterval(previous.activation);
        clearInterval(previous.heartbeat);
        if (previous.socket) {
            previous.socket.onopen = previous.socket.onmessage = previous.socket.onerror = previous.socket.onclose = null;
            if (previous.socket.readyState < WebSocket.CLOSING) previous.socket.close();
        }
        delete canvas.dataset.controlling;
        report(state);
    }

    function freshFrame() {
        const frame = getRenderedFrame();
        return frame && performance.now() - frame.at < frameFreshnessMs ? frame : null;
    }

    function releaseRunning() {
        if (control?.active || control?.activating) release();
    }

    function tryActivate(attempt) {
        if (control !== attempt || attempt.activating || document.hidden || !document.hasFocus() || !freshFrame()) return;
        clearInterval(attempt.activation);
        clearTimeout(attempt.deadline);
        attempt.activating = true;
        attempt.queue.push({ kind: heartbeat });
        flush(attempt);
    }

    async function request() {
        if (document.hidden || !document.hasFocus()) {
            report('focus_required');
            return;
        }
        if (!freshFrame()) {
            report('frame_pending');
            return;
        }
        const attempt = { sequence: 0n, queue: [], pressedButtons: new Set() };
        control = attempt;
        report('pending');
        try {
            let ticket = await owner.invokeMethodAsync('GetControlTicketAsync');
            if (control !== attempt) return;
            if (!ticket || document.hidden || !document.hasFocus() || !freshFrame()) {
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
            socket.onerror = () => release('unavailable');
            socket.onclose = event => release(event?.code === 1008 ? 'blocked' :
                attempt.active ? 'view' : attempt.approved ? 'unavailable' : 'expired');
            socket.onmessage = event => receive(attempt, event.data);
        } catch {
            if (control === attempt) release('unavailable');
        }
    }

    function receive(attempt, bytes) {
        if (attempt !== control || !(bytes instanceof ArrayBuffer)) return;
        const data = new DataView(bytes);
        if (!attempt.approved && data.byteLength === 4) {
            if (data.getUint32(0) === deniedMessage) {
                release('declined');
                return;
            }
            if (data.getUint32(0) === activeMessage) {
                clearTimeout(attempt.deadline);
                attempt.approved = true;
                report('approved');
                attempt.deadline = setTimeout(() => release('focus_required'), activationTimeoutMs);
                attempt.activation = setInterval(() => tryActivate(attempt), 100);
                tryActivate(attempt);
                return;
            }
        }
        if (!attempt.awaiting || data.byteLength !== 8 || data.getBigInt64(0, true) !== attempt.sequence) {
            release('unavailable');
            return;
        }
        clearTimeout(attempt.deadline);
        attempt.awaiting = false;
        if (attempt.activating) {
            if (document.hidden || !document.hasFocus() || !freshFrame()) {
                release();
                return;
            }
            attempt.activating = false;
            attempt.active = true;
            canvas.dataset.controlling = 'true';
            viewport.focus({ preventScroll: true });
            report('active');
            attempt.heartbeat = setInterval(() => {
                if (!freshFrame()) release();
                else if (!attempt.queue.length && !attempt.awaiting) enqueue({ kind: heartbeat });
            }, 750);
        }
        flush(attempt);
    }

    function flush(attempt) {
        if (attempt.awaiting || !attempt.queue.length) return;
        const frame = freshFrame();
        if (!frame || !document.hasFocus() || document.hidden || attempt.socket.readyState !== WebSocket.OPEN) {
            release();
            return;
        }
        const item = attempt.queue.shift();
        const data = new DataView(new ArrayBuffer(37));
        data.setBigInt64(0, ++attempt.sequence, true);
        data.setBigInt64(8, frame.sequence, true);
        data.setBigInt64(16, frame.displayGeneration, true);
        data.setInt32(24, item.x ?? 0, true);
        data.setInt32(28, item.y ?? 0, true);
        data.setInt16(32, item.delta ?? 0, true);
        data.setUint16(34, item.code ?? 0, true);
        data.setUint8(36, item.kind);
        attempt.awaiting = true;
        attempt.deadline = setTimeout(() => release('unavailable'), inputTimeoutMs);
        attempt.socket.send(data.buffer);
    }

    function enqueue(item) {
        const attempt = control;
        if (!attempt?.active) return;
        const queue = attempt.queue;
        if (item.kind === move && queue.at(-1)?.kind === move) queue[queue.length - 1] = item;
        else if (queue.length < maximumQueue) queue.push(item);
        else {
            release('unavailable');
            return;
        }
        flush(attempt);
    }

    function point(event) {
        if (document.elementFromPoint(event.clientX, event.clientY) !== canvas) return null;
        return displayPoint(event.clientX, event.clientY, canvas.getBoundingClientRect(), canvas.width, canvas.height,
            canvas.dataset.fit === 'true');
    }

    function pointer(event, kind) {
        if (!control?.active || event.pointerType === 'touch') return;
        const inside = point(event);
        if (inside) control.lastPoint = inside;
        const position = kind === buttonUp ? inside ?? control.lastPoint : inside;
        if (!position || (kind !== move && (event.button < 0 || event.button > 4))) return;
        if (kind === buttonDown) {
            viewport.focus({ preventScroll: true });
            canvas.setPointerCapture(event.pointerId);
            control.pressedButtons.add(event.button);
        }
        if (kind === buttonUp && !control.pressedButtons.delete(event.button)) return;
        event.preventDefault();
        enqueue({ kind, ...position, code: kind === move ? 0 : event.button });
    }

    function scroll(event) {
        if (!control?.active) return;
        const position = point(event);
        if (!position) return;
        event.preventDefault();
        const scale = event.deltaMode === 1 ? 40 : event.deltaMode === 2 ? 360 : 1;
        const delta = value => Math.round(Math.max(-1200, Math.min(1200, value * scale)));
        if (delta(event.deltaY)) enqueue({ kind: wheel, ...position, delta: -delta(event.deltaY) });
        if (delta(event.deltaX)) enqueue({ kind: horizontalWheel, ...position, delta: delta(event.deltaX) });
    }

    function key(event, kind) {
        if (!control?.active || event.target !== viewport) return;
        const code = scanCodes.get(event.code);
        if (!code) return;
        event.preventDefault();
        event.stopPropagation();
        enqueue({ kind, code });
    }

    viewer.addEventListener('pointerdown', event => {
        // Releasing with the mouse should preserve viewport focus until the
        // click runs; otherwise blur would turn that click into a new request.
        if (control?.active && event.target.closest('[data-support-control]')) event.preventDefault();
    }, options);
    viewer.addEventListener('click', event => {
        const button = event.target.closest('[data-support-control]');
        if (!button || button.disabled) return;
        if (control) release();
        else if (matchMedia('(any-pointer: fine)').matches) void request();
        else report('pointer_required');
    }, options);
    window.addEventListener('blur', releaseRunning, options);
    viewport.addEventListener('blur', () => { if (control?.active) release(); }, options);
    viewport.addEventListener('keydown', event => key(event, keyDown), options);
    viewport.addEventListener('keyup', event => key(event, keyUp), options);
    canvas.addEventListener('pointermove', event => {
        const mask = buttonMasks[event.button];
        // Pointer Events report an extra button transition as a move during a drag.
        pointer(event, mask ? ((event.buttons & mask) ? buttonDown : buttonUp) : move);
    }, options);
    canvas.addEventListener('pointerdown', event => pointer(event, buttonDown), options);
    canvas.addEventListener('pointerup', event => pointer(event, buttonUp), options);
    canvas.addEventListener('pointercancel', () => release(), options);
    canvas.addEventListener('contextmenu', event => { if (control?.active) event.preventDefault(); }, options);
    canvas.addEventListener('wheel', scroll, { ...options, passive: false });
    return { release, releaseRunning, dispose() { release(); handlers.abort(); } };
}
