// Produce one 20 ms mono frame, even on a 44.1/48 kHz device. The main
// thread returns credit after sending or dropping it. Never queue old speech.
class SupportMicrophone extends AudioWorkletProcessor {
    constructor() {
        super();
        this.credit = 3;
        this.port.onmessage = () => { this.credit = Math.min(3, this.credit + 1); };
        this.frame = new Int16Array(320);
        this.index = this.phase = this.sum = this.count = 0;
    }

    process(inputs) {
        const input = inputs[0][0];
        if (!input) return true;
        for (const sample of input) {
            this.sum += sample;
            this.count++;
            this.phase += 16000;
            if (this.phase < sampleRate) continue;
            this.phase -= sampleRate;
            this.frame[this.index++] = Math.max(-32768, Math.min(32767, this.sum * 32768 / this.count));
            this.count = this.sum = 0;
            if (this.index !== 320) continue;
            if (this.credit > 0) {
                this.credit--;
                this.port.postMessage({ samples: this.frame, at: currentTime }, [this.frame.buffer]);
                this.frame = new Int16Array(320);
            }
            this.index = 0;
        }
        return true; // No monitor output.
    }
}

registerProcessor("support-microphone", SupportMicrophone);
