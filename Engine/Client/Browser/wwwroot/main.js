import { dotnet } from './_framework/dotnet.js';
import * as audio from './audio.js';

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
const defaultAssets = params.get('assets') || defaultGateway.replace(/\/ws\/gateway\/?$/i, '/ws/assets');
gatewayInput.value = defaultGateway;

// Values must match AjivaMouseEventType / AjivaMouseButton / AjivaKeyboardEventType / AjivaKey in Engine/Client/Renderer/ClientCommon/EventSystem.cs.
const MOUSE_EVENT = { DoubleClick: 0, ButtonUp: 1, ButtonDown: 2, Move: 3, Scroll: 4 };
const KEY_EVENT = { KeyDown: 0, KeyUp: 1 };

function mapMouseButton(domButton) {
    switch (domButton) {
        case 0: return 0; // Left
        case 1: return 2; // Middle
        case 2: return 1; // Right
        case 3: return 3; // Button4
        case 4: return 4; // Button5
        default: return 0;
    }
}

const KEY_CODES = {
    KeyA: 1, KeyB: 2, KeyC: 3, KeyD: 4, KeyE: 5, KeyF: 6, KeyG: 7, KeyH: 8, KeyI: 9, KeyJ: 10,
    KeyK: 11, KeyL: 12, KeyM: 13, KeyN: 14, KeyO: 15, KeyP: 16, KeyQ: 17, KeyR: 18, KeyS: 19, KeyT: 20,
    KeyU: 21, KeyV: 22, KeyW: 23, KeyX: 24, KeyY: 25, KeyZ: 26,
    Digit1: 30, Digit2: 31, Digit3: 32, Digit4: 33, Digit5: 34, Digit6: 35, Digit7: 36, Digit8: 37, Digit9: 38, Digit0: 39,
    Enter: 40, Escape: 41, Backspace: 42, Tab: 43, Space: 44,
    Minus: 50, Equal: 51, BracketLeft: 52, BracketRight: 53, Backslash: 54, Semicolon: 55, Quote: 56, Backquote: 57,
    Comma: 58, Period: 59, Slash: 60,
    CapsLock: 70, NumLock: 71, ScrollLock: 72,
    F1: 80, F2: 81, F3: 82, F4: 83, F5: 84, F6: 85, F7: 86, F8: 87, F9: 88, F10: 89, F11: 90, F12: 91,
    PrintScreen: 100, Pause: 101, Insert: 102, Home: 103, PageUp: 104, Delete: 105, End: 106, PageDown: 107,
    ArrowRight: 108, ArrowLeft: 109, ArrowDown: 110, ArrowUp: 111,
    Numpad1: 120, Numpad2: 121, Numpad3: 122, Numpad4: 123, Numpad5: 124, Numpad6: 125, Numpad7: 126, Numpad8: 127,
    Numpad9: 128, Numpad0: 129,
    NumpadDivide: 130, NumpadMultiply: 131, NumpadSubtract: 132, NumpadAdd: 133, NumpadEnter: 134, NumpadDecimal: 135,
    ControlLeft: 150, ShiftLeft: 151, AltLeft: 152, MetaLeft: 153,
    ControlRight: 154, ShiftRight: 155, AltRight: 156, MetaRight: 157,
};

function readModifiers(event) {
    let mod = 0;
    if (event.shiftKey) mod |= (1 << 0);
    if (event.ctrlKey) mod |= (1 << 2);
    if (event.altKey) mod |= (1 << 4);
    if (event.metaKey) mod |= (1 << 6);
    if (event.getModifierState?.('NumLock')) mod |= (1 << 8);
    if (event.getModifierState?.('CapsLock')) mod |= (1 << 9);
    return mod;
}

// Flat event queues drained once per frame by BrowserInputBridge into LayerStack.
let mouseQueue = [];
let keyQueue = [];
const heldKeys = new Set();
const heldButtons = new Set();
const hudCommands = { connectUrl: null, disconnect: false };

const canvas = document.getElementById('canvas');
canvas.addEventListener('contextmenu', event => event.preventDefault());

