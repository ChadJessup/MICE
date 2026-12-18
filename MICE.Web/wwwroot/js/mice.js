// The browser side of MICE: timing, input, the canvas and audio. Imported by Emulator.cs through JSHost.
// Each animation frame runs as many NES frames as real time asks for (60.0988 per second, whatever the display's rate),
// with the audio worklet's queue nudging it so sound and picture stay in step.

const FRAME_MS = 1000 / 60.0988;
const BUTTONS = { A: 2, B: 4, Up: 8, Down: 16, Left: 32, Right: 64, Select: 128, Start: 256 };

// Keyboard as in the desktop apps: arrows, Z = B, X = A, Tab = Select, Enter = Start.
const KEYS = {
    ArrowUp: BUTTONS.Up, ArrowDown: BUTTONS.Down, ArrowLeft: BUTTONS.Left, ArrowRight: BUTTONS.Right,
    KeyZ: BUTTONS.B, KeyX: BUTTONS.A, Tab: BUTTONS.Select, Enter: BUTTONS.Start,
};

let exports = null;
let canvas = null;
let context = null;
let image = null;
let running = false;
let integerScaling = false;
let keyboardButtons = 0;
// Buttons pressed since the last frame batch, so a tap shorter than an animation frame still counts.
let tappedButtons = 0;
let lastTime = 0;
let pending = 0;

// Status readout: emulated frames per second and buffered sound.
let framesThisSecond = 0;
let statusTime = 0;
let statusElement = null;

let audioContext = null;
let audioNode = null;
let gainNode = null;
let audioQueued = 0;
let muted = false;

// Target about 3 frames of queued sound at 48 kHz.
const TARGET_QUEUED = 2400;

export async function init(canvasId) {
    const { getAssemblyExports } = await globalThis.getDotnetRuntime(0);
    exports = (await getAssemblyExports("MICE.Web.dll")).MICE.Web.Emulator;

    canvas = document.getElementById(canvasId);
    statusElement = document.getElementById("status");
    context = canvas.getContext("2d");
    image = context.createImageData(256, 240);

    window.addEventListener("keydown", e => onKey(e, true));
    window.addEventListener("keyup", e => onKey(e, false));
    window.addEventListener("resize", layout);
    document.addEventListener("fullscreenchange", layout);
    document.addEventListener("visibilitychange", () => { if (document.hidden) exports.FlushSave(); });
    window.addEventListener("pagehide", () => exports.FlushSave());
    if (window.ResizeObserver) new ResizeObserver(layout).observe(canvas.parentElement);
    layout();

    requestAnimationFrame(tick);
}

function onKey(e, down) {
    const button = KEYS[e.code];
    if (button === undefined || e.altKey || e.ctrlKey || e.metaKey) return;
    // Don't let the game's keys scroll the page or move focus while it's playing.
    if (running) e.preventDefault();
    keyboardButtons = down ? keyboardButtons | button : keyboardButtons & ~button;
    if (down) tappedButtons |= button;
}

// Gamepads by position (standard mapping): south = B, east = A, Back = Select, Start, d-pad or left stick.
function gamepadButtons() {
    let buttons = 0;
    for (const pad of navigator.getGamepads ? navigator.getGamepads() : []) {
        if (!pad || pad.mapping !== "standard") continue;
        const b = pad.buttons;
        if (b[0]?.pressed) buttons |= BUTTONS.B;
        if (b[1]?.pressed) buttons |= BUTTONS.A;
        if (b[8]?.pressed) buttons |= BUTTONS.Select;
        if (b[9]?.pressed) buttons |= BUTTONS.Start;
        if (b[12]?.pressed || pad.axes[1] < -0.5) buttons |= BUTTONS.Up;
        if (b[13]?.pressed || pad.axes[1] > 0.5) buttons |= BUTTONS.Down;
        if (b[14]?.pressed || pad.axes[0] < -0.5) buttons |= BUTTONS.Left;
        if (b[15]?.pressed || pad.axes[0] > 0.5) buttons |= BUTTONS.Right;
    }

    return buttons;
}

