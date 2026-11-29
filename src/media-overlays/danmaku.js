'use strict';

const canvas = document.getElementById('danmaku');
const ctx = canvas.getContext('2d');
const CLOCK_LIMIT_MS = 1500;
const MAX_ACTIVE = 60;
const LOOK_BACK = 8;
const LOOK_AHEAD = 12;
const GAP = 24;

let width = 0;
let height = 0;
let speed = 120;
let fontSize = 24;
let opacity = 0.8;
let scale = 100;
let laneCount = 0;
let lanes = [];
let clock = { time: 0, at: 0, rate: 1, playing: false, freshMs: 0 };
let frame = 0;
let wake = 0;
let entries = new Map();
const processed = new Set();
let pending = [];
let active = [];

function playbackTime(now) {
  const elapsed = clock.playing ? Math.min(clock.freshMs, Math.max(0, now - clock.at)) : 0;
  return clock.time + elapsed * clock.rate / 1000;
}

function resetLanes() {
  active = [];
  lanes = Array(laneCount).fill(-Infinity);
  processed.clear();
  rebuildQueue();
}

function rebuildQueue() {
  pending = [...entries.values()].filter(item => !processed.has(item.idx))
    .sort((a, b) => a.t - b.t || a.idx - b.idx);
}

function resize() {
  width = window.innerWidth;
  height = window.innerHeight;
  const dpr = Math.min(window.devicePixelRatio || 1, 2, 4096 / Math.max(1, width, height));
  canvas.width = Math.round(width * dpr);
  canvas.height = Math.round(height * dpr);
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  speed = Math.max(110, width / 6.5);
  fontSize = Math.round(Math.min(30, Math.max(16, height * 0.024)) * scale / 100);
  laneCount = Math.min(18, Math.max(1, Math.floor((height * 0.62 - 8) / (fontSize + 9))));
  ctx.font = `600 ${fontSize}px "Microsoft YaHei UI", "Segoe UI", sans-serif`;
  ctx.textBaseline = 'top';
  ctx.lineJoin = 'round';
  ctx.lineWidth = Math.max(2, fontSize * 0.12);
  ctx.strokeStyle = 'rgba(0, 0, 0, 0.9)';
  resetLanes();
}

function render(now = performance.now()) {
  frame = 0;
  clearTimeout(wake);
  wake = 0;
  const time = playbackTime(now);
  active = active.filter(item => item.until > time && item.t <= time);
  let consumed = 0;
  for (const item of pending) {
    if (item.t > time) break;
    consumed += 1;
    processed.add(item.idx);
    if (item.t < time - LOOK_BACK || active.length >= MAX_ACTIVE) continue;
    const textWidth = ctx.measureText(item.text).width;
    const until = item.t + (width + textWidth) / speed;
    if (until <= time) continue;
    // A lane stays occupied until the previous message has fully entered it.
    // All messages travel at the same speed, so they cannot catch each other.
    const lane = lanes.findIndex(available => available <= item.t);
    if (lane === -1) continue;
    lanes[lane] = item.t + (textWidth + GAP) / speed;
    active.push({ ...item, lane, until });
  }
  if (consumed) pending.splice(0, consumed);

  ctx.clearRect(0, 0, width, height);
  ctx.globalAlpha = opacity;
  for (const item of active) {
    const x = width - (time - item.t) * speed;
    const y = 6 + item.lane * (fontSize + 9);
    ctx.fillStyle = item.color;
    ctx.strokeText(item.text, x, y);
    ctx.fillText(item.text, x, y);
  }

  if (!clock.playing || now - clock.at >= clock.freshMs) return;
  if (active.length) {
    frame = requestAnimationFrame(render);
  } else if (pending.length) {
    const delay = (pending[0].t - time) * 1000 / clock.rate;
    if (delay <= clock.freshMs - (now - clock.at)) wake = setTimeout(() => render(), Math.max(16, delay));
  }
}

window.mediaOverlay.onDanmaku(state => {
  if (!state || !Number.isFinite(state.time)) return;
  cancelAnimationFrame(frame);
  const now = performance.now();
  const previous = playbackTime(now);
  const seek = state.seek === true || Math.abs(previous - state.time) > 0.7;
  clock = {
    time: seek || !state.playing ? state.time : Math.max(previous, state.time),
    at: now,
    playing: state.playing === true,
    rate: Number.isFinite(state.rate) && state.rate > 0 ? state.rate : 1,
    freshMs: Number.isFinite(state.freshMs) ? Math.min(CLOCK_LIMIT_MS, Math.max(0, state.freshMs)) : CLOCK_LIMIT_MS
  };
  opacity = Number.isFinite(state.opacity) ? Math.min(1, Math.max(0.1, state.opacity / 100)) : 0.8;
  if (seek) entries = new Map();
  if (Array.isArray(state.items)) {
    for (const item of state.items) {
      if (!item || !Number.isSafeInteger(item.idx) || !Number.isFinite(item.t) || typeof item.text !== 'string') continue;
      const color = /^#[0-9a-f]{6}$/i.test(item.color) ? item.color : '#ffffff';
      entries.set(item.idx, { idx: item.idx, t: item.t, text: item.text.slice(0, 100), color });
    }
  }
  for (const [idx, item] of entries) {
    if (item.t < state.time - LOOK_BACK || item.t > state.time + LOOK_AHEAD) {
      entries.delete(idx);
      processed.delete(idx);
    }
  }
  const nextScale = Number.isFinite(state.scale) ? Math.min(200, Math.max(50, state.scale)) : 100;
  if (nextScale !== scale) {
    scale = nextScale;
    resize();
  } else if (seek) {
    resetLanes();
  } else if (Array.isArray(state.items)) {
    rebuildQueue();
  }
  render(now);
});

window.addEventListener('resize', () => {
  cancelAnimationFrame(frame);
  resize();
  render();
});
resize();