canvas.addEventListener('pointerdown', event => {
    try { canvas.setPointerCapture(event.pointerId); } catch {}
    const button = mapMouseButton(event.button);
    heldButtons.add(button);
    mouseQueue.push(MOUSE_EVENT.ButtonDown, button, event.clientX, event.clientY, 0, 0);
});

canvas.addEventListener('pointerup', event => {
    const button = mapMouseButton(event.button);
    heldButtons.delete(button);
    mouseQueue.push(MOUSE_EVENT.ButtonUp, button, event.clientX, event.clientY, 0, 0);
});

canvas.addEventListener('pointercancel', event => {
    const button = mapMouseButton(event.button);
    heldButtons.delete(button);
    mouseQueue.push(MOUSE_EVENT.ButtonUp, button, event.clientX, event.clientY, 0, 0);
});

canvas.addEventListener('pointermove', event => {
    mouseQueue.push(MOUSE_EVENT.Move, 0, event.clientX, event.clientY, event.movementX, event.movementY);
});

canvas.addEventListener('wheel', event => {
    event.preventDefault();
    mouseQueue.push(MOUSE_EVENT.Scroll, 0, event.clientX, event.clientY, event.deltaX, -event.deltaY);
}, { passive: false });

window.addEventListener('keydown', event => {
    if (document.activeElement === gatewayInput || event.repeat) return;
    const key = KEY_CODES[event.code];
    if (!key) return;
    heldKeys.add(key);
    keyQueue.push(key, readModifiers(event), KEY_EVENT.KeyDown);
});

window.addEventListener('keyup', event => {
    const key = KEY_CODES[event.code];
    if (!key) return;
    heldKeys.delete(key);
    keyQueue.push(key, readModifiers(event), KEY_EVENT.KeyUp);
});

window.addEventListener('blur', () => {
    for (const key of heldKeys)
        keyQueue.push(key, 0, KEY_EVENT.KeyUp);
    heldKeys.clear();
    for (const button of heldButtons)
        mouseQueue.push(MOUSE_EVENT.ButtonUp, button, 0, 0, 0, 0);
    heldButtons.clear();
});

connectBtn.addEventListener('click', () => {
    hudCommands.connectUrl = gatewayInput.value.trim();
});
disconnectBtn.addEventListener('click', () => {
    hudCommands.disconnect = true;
});

// A Debug build asks for .NET debugging, which makes the interpreter about ten times slower. ?debug turns it on.
const { setModuleImports, runMain } = await dotnet
    .withDebugging(params.has('debug') ? -1 : 0)
    .withApplicationArgumentsFromQuery()
    .create();

// The names and signatures must match PageInterop in Program.cs.
setModuleImports('main.js', {
    getCanvas: selector => document.querySelector(selector),
    pixelWidth: canvas => Math.max(1, Math.round(canvas.clientWidth * window.devicePixelRatio)),
    pixelHeight: canvas => Math.max(1, Math.round(canvas.clientHeight * window.devicePixelRatio)),
    nextAnimationFrame: () => new Promise(resolve => requestAnimationFrame(resolve)),
    drainMouseEvents: () => {
        const drained = mouseQueue;
        mouseQueue = [];
        return drained;
    },
    drainKeyEvents: () => {
        const drained = keyQueue;
        keyQueue = [];
        return drained;
    },
    getInitialGatewayUrl: () => defaultGateway,
    getInitialAssetUrl: () => defaultAssets,
    takeConnectRequest: () => {
        const value = hudCommands.connectUrl;
        hudCommands.connectUrl = null;
        return value;
    },
    takeDisconnectRequest: () => {
        const value = hudCommands.disconnect;
        hudCommands.disconnect = false;
        return value;
    },
    setConnectionHud: (gatewayState, connectedServers, totalServers, entityCount, rttMs, detail) => {
        hudDetail.textContent = detail;
        hudMetrics.textContent =
            `GW: ${gatewayState} | Servers: ${connectedServers}/${totalServers} | Entities: ${entityCount} | RTT: ${rttMs.toFixed(1)} ms | Right-Drag Look / WASD+QE / Shift Sprint`;
    },
});

await audio.load();
setModuleImports('audio.js', audio);

status.remove();
hud.hidden = false;
await runMain();
