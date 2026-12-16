import { dotnet } from './_framework/dotnet.js';

const status = document.getElementById('status');
const hud = document.getElementById('hud');
const gatewayInput = document.getElementById('gateway-url');
const connectBtn = document.getElementById('connect-btn');
const disconnectBtn = document.getElementById('disconnect-btn');
const hudDetail = document.getElementById('hud-detail');
const hudMetrics = document.getElementById('hud-metrics');

if (!navigator.gpu) {
    status.textContent = 'This browser has no WebGPU (navigator.gpu is missing).';
    throw new Error('WebGPU unavailable');
}

const params = new URLSearchParams(window.location.search);
const defaultGateway = params.get('gateway') || 'ws://localhost:5280/ws/gateway';
gatewayInput.value = defaultGateway;

// Input is accumulated here and drained once per frame by OrbitCamera through the take* imports.
const input = { dragX: 0, dragY: 0, wheel: 0, connectUrl: null, disconnect: false };
const keys = new Set();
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

window.addEventListener('keydown', event => {
    if (document.activeElement === gatewayInput) return;
    keys.add(event.code);
});
window.addEventListener('keyup', event => keys.delete(event.code));
window.addEventListener('blur', () => keys.clear());

connectBtn.addEventListener('click', () => {
    input.connectUrl = gatewayInput.value.trim();
});
disconnectBtn.addEventListener('click', () => {
    input.disconnect = true;
});

function take(key) {
    const value = input[key];
    input[key] = 0;
    return value;
}

function axis(posA, posB, negA, negB) {
    const pos = (keys.has(posA) || (posB && keys.has(posB))) ? 1 : 0;
    const neg = (keys.has(negA) || (negB && keys.has(negB))) ? 1 : 0;
    return pos - neg;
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
    getMoveForward: () => axis('KeyW', 'ArrowUp', 'KeyS', 'ArrowDown'),
    getMoveRight: () => axis('KeyD', 'ArrowRight', 'KeyA', 'ArrowLeft'),
    getMoveUp: () => axis('KeyE', 'Space', 'KeyQ', 'ShiftLeft'),
    getInitialGatewayUrl: () => defaultGateway,
    takeConnectRequest: () => {
        const value = input.connectUrl;
        input.connectUrl = null;
        return value;
    },
    takeDisconnectRequest: () => {
        const value = input.disconnect;
        input.disconnect = false;
        return value;
    },
    setConnectionHud: (gatewayState, connectedServers, totalServers, entityCount, rttMs, detail) => {
        hudDetail.textContent = detail;
        hudMetrics.textContent =
            `GW: ${gatewayState} | Servers: ${connectedServers}/${totalServers} | Entities: ${entityCount} | RTT: ${rttMs.toFixed(1)} ms | Drag / Wheel / WASD+QE`;
    },
});

status.remove();
hud.hidden = false;
await runMain();
