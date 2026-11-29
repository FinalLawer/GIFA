'use strict';

const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const vm = require('node:vm');
const { createMediaOverlays } = require('../src/media-overlays');
const { createOverlayPlayback } = require('../src/media-overlay-playback');

const VIDEO_ID = 'BV1xx411c7mD';
const VIDEO = `https://www.bilibili.com/video/${VIDEO_ID}/`;
const CDN = 'https://i0.hdslb.com/bfs/subtitle/test.json';
const digest = () => new Promise(resolve => setImmediate(resolve));

function fixture(biliFetch) {
  const windows = [];
  let bounds = { x: -1920, y: 40, width: 1920, height: 1080 };
  class Window extends EventEmitter {
    constructor(options) {
      super();
      this.bounds = options;
      this.webContents = new EventEmitter();
      this.webContents.setWindowOpenHandler = handler => { this.open = handler; };
      this.webContents.send = (...args) => this.messages.push(args);
      this.messages = [];
      this.visible = false;
      this.destroyed = false;
      windows.push(this);
    }
    setIgnoreMouseEvents(ignore) { this.transparentInput = ignore; }
    setAlwaysOnTop() {}
    loadFile(file) { this.file = path.basename(file); return Promise.resolve(); }
    isDestroyed() { return this.destroyed; }
    isVisible() { return this.visible; }
    showInactive() { this.visible = true; }
    hide() { this.visible = false; }
    destroy() { this.destroyed = true; this.visible = false; this.emit('closed'); }
    setBounds(next) { this.bounds = next; }
  }
  const anchor = { isDestroyed: () => false, isMinimized: () => false, getBounds: () => ({}) };
  const layers = createMediaOverlays({
    BrowserWindow: Window, screen: { getDisplayMatching: () => ({ bounds }) },
    biliFetch, getAnchorWindow: () => anchor
  });
  return { layers, windows, setBounds: value => { bounds = value; } };
}

test('Bilibili overlays fetch independently and follow seek, pause, display and lifecycle', async () => {
  const requests = [];
  const { layers, windows, setBounds } = fixture(async (url, _headers, opts) => {
    requests.push([url, opts.credentials]);
    assert.equal(opts.redirect, 'error');
    if (url.includes('/dm/list.so')) return new Response('<i><d p="1,1,25,16711680">甲&amp;乙</d><d p="12,1,25,0">下一句</d></i>');
    if (url.includes('/wbi/v2')) return Response.json({ code: 0, data: { subtitle: { subtitles: [] } } });
    if (url.includes('/player/v2')) return Response.json({ code: 0, data: { subtitle: { subtitles: [
      { lan: 'zh-CN', subtitle_url: 'https://example.com/bfs/subtitle/ignored' },
      { lan: 'ai-zh', subtitle_url: '//i0.hdslb.com/bfs/subtitle/test.json' }
    ] } } });
    assert.equal(url, CDN);
    return Response.json({ body: [{ from: 0.5, to: 2, content: '官方字幕' }, { from: 2.1, to: 4, content: '下一句' }] });
  });
  try {
    layers.setMedia({ id: VIDEO_ID, cid: 62131 });
    layers.setVisible(true);
    layers.updatePlayback({ time: 1, playing: false, rate: 1, subtitleText: 'DOM 回退' });
    assert.deepEqual(requests, []);
    assert.deepEqual(windows, []);
    layers.setOptions({ enableSubtitleSprite: true });
    await digest();
    assert.equal(windows.length, 1);
    const [subtitle] = windows;
    assert.equal(subtitle.file, 'subtitle.html');
    assert.equal(subtitle.transparentInput, true);
    assert.equal(subtitle.bounds.y, 850);
    assert.deepEqual(subtitle.messages.at(-1), ['media-overlay:subtitle', '官方字幕']);
    assert.equal(requests.length, 3);
    assert.equal(requests[0][1], 'include');
    assert.deepEqual(requests[2], [CDN, 'omit']);
    layers.updatePlayback({ time: 3, playing: false, rate: 2, seek: true });
    assert.deepEqual(subtitle.messages.at(-1), ['media-overlay:subtitle', '下一句']);
    layers.setOptions({ enableDanmakuProjection: true, danmakuOpacity: 45 });
    await digest();
    const danmaku = windows[1];
    assert.equal(danmaku.file, 'danmaku.html');
    assert.equal(danmaku.bounds.x, -1920);
    const [channel, packet] = danmaku.messages.at(-1);
    assert.equal(channel, 'media-overlay:danmaku');
    assert.equal(packet.playing, false);
    assert.equal(packet.rate, 2);
    assert.equal(packet.opacity, 45);
    assert.deepEqual(packet.items.map(i => [i.text, i.color]), [['甲&乙', '#ff0000']]);
    setBounds({ x: 0, y: 0, width: 1280, height: 720 });
    layers.refreshBounds();
    assert.equal(danmaku.bounds.width, 1280);
    layers.setOptions({ enableDanmakuProjection: false });
    assert.equal(danmaku.destroyed, true);
    assert.equal(subtitle.isVisible(), true);
    layers.setVisible(false);
    assert.equal(subtitle.destroyed, true);
    layers.setVisible(true);
    await digest();
    assert.equal(requests.length, 4);
    assert.equal(windows.at(-1).messages.at(-1)[1], '下一句');
  } finally {
    layers.dispose();
  }
});

