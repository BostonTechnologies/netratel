const frameSize = 657;
const header = 17;

export function bindVoice(viewer, { owner, controlPath, rdp }) {
    const panel = viewer.querySelector('[data-voice="enabled"]');
    if (!panel) return;
    const get = name => panel.querySelector('[data-voice-' + name + ']');
    const start = get('start'), mute = get('mute'), stop = get('stop');
    const input = get('input'), output = get('output'), level = get('level'), status = get('status');
    const devices = navigator.mediaDevices;
    if (!devices?.getUserMedia || !window.AudioContext || !window.AudioWorkletNode) {
        status.textContent = 'This browser needs secure microphone access and Web Audio.';
        return;
    }
    let enabled = false, current, disposed = false, request = 0;
    function command(call, action) {
        const socket = rdp();
        if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify([6, action, call.request]));
    }

    function finish(call, message) {
        if (!call || current !== call) return;
        current = null;
        clearTimeout(call.deadline);
        clearInterval(call.health);
        if (call.track) {
            call.track.onended = call.track.onmute = null;
            call.track.stop();
        }
        call.node?.disconnect();
        call.source?.disconnect();
        if (call.context) void call.context.close().catch(() => {});
        if (rdp && call.request) command(call, call.muted ? 2 : 0);
        call.socket?.close();
        start.hidden = false;
        start.disabled = !enabled;
        delete panel.dataset.live;
        stop.hidden = level.hidden = mute.hidden = true;
        input.disabled = true;
        if (output) output.disabled = true;
        level.value = 0;
        status.textContent = message;
        void choices();
    }

    async function choices(event) {
        // Permission-dependent lists may contain only a logical default.
        // If the hardware changes and a route isn't pinned, stop on doubt.
        if (event && current?.live && (!current.mic || current.mic === 'default' || (!rdp && !current.speaker))) {
            finish(current, 'Audio devices changed. Check your devices and start again.');
            return;
        }
        try {
            const list = await devices.enumerateDevices();
            if (disposed) return;
            if (current) {
                const { mic, speaker } = current;
                if ((mic && !list.some(d => d.deviceId === mic)) || (speaker && !list.some(d => d.deviceId === speaker))) {
                    finish(current, 'Audio device disconnected. Choose a device and start again.');
                }
                return;
            }
            for (const [selector, kind, label] of [[input, 'audioinput', 'Microphone'], [output, 'audiooutput', 'Speakers']]) {
                if (!selector) continue;
                const previous = selector.value;
                const options = list.filter(d => d.kind === kind && d.deviceId && !['default', 'communications'].includes(d.deviceId));
                selector.hidden = !options.length || (selector === output && !AudioContext.prototype.setSinkId);
                selector.disabled = false;
                selector.replaceChildren(...options.map((d, i) => new Option(d.label || label + ' ' + (i + 1), d.deviceId)));
                if (options.some(d => d.deviceId === previous)) selector.value = previous;
            }
        } catch { /* The browser may hide labels until a permission grant. */ }
    }

    function transmit(call, { samples, at }) {
        call.node.port.postMessage(1);
        if (current !== call || !call.live || call.context.currentTime - at > 0.1) return;
        const packet = new Uint8Array(frameSize);
        const headerView = new DataView(packet.buffer);
        packet[0] = call.muted ? 1 : 0;
        headerView.setBigInt64(1, ++call.sequence, true);
        headerView.setBigInt64(9, BigInt(Date.now()), true);
        let peak = 0;
        if (!call.muted) {
            packet.set(new Uint8Array(samples.buffer), header);
            for (const sample of samples) peak = Math.max(peak, Math.abs(sample) / 32768);
        }
        level.value = peak;
        if (rdp) {
            const socket = rdp();
            if (!call.credit || socket?.readyState !== WebSocket.OPEN || socket.bufferedAmount >= frameSize * 3) return;
            const chunk = new Uint8Array(20 + frameSize);
            chunk.set([78, 82, 77, 49]); // NRM1
            chunk.set(call.generation, 4);
            chunk.set(packet, 20);
            socket.send(chunk);
            call.credit--;
            return;
        }
        if (call.socket.readyState === WebSocket.OPEN && call.socket.bufferedAmount < frameSize * 3)
            call.socket.send(packet);
    }

    function play(call, packet) {
        const data = new DataView(packet.buffer);
        const sequence = data.getBigInt64(1, true);
        if (sequence <= call.received || Math.abs(Date.now() - Number(data.getBigInt64(9, true))) > 250) return;
        call.received = sequence;
        const ctx = call.context;
        if (call.next > ctx.currentTime + 0.08) return;
        if (call.next < ctx.currentTime) call.next = ctx.currentTime + 0.04;
        const audio = ctx.createBuffer(1, 320, 16000);
        const samples = audio.getChannelData(0);
        for (let i = 0; i < samples.length; i++) samples[i] = data.getInt16(header + 2 * i, true) / 32768;
        const node = ctx.createBufferSource();
        node.buffer = audio;
        node.connect(ctx.destination);
        node.start(call.next);
        call.next += 0.02;
    }

    async function capture(call) {
        status.textContent = 'Allow microphone access in this browser.';
        const media = await devices.getUserMedia({ audio: {
            deviceId: call.mic ? { exact: call.mic } : undefined,
            echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1
        } });
        if (current !== call) { media.getTracks().forEach(t => t.stop()); return; }
        const track = call.track = media.getAudioTracks()[0];
        const id = track.getSettings().deviceId;
        if (call.mic && id && id !== call.mic) throw new Error();
        call.mic = id;
        if (!call.mic || call.mic === 'default') call.initialLabel = track.label;
        track.onended = track.onmute = () => finish(call, 'Microphone lost. Choose a device and start again.');
        const ctx = call.context;
        call.source = ctx.createMediaStreamSource(media);
        const node = call.node = new AudioWorkletNode(ctx, 'support-microphone', { channelCount: 1, channelCountMode: 'explicit' });
        node.onprocessorerror = () => finish(call, 'Audio processing failed.');
        node.port.onmessage = event => transmit(call, event.data);
        call.source.connect(node).connect(ctx.destination);
        status.textContent = 'Microphone on · starting voice';
        call.health = setInterval(() => {
            if (rdp && call.live && performance.now() - call.lastAck > 2000)
                return finish(call, 'Recording channel interrupted. Start again.');
            if (ctx.state !== 'running' || track.readyState !== 'live' || track.muted ||
                (call.mic && track.getSettings().deviceId !== call.mic) ||
                (call.initialLabel && track.label !== call.initialLabel) ||
                (call.speaker && ctx.sinkId !== call.speaker)) finish(call, 'Audio device or playback unavailable.');
        }, 500);
    }

    function live(call) {
        clearTimeout(call.deadline);
        call.live = true;
        panel.dataset.live = 'true';
        mute.hidden = level.hidden = false;
        mute.textContent = 'Mute';
        status.textContent = (rdp ? 'Redirected · capturing ' : 'Voice live · ') + (call.track.label || 'Microphone on');
    }

    async function receive(call, data) {
        if (current !== call) return;
        const packet = new Uint8Array(data);
        if (packet.length === 1 && packet[0] === 3) return finish(call, 'Voice invitation declined.');
        if (packet.length === 1 && packet[0] === 2 && !call.accepted) {
            call.accepted = true;
            clearTimeout(call.deadline);
            call.deadline = setTimeout(() => finish(call, 'Voice setup expired.'), 30000);
            await capture(call);
            if (current === call) call.socket.send(Uint8Array.of(4));
        } else if (packet.length === 1 && packet[0] === 5 && call.track && !call.live) {
            live(call);
        } else if (call.live && packet.length === frameSize) play(call, packet);
        else finish(call, 'Incompatible voice stream.');
    }

    async function provider([state, id, generation]) {
        const call = current;
        if (state === 'mic_unavailable' && !id) {
            enabled = false;
            start.disabled = true;
            status.textContent = 'Recording redirection unavailable. Check Windows policy and gateway support.';
            return;
        }
        if (state === 'mic_redirected') {
            status.textContent = 'Redirection requested · microphone off. Open a recording app in Windows.';
            return;
        }
        if (!call || Number(id) !== call.request) return;
        if (state === 'mic_unavailable') return finish(call, 'Remote app closed or redirection unavailable.');
        if (state === 'mic_ack') {
            call.lastAck = performance.now();
            call.credit = Math.min(6, call.credit + 1);
            return;
        }
        if (state !== 'mic_ready' || call.generation || !/^[0-9a-f]{32}$/.test(generation)) return;
        call.generation = Uint8Array.from(generation.match(/../g), s => Number.parseInt(s, 16));
        call.credit = 6;
        try {
            await capture(call);
            if (current !== call) return;
            call.lastAck = performance.now();
            live(call);
        } catch { finish(call, 'Microphone permission denied or device unavailable.'); }
    }

    async function begin() {
        if (current || !enabled || disposed) return;
        const call = current = { sequence: 0n, received: 0n, next: 0, mic: input.value,
            speaker: output && !output.hidden ? output.value : '' };
        input.disabled = start.hidden = true;
        if (output) output.disabled = true;
        stop.hidden = false;
        status.textContent = 'Preparing audio…';
        call.deadline = setTimeout(() => finish(call, 'Voice invitation expired.'), 30000);
        try {
            const ctx = call.context = new AudioContext({ latencyHint: 'interactive' });
            await ctx.resume();
            if (call.speaker) await ctx.setSinkId(call.speaker);
            await ctx.audioWorklet.addModule(new URL('./desktop-audio-worklet.js', import.meta.url));
            if (current !== call) return;
            if (rdp) {
                clearTimeout(call.deadline);
                call.deadline = setTimeout(() => finish(call, 'Recording device unavailable. Check policy and open a recording app in Windows.'), 25000);
                call.request = ++request;
                command(call, 1);
                status.textContent = 'Waiting for Windows recording input · open the remote app now';
                return;
            }
            const url = new URL(controlPath, document.baseURI);
            if (url.origin !== location.origin || url.protocol !== 'https:') throw new Error();
            url.protocol = 'wss:';
            url.searchParams.set('voice', '1');
            let grant = await owner.invokeMethodAsync('GetVoiceTicketAsync');
            if (current !== call) return;
            if (!grant) return finish(call, 'Voice unavailable. Check the live screen and access permissions.');
            const socket = call.socket = new WebSocket(url);
            socket.binaryType = 'arraybuffer';
            socket.onopen = () => {
                if (current !== call) return;
                socket.send(Uint8Array.from(atob(grant.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0)));
                grant = '';
                status.textContent = 'Waiting for Windows approval · up to 30 seconds';
            };
            socket.onmessage = event => receive(call, event.data).catch(() => finish(call, 'Microphone permission denied or device unavailable.'));
            socket.onerror = socket.onclose = () => finish(call, call.live ? 'Voice ended.' : 'Voice unavailable or invitation expired.');
        } catch { finish(call, 'Voice unavailable. Check playback, device access and the connection.'); }
    }

    start.onclick = begin;
    stop.onclick = () => finish(current, rdp ? 'Microphone stopped.' : 'Voice ended.');
    mute.onclick = () => {
        if (!current?.live) return;
        current.muted = !current.muted;
        if (rdp) return finish(current, 'Microphone muted. Start again to resume.');
        current.track.enabled = !current.muted;
        mute.textContent = current.muted ? 'Unmute' : 'Mute';
        status.textContent = current.muted ? 'Microphone muted' : 'Voice live · microphone on';
    };
    devices.addEventListener('devicechange', choices);
    void choices();
    return {
        provider,
        available(value) {
            enabled = value;
            if (!value) finish(current, 'Voice ended. A new connection needs fresh approval.');
            start.disabled = !value;
        },
        dispose() {
            disposed = true;
            enabled = false;
            finish(current, 'Voice ended.');
            devices.removeEventListener('devicechange', choices);
            start.onclick = stop.onclick = mute.onclick = null;
        }
    };
}
