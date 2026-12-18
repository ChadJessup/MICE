// Plays the emulator's samples from a ring buffer. The main thread posts each frame's samples; this reports back how
// many are queued so the main thread can keep the queue near its target. On underrun it holds the last sample (no click).

class MiceAudioProcessor extends AudioWorkletProcessor {
    constructor() {
        super();
        this.buffer = new Float32Array(32768);
        this.read = 0;
        this.write = 0;
        this.count = 0;
        this.last = 0;
        this.port.onmessage = e => this.push(e.data);
    }

    push(samples) {
        for (let i = 0; i < samples.length; i++) {
            if (this.count === this.buffer.length) {
                // Full: drop the oldest.
                this.read = (this.read + 1) % this.buffer.length;
                this.count--;
            }

            this.buffer[this.write] = samples[i];
            this.write = (this.write + 1) % this.buffer.length;
            this.count++;
        }
    }

    process(inputs, outputs) {
        const output = outputs[0][0];
        for (let i = 0; i < output.length; i++) {
            if (this.count > 0) {
                this.last = this.buffer[this.read];
                this.read = (this.read + 1) % this.buffer.length;
                this.count--;
            }

            output[i] = this.last;
        }

        this.port.postMessage(this.count);
        return true;
    }
}

registerProcessor("mice-audio", MiceAudioProcessor);
