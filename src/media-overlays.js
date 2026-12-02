'use strict';

const path = require('node:path');
const { mediaId, partId, mediaTime, subtitleText, loadDanmaku, loadSubtitle } = require('./media-overlays/data');

const SAMPLE_LIFETIME_MS = 1500;
const SLICE_SECONDS = 8;
const SLICE_INTERVAL = 2.5;
const SLICE_LIMIT = 240;

function clamp(value, min, max, fallback) {
  return Number.isFinite(value) ? Math.max(min, Math.min(max, value)) : fallback;
}

function newLayer(kind, load) {
  return { kind, load, request: null, failedRequest: false, items: null, view: null, failedWindow: false };
}

function lowerBound(items, time) {
  let lo = 0;
  let hi = items.length;
  while (lo < hi) {
    const mid = (lo + hi) >>> 1;
    if (items[mid].t < time) lo = mid + 1;
    else hi = mid;
  }
  return lo;
}

function danmakuSlice(items, time) {
  const start = Math.max(lowerBound(items, time - SLICE_SECONDS), lowerBound(items, time) - SLICE_LIMIT / 2);
  return items.slice(start, Math.min(start + SLICE_LIMIT, lowerBound(items, time + SLICE_SECONDS)));
}

function subtitleAt(cues, time) {
  const lines = new Set();
  let next = Infinity;
  for (const cue of cues) {
    if (cue.from > time) {
      next = Math.min(next, cue.from);
      break;
    }
    if (cue.to > time) {
      if (lines.size < 3) lines.add(cue.text);
      next = Math.min(next, cue.to);
    }
  }
  return { text: subtitleText([...lines].join('\n')), next };
}

