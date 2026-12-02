import { dotnet } from './_framework/dotnet.js';

const status = document.getElementById('status');

if (!navigator.gpu) {
    status.textContent = 'This browser has no WebGPU (navigator.gpu is missing).';
    throw new Error('WebGPU unavailable');
}

// Input is accumulated here and drained once per frame by OrbitCamera through the take* imports.
const input = { dragX: 0, dragY: 0, wheel: 0 };
const canvas = document.getElementById('canvas');
canvas.addEventListener('pointerdown', event => canvas.setPointerCapture(event.pointerId));
canvas.addEventListener('pointermove', event => {
    if (!canvas.hasPointerCapture(event.pointerId)) return;
    input.dragX += event.movementX;
    input.dragY += event.movementY;
});
canvas.addEventListener('wheel', event => {
    event.preventDefault();
    input.wheel += event.deltaY;
}, { passive: false });

function take(key) {
    const value = input[key];
    input[key] = 0;
    return value;
}

const { setModuleImports, runMain } = await dotnet
    .withApplicationArgumentsFromQuery()
    .create();

// The names and signatures must match PageInterop in Program.cs.
setModuleImports('main.js', {
    getCanvas: selector => document.querySelector(selector),
    pixelWidth: canvas => Math.max(1, Math.round(canvas.clientWidth * window.devicePixelRatio)),
    pixelHeight: canvas => Math.max(1, Math.round(canvas.clientHeight * window.devicePixelRatio)),
    nextAnimationFrame: () => new Promise(resolve => requestAnimationFrame(resolve)),
    takePointerDeltaX: () => take('dragX'),
    takePointerDeltaY: () => take('dragY'),
    takeWheelDelta: () => take('wheel'),
});

status.remove();
await runMain();
