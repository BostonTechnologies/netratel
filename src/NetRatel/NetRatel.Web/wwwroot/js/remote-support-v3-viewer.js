import { bindAttendedControl } from "./remote-support-v3-input.js";

const viewers = new WeakMap();
const recoveryKey = 'netratel.remote-support.v3';
const headerLength = 52;
const maximumJpegBytes = 4 * 1024 * 1024;
const frameMagic = 0x4e525333; // NRS3
const ackMagic = 0x4e524133; // NRA3
const attachedMagic = 0x4e524833; // NRH3
const pauseMagic = 0x4e525033; // NRP3
const resumeMagic = 0x4e525633; // NRV3
const telemetryMagic = 0x4e525433; // NRT3
const qualityMagic = 0x4e525133; // NRQ3
const recoveryBudgetMs = 60_000;

export function recover() {
    try {
        return JSON.parse(sessionStorage.getItem(recoveryKey));
    } catch {
        return null;
    }
}

export function forget(sessionId) {
    try {
        if (recover()?.sessionId === sessionId) sessionStorage.removeItem(recoveryKey);
    } catch {
        // Storage may be unavailable in a restricted browser.
    }
}

export function open(canvas, fullscreen, relativePath, owner, recovery, remainingMs, controlPath) {
    close(canvas);
    const url = new URL(relativePath, document.baseURI);
    if (url.origin !== location.origin || url.protocol !== 'https:') {
        throw new Error('Remote Support requires its same HTTPS origin.');
    }
    url.protocol = 'wss:';
    try {
        sessionStorage.setItem(recoveryKey, JSON.stringify(recovery));
    } catch {
        // Viewing still works when the browser disables storage.
    }

    const context = canvas.getContext('2d', { alpha: false });
    const viewer = canvas.closest('.support-viewer') ?? canvas;
    const qualitySelectors = [...viewer.querySelectorAll('[data-support-quality]')];
    if (qualitySelectors.length) url.searchParams.set('quality', '1');
    let quality = 0;
    const metrics = new Map([...viewer.querySelectorAll('[data-support-metric]')]
        .map(element => [element.dataset.supportMetric, element]));
    const lifetime = performance.now() + Math.max(0, remainingMs);
    let sampledAt = performance.now();
    let receivedBytes = 0;
    let renderedFrames = 0;
    let lastRender;
    let firstFrame;
    let relayTiming;
    let connection;
    let disposed = false;
    let fetchingTicket = false;
    let pageAway = false;
    let frozen = false;
    let retryTimer;
    let attempt = 0;
    let reconnectUntil;
    let state;
    let paint;
    let rendering = false;
    let queued;
    let rendered;
    const control = controlPath ? bindAttendedControl(viewer, canvas, controlPath, owner, () => rendered) : null;

    function report(next) {
        if (state === next) return;
        state = next;
        canvas.dataset.viewerState = next;
        // Rendering and transport ownership survive short Blazor outages.
        owner.invokeMethodAsync('ViewerStateAsync', next).catch(() => {});
    }

    function clearFrame(preserveApproval = false) {
        if (preserveApproval) control?.pause();
        else control?.release('unavailable');
        rendered = undefined;
        paint?.cancel();
        queued = undefined;
        delete canvas.dataset.hasFrame;
        canvas.width = canvas.height = 1;
        lastRender = undefined;
        relayTiming = undefined;
        receivedBytes = renderedFrames = 0;
        updateMetrics();
    }

    function updateMetrics() {
        const now = performance.now();
        const seconds = Math.max(0.001, (now - sampledAt) / 1000);
        const live = lastRender !== undefined;
        const values = {
            fps: live ? (renderedFrames / seconds).toFixed(1) : '—',
            resolution: live ? `${canvas.width} × ${canvas.height}` : '—',
            throughput: live ? `${(receivedBytes * 8 / seconds / 1_000_000).toFixed(2)} Mbps` : '—',
            age: live ? `${Math.round(now - lastRender)} ms` : '—',
            firstFrame: firstFrame === undefined ? '—' : `${(firstFrame / 1000).toFixed(2)} s`,
            renderAck: live && relayTiming ? `${relayTiming.ack} ms` : '—',
            capture: live && relayTiming ? `${relayTiming.capture} ms` : '—',
            abandoned: live && relayTiming ? String(relayTiming.abandoned) : '—',
            ...control?.diagnostics(now)
        };
        for (const [key, element] of metrics) element.textContent = values[key] ?? '—';
        sampledAt = now;
        receivedBytes = renderedFrames = 0;
    }

    function syncVisibility(peer = connection) {
        if (!peer || peer.socket.readyState !== WebSocket.OPEN) return;
        const background = document.hidden || frozen || pageAway;
        if (peer.background === background) return;
        peer.background = background;
        if (background) {
            report('paused');
            clearFrame(true);
        } else if (peer.confirmed) {
            report('resuming');
        }
        if (background || peer.generation > 0n) {
            peer.canRender = false;
            const message = new DataView(new ArrayBuffer(12));
            message.setUint32(0, background ? pauseMagic : resumeMagic);
            message.setBigInt64(4, ++peer.generation, true);
            peer.socket.send(message.buffer);
        }
    }

    function sendQuality(peer = connection) {
        if (!peer?.qualityEnabled || peer.socket.readyState !== WebSocket.OPEN) return;
        const message = new DataView(new ArrayBuffer(5));
        message.setUint32(0, qualityMagic);
        message.setUint8(4, quality);
        peer.socket.send(message.buffer);
    }

    function qualityChanged(event) {
        const selected = Number(event.currentTarget.value);
        if (!Number.isInteger(selected) || selected < 0 || selected > 3) return;
        quality = selected;
        for (const selector of qualitySelectors) selector.value = String(quality);
        sendQuality();
    }

    function retire(peer) {
        if (peer !== connection) return;
        connection = undefined;
        clearTimeout(peer.handshake);
        peer.socket.onopen = peer.socket.onmessage = peer.socket.onclose = peer.socket.onerror = null;
        if (peer.socket.readyState < WebSocket.CLOSING) peer.socket.close();
        for (const selector of qualitySelectors) selector.hidden = true;
        clearFrame();
    }

    function scheduleReconnect() {
        if (disposed || pageAway) return;
        reconnectUntil ??= performance.now() + recoveryBudgetMs;
        const remaining = Math.min(lifetime, reconnectUntil) - performance.now();
        if (remaining <= 0) {
            report('unavailable');
            return;
        }
        report('reconnecting');
        clearTimeout(retryTimer);
        const delay = Math.min(remaining, 250 * 2 ** Math.min(attempt++, 4));
        retryTimer = setTimeout(connect, delay);
    }

    async function connect() {
        if (disposed || pageAway || connection || fetchingTicket) return;
        if (performance.now() >= Math.min(lifetime, reconnectUntil ?? lifetime)) {
            report('unavailable');
            return;
        }

        fetchingTicket = true;
        let ticket;
        try {
            ticket = await owner.invokeMethodAsync('GetViewerTicketAsync');
        } catch {
            // A new ticket can be requested when the original circuit returns.
        } finally {
            fetchingTicket = false;
        }
        if (disposed || pageAway) return;
        if (!ticket) {
            scheduleReconnect();
            return;
        }
        if (performance.now() >= Math.min(lifetime, reconnectUntil ?? lifetime)) {
            report('unavailable');
            return;
        }

        const socket = new WebSocket(url);
        const peer = {
            socket, route: 0n, sequence: 0n, generation: 0n, canRender: true, confirmed: false,
            handshake: setTimeout(() => lost(peer), 10_000)
        };
        connection = peer;
        socket.binaryType = 'arraybuffer';
        socket.onopen = () => {
            const grant = Uint8Array.from(atob(ticket.replace(/-/g, '+').replace(/_/g, '/')), char => char.charCodeAt(0));
            ticket = '';
            socket.send(grant);
            grant.fill(0);
            syncVisibility(peer);
        };
        socket.onclose = socket.onerror = () => lost(peer);
        socket.onmessage = event => receive(peer, event.data);
    }

    function lost(peer) {
        if (peer !== connection) return;
        retire(peer);
        scheduleReconnect();
    }

    function receive(peer, buffer) {
        if (peer !== connection) return;
        if (!(buffer instanceof ArrayBuffer) || buffer.byteLength < 4) {
            lost(peer);
            return;
        }

        const message = new DataView(buffer);
        const kind = message.getUint32(0);
        if (kind === attachedMagic && !peer.confirmed &&
            (buffer.byteLength === 4 || buffer.byteLength === 5 && message.getUint8(4) === 1)) {
            peer.confirmed = true;
            peer.qualityEnabled = buffer.byteLength === 5;
            for (const selector of qualitySelectors) selector.hidden = !peer.qualityEnabled;
            if (quality !== 0) sendQuality(peer);
            peer.attachedAt = performance.now();
            clearTimeout(peer.handshake);
            attempt = 0;
            const recovered = reconnectUntil !== undefined;
            reconnectUntil = undefined;
            report(peer.background ? 'paused' : recovered ? 'resuming' : 'connected');
            return;
        }

        if (kind === resumeMagic && buffer.byteLength === 12 && peer.confirmed) {
            if (message.getBigInt64(4, true) === peer.generation && !peer.background) peer.canRender = true;
            return;
        }
        if (kind === telemetryMagic && buffer.byteLength === 16 && peer.confirmed) {
            relayTiming = {
                ack: message.getUint32(4, true), capture: message.getUint32(8, true), abandoned: message.getUint32(12, true)
            };
            return;
        }

        if (!peer.confirmed || kind !== frameMagic || buffer.byteLength <= headerLength ||
            buffer.byteLength > headerLength + maximumJpegBytes) {
            lost(peer);
            return;
        }

        const width = message.getUint32(4, true);
        const height = message.getUint32(8, true);
        const sequence = message.getBigInt64(12, true);
        const route = message.getBigInt64(20, true);
        if (width === 0 || height === 0 || width > 1920 || height > 1920 || width * height > 1920 * 1080 ||
            sequence <= peer.sequence || route <= 0n || (peer.route !== 0n && peer.route !== route) ||
            message.getBigInt64(28, true) !== 1n) {
            lost(peer);
            return;
        }

        peer.route = route;
        peer.sequence = sequence;
        syncVisibility(peer);
        if (!peer.canRender || peer.background) return;
        receivedBytes += buffer.byteLength;
        const frame = {
            peer, buffer, width, height, sequence, route, challenge: message.getBigInt64(44, true), generation: peer.generation,
            displayGeneration: message.getBigInt64(28, true)
        };
        if (rendering) {
            if (queued) lost(peer);
            else queued = frame;
        } else {
            void draw(frame);
        }
    }

    function canDraw(frame) {
        return frame.peer === connection && frame.peer.canRender && frame.generation === frame.peer.generation &&
            !document.hidden && !frozen && !pageAway;
    }

    async function draw(frame) {
        rendering = true;
        let bitmap;
        try {
            if (!canDraw(frame)) return;
            const jpeg = new Uint8Array(frame.buffer, headerLength);
            bitmap = await createImageBitmap(new Blob([jpeg], { type: 'image/jpeg' }));
            if (!canDraw(frame)) return;
            if (bitmap.width !== frame.width || bitmap.height !== frame.height) {
                lost(frame.peer);
                return;
            }

            if (canvas.width !== frame.width) canvas.width = frame.width;
            if (canvas.height !== frame.height) canvas.height = frame.height;
            canvas.style.setProperty('--support-frame-width', `${frame.width}px`);
            canvas.style.setProperty('--support-frame-height', `${frame.height}px`);
            context.drawImage(bitmap, 0, 0);
            canvas.dataset.hasFrame = 'true';
            bitmap.close();
            bitmap = undefined;
            if (!await afterPaint() || !canDraw(frame) || frame.peer.socket.readyState !== WebSocket.OPEN) return;

            const ack = new DataView(new ArrayBuffer(28));
            ack.setUint32(0, ackMagic);
            ack.setBigInt64(4, frame.route, true);
            ack.setBigInt64(12, frame.sequence, true);
            ack.setBigInt64(20, frame.challenge, true);
            frame.peer.socket.send(ack.buffer);
            lastRender = performance.now();
            rendered = { sequence: frame.sequence, displayGeneration: frame.displayGeneration, at: lastRender };
            firstFrame ??= lastRender - frame.peer.attachedAt;
            renderedFrames++;
            report('connected');
            control?.rendered();
        } catch {
            lost(frame.peer);
        } finally {
            bitmap?.close();
            rendering = false;
            const next = queued;
            queued = undefined;
            if (next && canDraw(next)) void draw(next);
        }
    }

    function afterPaint() {
        return new Promise(resolve => {
            const frame = requestAnimationFrame(() => {
                second = requestAnimationFrame(() => {
                    paint = undefined;
                    resolve(true);
                });
            });
            let second;
            paint = {
                cancel() {
                    cancelAnimationFrame(frame);
                    if (second !== undefined) cancelAnimationFrame(second);
                    paint = undefined;
                    resolve(false);
                }
            };
        });
    }

    function visibilityChanged() {
        syncVisibility();
        if (!document.hidden && !connection && !pageAway) {
            clearTimeout(retryTimer);
            void connect();
        }
    }

    function pageHidden() {
        pageAway = true;
        clearTimeout(retryTimer);
        if (connection) retire(connection);
        reconnectUntil ??= performance.now() + recoveryBudgetMs;
    }

    function pageShown() {
        if (!pageAway) return;
        pageAway = false;
        report('reconnecting');
        void connect();
    }

    function pageFrozen() {
        frozen = true;
        syncVisibility();
    }

    function pageResumed() {
        frozen = false;
        visibilityChanged();
    }

    const immersiveEnter = viewer.querySelector('[data-immersive-enter]');
    const immersiveExit = viewer.querySelector('[data-immersive-exit]');

    function toggleFullscreen() {
        control?.pause();
        const wasExpanded = viewer.classList.contains('support-workspace-expanded');
        viewer.classList.remove('support-workspace-expanded');
        if (document.fullscreenElement !== viewer && wasExpanded) return;
        const operation = document.fullscreenElement === viewer
            ? document.exitFullscreen?.() : viewer.requestFullscreen?.();
        operation?.catch(() => {});
    }

    function exitImmersive() {
        control?.pause();
        viewer.classList.remove('support-immersive');
        immersiveEnter?.focus();
    }

    function enterImmersive() {
        control?.pause();
        viewer.classList.add('support-immersive');
        immersiveExit?.focus();
        if (document.fullscreenElement === viewer) return;
        viewer.classList.add('support-workspace-expanded');
        viewer.requestFullscreen?.().catch(() => {
            // Keep the expanded viewport when the browser blocks fullscreen.
        });
    }

    function fullscreenChanged() {
        control?.pause();
        if (document.fullscreenElement === viewer) {
            viewer.classList.remove('support-workspace-expanded');
        } else if (viewer.classList.contains('support-immersive')) {
            // Browser-level Escape can leave fullscreen before dispatching a key event.
            viewer.classList.add('support-workspace-expanded');
            exitImmersive();
        }
    }

    function immersiveKey(event) {
        if (event.key !== 'Escape' || !viewer.classList.contains('support-immersive')) return;
        event.preventDefault();
        event.stopPropagation();
        viewer.classList.add('support-workspace-expanded');
        exitImmersive();
    }

    const metricsTimer = setInterval(updateMetrics, 1000);
    viewers.set(canvas, () => {
        disposed = true;
        clearTimeout(retryTimer);
        clearInterval(metricsTimer);
        control?.dispose();
        if (connection) retire(connection);
        window.removeEventListener('pagehide', pageHidden);
        window.removeEventListener('pageshow', pageShown);
        document.removeEventListener('visibilitychange', visibilityChanged);
        document.removeEventListener('freeze', pageFrozen);
        document.removeEventListener('resume', pageResumed);
        fullscreen.removeEventListener('click', toggleFullscreen);
        immersiveEnter?.removeEventListener('click', enterImmersive);
        immersiveExit?.removeEventListener('click', exitImmersive);
        viewer.removeEventListener('keydown', immersiveKey, true);
        document.removeEventListener('fullscreenchange', fullscreenChanged);
        for (const selector of qualitySelectors) selector.removeEventListener('change', qualityChanged);
        viewer.classList.remove('support-immersive', 'support-workspace-expanded');
        if (document.fullscreenElement === viewer) document.exitFullscreen?.().catch(() => {});
        delete canvas.dataset.viewerState;
        viewers.delete(canvas);
    });

    window.addEventListener('pagehide', pageHidden);
    window.addEventListener('pageshow', pageShown);
    document.addEventListener('visibilitychange', visibilityChanged);
    document.addEventListener('freeze', pageFrozen);
    document.addEventListener('resume', pageResumed);
    fullscreen.addEventListener('click', toggleFullscreen);
    immersiveEnter?.addEventListener('click', enterImmersive);
    immersiveExit?.addEventListener('click', exitImmersive);
    viewer.addEventListener('keydown', immersiveKey, true);
    document.addEventListener('fullscreenchange', fullscreenChanged);
    for (const selector of qualitySelectors) selector.addEventListener('change', qualityChanged);
    report('connecting');
    void connect();
}

export function close(canvas) {
    viewers.get(canvas)?.();
}