test('part switches abort old asset requests and DOM subtitle fallback is scoped to the new part', async () => {
  const requests = [];
  const { layers, windows } = fixture((url, _headers, { signal }) => new Promise(resolve => requests.push({ url, signal, resolve })));
  try {
    layers.setOptions({ enableSubtitleSprite: true });
    layers.setVisible(true);
    layers.setMedia({ id: VIDEO_ID, cid: 1 });
    layers.updatePlayback({ time: 2, playing: false, subtitleText: '上一 P 的字幕' });
    await digest();
    assert.equal(windows[0].messages.at(-1)[1], '上一 P 的字幕');
    layers.setMedia({ id: VIDEO_ID, cid: 2 });
    assert.equal(requests[0].signal.aborted, true);
    assert.equal(windows[0].destroyed, true);
    requests[0].resolve(Response.json({ code: 0, data: { subtitle: { subtitles: [] } } }));
    layers.updatePlayback({ time: 0, playing: false, seek: true, subtitleText: '这一 P 的字幕' });
    await digest();
    assert.equal(windows[1].messages.at(-1)[1], '这一 P 的字幕');
    layers.setOptions({ enableSubtitleSprite: false });
    assert.equal(requests[1].signal.aborted, true);
    assert.equal(windows[1].destroyed, true);
  } finally {
    layers.dispose();
  }
});

test('playback bridge matches the active frame, uses the selected part CID and does no work while disabled', async () => {
  const events = [];
  const layers = Object.fromEntries(['setMedia', 'setOptions', 'setVisible', 'updatePlayback', 'dispose', 'refreshBounds']
    .map(method => [method, data => events.push([method, data])]));
  const bridge = createOverlayPlayback({
    layers, publishGuestOptions: data => events.push(['guest', data]),
    fetchVideoInfo: () => assert.fail('known metadata should be reused')
  });
  bridge.rememberVideoInfo(VIDEO_ID, { ok: true, id: VIDEO_ID, cid: 11, pages: [{ page: 1, cid: 11 }, { page: 2, cid: 22 }] });
  bridge.setVisible(true);
  const report = { url: VIDEO, ready: true, time: 12, playing: true, rate: 1.5, subtitleText: 'line' };
  bridge.receive(VIDEO, report);
  assert.ok(!events.some(([event]) => event === 'updatePlayback'));
  bridge.setOptions({ enableDanmakuProjection: true });
  bridge.receive(`${VIDEO}?p=2`, report);
  assert.ok(!events.some(([event]) => event === 'updatePlayback'));
  bridge.receive(`${VIDEO}?p=2`, { ...report, url: `${VIDEO}?p=2`, time: 2, seek: true });
  assert.deepEqual(events.filter(([event]) => event === 'setMedia').at(-1)[1], { id: VIDEO_ID, cid: 22 });
  assert.deepEqual(events.filter(([event]) => event === 'updatePlayback').at(-1)[1], { time: 2, playing: true, rate: 1.5, seek: true });
  bridge.resetDocument();
  assert.deepEqual(events.slice(-2), [['setMedia', null], ['setVisible', false]]);
  bridge.dispose();
  await digest();
});