function createMediaOverlays({ BrowserWindow, screen, biliFetch, getAnchorWindow, onDanmakuShown }) {
  const danmaku = newLayer('danmaku', loadDanmaku);
  const subtitle = newLayer('subtitle', loadSubtitle);
  const options = { enableDanmakuProjection: false, danmakuOpacity: 80, danmakuScale: 100, enableSubtitleSprite: false };
  let disposed = false;
  let visible = false;
  let media = null;
  let clock = null;
  let domText = '';
  let cueTimer = null;

  function wants(layer) {
    return !disposed && visible && !!media && (layer === danmaku
      ? options.enableDanmakuProjection && options.danmakuOpacity > 0
      : options.enableSubtitleSprite);
  }

  function position(at = performance.now()) {
    const elapsed = Math.min(SAMPLE_LIFETIME_MS, Math.max(0, at - clock.at));
    return {
      time: clock.time + (clock.playing ? elapsed * clock.rate / 1000 : 0),
      playing: clock.playing && elapsed < SAMPLE_LIFETIME_MS,
      rate: clock.rate,
      freshMs: SAMPLE_LIFETIME_MS - elapsed
    };
  }

  function getBounds(layer) {
    const anchor = getAnchorWindow();
    if (!anchor || anchor.isDestroyed() || anchor.isMinimized()) return null;
    const bounds = screen.getDisplayMatching(anchor.getBounds()).bounds;
    if (layer === danmaku) return { ...bounds };
    const height = Math.min(bounds.height, Math.max(120, Math.round(bounds.height / 4)));
    return { x: bounds.x, y: bounds.y + bounds.height - height, width: bounds.width, height };
  }

  function closeView(layer) {
    const view = layer.view;
    layer.view = null;
    if (view && !view.window.isDestroyed()) view.window.destroy();
  }

  function ensureView(layer) {
    if (layer.view || layer.failedWindow) return layer.view;
    const bounds = getBounds(layer);
    if (!bounds) return null;
    const isDanmaku = layer === danmaku;
    const folder = path.join(__dirname, 'media-overlays');
    try {
      const window = new BrowserWindow({
        ...bounds,
        title: isDanmaku ? 'GIFA 弹幕层' : 'GIFA 字幕层',
        show: false,
        frame: false,
        transparent: true,
        backgroundColor: '#00000000',
        resizable: false,
        movable: false,
        minimizable: false,
        maximizable: false,
        fullscreenable: false,
        focusable: false,
        skipTaskbar: true,
        hasShadow: false,
        webPreferences: {
          preload: path.join(folder, 'preload.js'),
          sandbox: true,
          nodeIntegration: false,
          contextIsolation: true,
          webSecurity: true,
          webviewTag: false,
          devTools: false,
          spellcheck: false,
          partition: 'gifa-media-overlays'
        }
      });
      const view = { window, bounds, ready: false, sliceAt: null, text: '' };
      layer.view = view;
      const contents = window.webContents;
      const fail = () => {
        if (layer.view !== view) return;
        layer.failedWindow = true;
        closeView(layer);
      };
      window.once('closed', fail);
      contents.once('render-process-gone', fail);
      contents.once('preload-error', fail);
      for (const event of ['will-navigate', 'will-frame-navigate', 'will-redirect', 'will-attach-webview']) {
        contents.on(event, (e) => e.preventDefault());
      }
      contents.setWindowOpenHandler(() => ({ action: 'deny' }));
      window.setIgnoreMouseEvents(true);
      window.setAlwaysOnTop(true, 'floating');
      window.loadFile(path.join(folder, `${layer.kind}.html`)).then(() => {
        if (layer.view !== view) return;
        view.ready = true;
        if (isDanmaku) drawDanmaku(true);
        else drawSubtitle();
      }).catch(fail);
      return view;
    } catch {
      layer.failedWindow = true;
      closeView(layer);
      return null;
    }
  }

  function drawDanmaku(seek = false) {
    if (!wants(danmaku) || !clock || !danmaku.items?.length) return;
    const { time, playing, rate, freshMs } = position();
    const current = danmaku.view;
    const needsSlice = seek || current?.sliceAt == null || Math.abs(time - current.sliceAt) >= SLICE_INTERVAL;
    const items = needsSlice ? danmakuSlice(danmaku.items, time) : undefined;
    if (items && !items.length) {
      if (current?.ready && current.window.isVisible()) {
        current.window.webContents.send('media-overlay:danmaku', { time, playing: false, rate, seek: true, items });
        current.window.hide();
        current.sliceAt = null;
      }
      return;
    }
    const view = ensureView(danmaku);
    if (!view?.ready) return;
    view.window.webContents.send('media-overlay:danmaku', {
      time, playing, rate, freshMs, seek: seek || view.sliceAt === null,
      opacity: options.danmakuOpacity, scale: options.danmakuScale,
      ...(items ? { items } : {})
    });
    if (items) view.sliceAt = time;
    if (!view.window.isVisible()) {
      view.window.showInactive();
      onDanmakuShown?.();
    }
  }

  function drawSubtitle() {
    clearTimeout(cueTimer);
    cueTimer = null;
    if (!wants(subtitle) || !clock) return;
    const { time, playing, rate, freshMs } = position();
    const { text, next } = subtitle.items?.length
      ? subtitleAt(subtitle.items, time) : { text: domText, next: Infinity };
    const view = text ? ensureView(subtitle) : subtitle.view;
    if (view?.ready) {
      if (view.text !== text) {
        view.window.webContents.send('media-overlay:subtitle', text);
        view.text = text;
      }
      if (text && !view.window.isVisible()) view.window.showInactive();
      if (!text && view.window.isVisible()) view.window.hide();
    }
    const delay = (next - time) * 1000 / rate;
    if (playing && delay < freshMs && !subtitle.failedWindow) {
      cueTimer = setTimeout(drawSubtitle, Math.ceil(delay) + 1);
      cueTimer.unref();
    }
  }

  function stop(layer) {
    const request = layer.request;
    layer.request = null;
    request?.abort();
    layer.failedRequest = false;
    layer.failedWindow = false;
    closeView(layer);
    if (layer === subtitle) {
      clearTimeout(cueTimer);
      cueTimer = null;
    }
  }

  function startRequest(layer) {
    if (!media.cid || layer.request || layer.failedRequest || layer.items !== null) return;
    const request = new AbortController();
    layer.request = request;
    layer.load(biliFetch, media, request.signal).then((items) => {
      // stop() clears the reference before aborting. An old completion cannot mutate a new part.
      if (layer.request !== request) return;
      layer.request = null;
      layer.items = items;
      if (layer === danmaku) drawDanmaku(true);
      else drawSubtitle();
    }, () => {
      if (layer.request !== request) return;
      layer.request = null;
      layer.failedRequest = true;
    });
  }

  function sync() {
    for (const layer of [danmaku, subtitle]) {
      if (wants(layer)) startRequest(layer);
      else stop(layer);
    }
    drawDanmaku();
    drawSubtitle();
  }

  function setOptions(patch = {}) {
    if (disposed) return;
    if (typeof patch.enableDanmakuProjection === 'boolean') options.enableDanmakuProjection = patch.enableDanmakuProjection;
    if (typeof patch.enableSubtitleSprite === 'boolean') options.enableSubtitleSprite = patch.enableSubtitleSprite;
    options.danmakuOpacity = clamp(patch.danmakuOpacity, 0, 100, options.danmakuOpacity);
    options.danmakuScale = clamp(patch.danmakuScale, 50, 200, options.danmakuScale);
    sync();
  }

  function setMedia(value) {
    if (disposed) return;
    const id = mediaId(value?.id);
    const cid = partId(value?.cid);
    if ((!media && !id) || (media?.id === id && media.cid === cid)) return;
    stop(danmaku);
    stop(subtitle);
    danmaku.items = subtitle.items = null;
    media = id ? { id, cid } : null;
    clock = null;
    domText = '';
    sync();
  }

  function updatePlayback(patch = {}) {
    if (disposed || !media) return;
    const hasTime = mediaTime(patch.time);
    const at = performance.now();
    const prior = clock && position(at);
    const playing = typeof patch.playing === 'boolean' ? patch.playing : !!clock?.playing;
    const rate = clamp(patch.rate, 0.1, 16, clock?.rate ?? 1);
    const time = hasTime ? patch.time : prior?.time;
    const tolerance = !playing && !prior?.playing ? 0.08 : 1.25;
    const seek = patch.seek === true || (hasTime && prior && Math.abs(time - prior.time) > tolerance);
    if (typeof patch.subtitleText === 'string') domText = subtitleText(patch.subtitleText);
    else if (seek) domText = '';
    if (time !== undefined && (hasTime || seek || playing !== clock?.playing || rate !== clock?.rate)) {
      clock = { time, playing, rate, at };
      drawDanmaku(seek);
    }
    drawSubtitle();
  }

  function setVisible(value) {
    if (disposed || visible === (value === true)) return;
    visible = value === true;
    sync();
  }

  function refreshBounds() {
    if (disposed || !visible) return;
    for (const layer of [danmaku, subtitle]) {
      const view = layer.view;
      if (!view) continue;
      const bounds = getBounds(layer);
      if (bounds && Object.keys(bounds).some((key) => bounds[key] !== view.bounds[key])) {
        view.window.setBounds(bounds);
        view.bounds = bounds;
      }
    }
  }

  function dispose() {
    if (disposed) return;
    disposed = true;
    stop(danmaku);
    stop(subtitle);
    danmaku.items = subtitle.items = null;
    media = clock = null;
    domText = '';
  }

  return { setOptions, setMedia, updatePlayback, setVisible, refreshBounds, dispose };
}

module.exports = { createMediaOverlays };
