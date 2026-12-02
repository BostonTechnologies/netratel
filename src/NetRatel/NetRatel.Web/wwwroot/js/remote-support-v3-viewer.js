const viewers = new WeakMap();
const headerLength = 52;
const maximumJpegBytes = 4 * 1024 * 1024;
const frameMagic = 0x4e525333; // NRS3
const ackMagic = 0x4e524133; // NRA3

export function open(canvas, fullscreen, relativePath, ticket, owner) {
    close(canvas);
    const url = new URL(relativePath, document.baseURI);
    if (url.origin !== location.origin || url.protocol !== 'https:') {
        throw new Error('Remote Support requires its same HTTPS origin.');
    }
    url.protocol = 'wss:';
    const socket = new WebSocket(url);
    socket.binaryType = 'arraybuffer';
    const context = canvas.getContext('2d', { alpha: false });
    let route = 0n;
    let sequence = 0n;
    let busy = false;
    let opened = false;
    let disposed = false;

    const visibility = () => {
        if (document.hidden) dispose('viewer_hidden');
    };
    const leaving = () => dispose();
    const toggleFullscreen = () => {
        const operation = document.fullscreenElement === canvas
            ? document.exitFullscreen?.() : canvas.requestFullscreen?.();
        operation?.catch(() => {
            // Windowed viewing is still available if the browser denies fullscreen.
        });
    };

    function dispose(reason) {
        if (disposed) return;
        disposed = true;
        ticket = '';
        viewers.delete(canvas);
        window.removeEventListener('pagehide', leaving);
        document.removeEventListener('visibilitychange', visibility);
        fullscreen.removeEventListener('click', toggleFullscreen);
        if (document.fullscreenElement === canvas) document.exitFullscreen?.().catch(() => {});
        socket.onopen = socket.onmessage = socket.onerror = socket.onclose = null;
        if (socket.readyState < WebSocket.CLOSING) socket.close();
        delete canvas.dataset.hasFrame;
        canvas.width = canvas.height = 1;
        if (reason) owner.invokeMethodAsync('ViewerClosedAsync', reason).catch(() => {});
    }

    viewers.set(canvas, dispose);
    window.addEventListener('pagehide', leaving, { once: true });
    document.addEventListener('visibilitychange', visibility);
    fullscreen.addEventListener('click', toggleFullscreen);
    socket.onopen = () => {
        if (document.hidden) {
            dispose('viewer_hidden');
            return;
        }
        const grant = Uint8Array.from(atob(ticket.replace(/-/g, '+').replace(/_/g, '/')), char => char.charCodeAt(0));
        ticket = '';
        socket.send(grant);
        grant.fill(0);
        opened = true;
        owner.invokeMethodAsync('ViewerOpenedAsync').catch(() => dispose());
    };
    const disconnected = () => dispose(opened ? 'viewer_disconnected' : 'viewer_handshake_failed');
    socket.onerror = disconnected;
    socket.onclose = disconnected;
    socket.onmessage = async event => {
        if (busy || disposed || !(event.data instanceof ArrayBuffer) ||
            event.data.byteLength <= headerLength || event.data.byteLength > headerLength + maximumJpegBytes) {
            dispose('viewer_protocol_error');
            return;
        }

        busy = true;
        let bitmap;
        try {
            const header = new DataView(event.data, 0, headerLength);
            const width = header.getUint32(4, true);
            const height = header.getUint32(8, true);
            const next = header.getBigInt64(12, true);
            const epoch = header.getBigInt64(20, true);
            const display = header.getBigInt64(28, true);
            const challenge = header.getBigInt64(44, true);
            if (header.getUint32(0) !== frameMagic || width === 0 || height === 0 ||
                width > 1920 || height > 1920 || width * height > 1920 * 1080 ||
                next !== sequence + 1n || epoch <= 0n || (route !== 0n && epoch !== route) || display !== 1n) {
                dispose('viewer_protocol_error');
                return;
            }

            bitmap = await createImageBitmap(new Blob([new Uint8Array(event.data, headerLength)], { type: 'image/jpeg' }));
            if (disposed) return;
            if (bitmap.width !== width || bitmap.height !== height) {
                dispose('viewer_protocol_error');
                return;
            }
            if (canvas.width !== width) canvas.width = width;
            if (canvas.height !== height) canvas.height = height;
            context.drawImage(bitmap, 0, 0);
            canvas.dataset.hasFrame = 'true';
            bitmap.close();
            bitmap = null;
            // Yield a paint opportunity before acknowledging this exact snapshot.
            await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
            if (disposed || socket.readyState !== WebSocket.OPEN) return;
            route = epoch;
            sequence = next;
            const ack = new DataView(new ArrayBuffer(28));
            ack.setUint32(0, ackMagic);
            ack.setBigInt64(4, epoch, true);
            ack.setBigInt64(12, next, true);
            ack.setBigInt64(20, challenge, true);
            socket.send(ack.buffer);
        } catch {
            dispose('viewer_decode_failed');
        } finally {
            bitmap?.close();
            busy = false;
        }
    };
}

export function close(canvas) {
    viewers.get(canvas)?.();
}