function tick(time) {
    requestAnimationFrame(tick);
    if (!running) {
        lastTime = 0;
        return;
    }

    if (lastTime === 0) lastTime = time;
    pending += Math.min(time - lastTime, 100) / FRAME_MS;
    lastTime = time;

    let frames = Math.floor(pending);
    pending -= frames;

    // Keep the sound queue near its target: one frame more when it runs low, one fewer when it piles up.
    if (audioNode) {
        if (audioQueued < TARGET_QUEUED / 2) frames++;
        else if (audioQueued > TARGET_QUEUED * 2 && frames > 0) frames--;
    }

    if (frames > 0) {
        frames = Math.min(frames, 4);
        exports.RunFrames(frames, keyboardButtons | tappedButtons | gamepadButtons());
        tappedButtons = 0;
        framesThisSecond += frames;
    }

    if (time - statusTime >= 1000) {
        if (statusElement) {
            const fps = framesThisSecond * 1000 / (time - statusTime);
            const audioMs = audioNode ? ` · sound buffer ${Math.round(audioQueued / 48)} ms` : "";
            statusElement.textContent = `${fps.toFixed(1)} fps${audioMs}`;
        }

        framesThisSecond = 0;
        statusTime = time;
    }
}

// Picture: RGBA bytes straight from .NET memory into the canvas.
export function drawFrame(rgba) {
    image.data.set(rgba.slice());
    context.putImageData(image, 0, 0);
}

// Sound: the bytes of 32-bit float samples.
export function pushAudio(bytes) {
    if (!audioNode) return;
    const copy = new Float32Array(bytes.slice().buffer);
    audioQueued += copy.length;
    audioNode.port.postMessage(copy, [copy.buffer]);
}

// Starts (or resumes) the audio; must run during a user action. Returns the sample rate, or 0 without sound.
export function startAudio() {
    try {
        if (!audioContext) {
            audioContext = new AudioContext({ sampleRate: 48000 });
            gainNode = audioContext.createGain();
            gainNode.connect(audioContext.destination);
            gainNode.gain.value = muted ? 0 : 1;
            audioContext.audioWorklet.addModule("js/mice-audio-worklet.js").then(() => {
                audioNode = new AudioWorkletNode(audioContext, "mice-audio", { outputChannelCount: [1] });
                audioNode.port.onmessage = e => audioQueued = e.data;
                audioNode.connect(gainNode);
            });
        }

        audioContext.resume();
        return audioContext.sampleRate;
    } catch {
        return 0;
    }
}

export function setRunning(value) {
    running = value;
    if (!value && statusElement) statusElement.textContent = "";
}

export function setMuted(value) {
    muted = value;
    if (gainNode) gainNode.gain.value = value ? 0 : 1;
}

export function setIntegerScaling(value) {
    integerScaling = value;
    layout();
}

// Fullscreen fills the monitor the browser window is on.
export function toggleFullscreen() {
    const screen = canvas.parentElement;
    if (document.fullscreenElement) document.exitFullscreen();
    else screen.requestFullscreen?.();
}

// Sizes the canvas to fill its area keeping the NES's shape; with integer scaling, to whole multiples of 256x240 in
// device pixels (so it's exact at any browser zoom or monitor scaling).
function layout() {
    if (!canvas) return;
    const area = canvas.parentElement.getBoundingClientRect();
    const ratio = window.devicePixelRatio || 1;
    let width, height;
    if (integerScaling) {
        const multiple = Math.max(1, Math.floor(Math.min(area.width * ratio / 256, area.height * ratio / 240)));
        width = 256 * multiple / ratio;
        height = 240 * multiple / ratio;
    } else {
        const scale = Math.min(area.width / 256, area.height / 240);
        width = 256 * scale;
        height = 240 * scale;
    }

    canvas.style.width = `${width}px`;
    canvas.style.height = `${height}px`;
}

export function loadSave(key) { return localStorage.getItem(key); }

export function storeSave(key, base64) { localStorage.setItem(key, base64); }
