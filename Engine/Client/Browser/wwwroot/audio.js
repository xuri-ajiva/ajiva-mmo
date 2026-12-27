// The page's side of the audio. The mixer (Engine/Native/audio/ajiva_mixer.cpp as WebAssembly) runs twice on the same shared
// memory: here to take sounds and commands, and on the browser's audio thread (audio-worklet.js) to mix. That thread
// runs no .NET, so garbage collections don't interrupt the sound.
//
// The names and signatures must match AudioInterop in BrowserAudioBackend.cs.

const PAGE_BYTES = 65536;
// As in Browser.csproj.
const MAX_PAGES = 4096;
const WORKLET_STACK_BYTES = 65536;
const STATS_BYTES = 12;

let module, memory, exports;
let mixerAddress, commandAddress, statsAddress;
// Memory is only handed out, as the mixer keeps all sounds.
let freeAddress;
let context, node;

function allocate(bytes) {
    const address = (freeAddress + 15) & ~15;
    freeAddress = address + bytes;
    const missing = freeAddress - memory.buffer.byteLength;
    if (missing > 0) memory.grow(Math.ceil(missing / PAGE_BYTES));
    return address;
}

export async function load() {
    if (!crossOriginIsolated) {
        console.warn('No sound: the page needs the headers Cross-Origin-Opener-Policy: same-origin and Cross-Origin-Embedder-Policy: require-corp.');
        return;
    }

    try {
        module = await WebAssembly.compileStreaming(fetch('./ajiva_mixer.wasm'));
        memory = new WebAssembly.Memory({ initial: 32, maximum: MAX_PAGES, shared: true });
        exports = (await WebAssembly.instantiate(module, { env: { memory } })).exports;
        freeAddress = exports.__heap_base.value;
    } catch (error) {
        console.error('No sound: the mixer could not be loaded.', error);
    }
}

export const isSupported = () => exports !== undefined;

export function start(maxVoices, commandBytes) {
    mixerAddress = exports.ajiva_mixer_init(allocate(exports.ajiva_mixer_bytes()), maxVoices);
    commandAddress = allocate(commandBytes);
    statsAddress = allocate(STATS_BYTES);
    // The least there is. 'interactive' and any other small number give periods of 10 ms on Windows.
    context = new AudioContext({ latencyHint: 0 });
    connect().catch(error => console.error('No sound:', error));

    // Browsers only let a page play after the user did something with it, and may stop it again.
    for (const type of ['pointerdown', 'keydown'])
        window.addEventListener(type, () => { if (context.state !== 'running') context.resume(); }, { capture: true });
}

async function connect() {
    await context.audioWorklet.addModule('./audio-worklet.js');
    // A render quantum has 128 frames, but may get other sizes.
    const maxFrames = 4096;
    node = new AudioWorkletNode(context, 'ajiva-mixer', {
        numberOfInputs: 0,
        outputChannelCount: [2],
        processorOptions: {
            module, memory, mixerAddress, maxFrames,
            stackTop: allocate(WORKLET_STACK_BYTES) + WORKLET_STACK_BYTES,
            stereoAddress: allocate(maxFrames * 2 * 4),
        },
    });
    node.onprocessorerror = () => {
        console.error('The sound has stopped: the audio worklet failed.');
        node = undefined;
    };
    node.connect(context.destination);
}

export const isRunning = () => node !== undefined && context.state === 'running';

/** @param samples left, right and mono one after the other, or only one channel for all three. */
export function addSound(index, samples, frames, sampleRate, near, far) {
    const address = allocate(samples.byteLength);
    samples.copyTo(new Uint8Array(memory.buffer, address, samples.byteLength));
    const channelBytes = frames * 4;
    const isMono = samples.byteLength === channelBytes;
    return exports.ajiva_mixer_set_sound(mixerAddress, index, address, isMono ? address : address + channelBytes,
        isMono ? address : address + 2 * channelBytes, frames, sampleRate, near, far) !== 0;
}

export function submit(command, keepFree) {
    command.copyTo(new Uint8Array(memory.buffer, commandAddress, command.byteLength));
    return exports.ajiva_mixer_submit(mixerAddress, commandAddress, keepFree) !== 0;
}

/** Sample rate, frames per period, latency in ms, underruns or -1 if unknown, heard, tracked and dropped sounds. */
export function getStats() {
    exports.ajiva_mixer_get_stats(mixerAddress, statsAddress);
    const [heard, tracked, dropped] = new Uint32Array(memory.buffer, statsAddress, 3);
    const latency = (context.baseLatency + (context.outputLatency || 0)) * 1000;
    const underruns = context.playbackStats?.underrunEvents ?? -1;
    return [context.sampleRate, context.baseLatency * context.sampleRate, latency, underruns, heard, tracked, dropped];
}
