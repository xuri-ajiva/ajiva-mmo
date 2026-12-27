// The audio thread's side of audio.js. `process` makes no objects, so it causes no garbage collections of its own.
registerProcessor('ajiva-mixer', class extends AudioWorkletProcessor {
    constructor({ processorOptions: options }) {
        super();
        const { exports } = new WebAssembly.Instance(options.module, { env: { memory: options.memory } });
        // Both instances would otherwise use the same stack.
        exports.__stack_pointer.value = options.stackTop;
        this.mix = exports.ajiva_mixer_mix;
        this.mixerAddress = options.mixerAddress;
        this.stereoAddress = options.stereoAddress;
        this.stereo = new Float32Array(options.memory.buffer, options.stereoAddress, options.maxFrames * 2);
    }

    process(inputs, outputs) {
        const left = outputs[0][0], right = outputs[0][1], stereo = this.stereo;
        this.mix(this.mixerAddress, this.stereoAddress, left.length, sampleRate);
        for (let i = 0; i < left.length; i++) {
            left[i] = stereo[2 * i];
            right[i] = stereo[2 * i + 1];
        }

        return true;
    }
});