test('guest playback reports keep the active layers during a seek and reject the previous part source', () => {
  const source = fs.readFileSync(path.join(__dirname, '../src/webview-preload.js'), 'utf8');
  const reportProjection = /^function reportProjection\([^\n]*\) \{[\s\S]*?^\}/m.exec(source)?.[0];
  assert.ok(reportProjection);
  const sent = [];
  const window = {};
  window.top = window;
  const video = { isConnected: true, readyState: 4, paused: false, currentTime: 1, playbackRate: 1 };
  const context = vm.createContext({
    window, video, location: { href: VIDEO }, playbackInit: { src: VIDEO }, playbackToken: 8,
    projectionOptions: { danmaku: true }, projectionReadySource: '', projectionLastState: '', projectionWaiting: false,
    ipcRenderer: { send: (_channel, report) => sent.push(report) }
  });
  context.playbackSource = () => context.location.href;
  vm.runInContext(reportProjection, context);
  context.reportProjection();
  assert.equal(sent.at(-1).playing, true);
  video.readyState = 1;
  video.currentTime = 2;
  video.seeking = true;
  context.reportProjection(true);
  assert.equal(sent.at(-1).ready, true);
  assert.equal(sent.at(-1).time, 2);
  assert.equal(sent.at(-1).playing, false);
  assert.equal(sent.at(-1).seek, true);
  context.location.href += '?p=2';
  context.reportProjection();
  assert.equal(sent.at(-1).ready, false);
});

test('danmaku canvas freezes and stops RAF on pause or stale playback, and avoids lane collisions', () => {
  let report;
  let now = 0;
  let frame = null;
  const drawn = [];
  const ctx = {
    setTransform() {}, clearRect() { drawn.length = 0; }, strokeText() {},
    measureText: () => ({ width: 100 }), fillText: (...args) => drawn.push(args)
  };
  vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../src/media-overlays/danmaku.js'), 'utf8'), {
    document: { getElementById: () => ({ getContext: () => ctx }) },
    window: { innerWidth: 800, innerHeight: 400, addEventListener() {}, mediaOverlay: { onDanmaku: fn => { report = fn; } } },
    performance: { now: () => now },
    requestAnimationFrame: callback => { frame = callback; return 1; },
    cancelAnimationFrame() { frame = null; },
    setTimeout, clearTimeout
  });
  const items = [{ idx: 0, t: 0, text: '甲', color: '#ff0000' }, { idx: 1, t: 0, text: '乙' }];
  report({ time: 0, playing: true, rate: 2, freshMs: 400, seek: true, items });
  assert.equal(drawn.length, 2);
  assert.notEqual(drawn[0][2], drawn[1][2]);
  const x = drawn[0][1];
  now = 200;
  frame(now);
  assert.ok(drawn[0][1] < x);
  report({ time: 0.4, playing: false, rate: 2 });
  assert.equal(frame, null);
  report({ time: 0.4, playing: true, rate: 2, freshMs: 300 });
  const last = frame;
  frame = null;
  now = 600;
  last(now);
  assert.equal(frame, null);
  report({ time: 12, playing: false, seek: true, items: [] });
  assert.deepEqual(drawn, []);
});
