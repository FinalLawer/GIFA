'use strict';

function videoPage(value) {
  if (typeof value !== 'string' || value.length > 4096) return null;
  try {
    const url = new URL(value);
    if (url.origin !== 'https://www.bilibili.com' || url.username || url.password) return null;
    const id = /^\/video\/(BV[0-9A-Za-z]{10}|av\d{1,20})\/?$/.exec(url.pathname)?.[1];
    if (!id) return null;
    const part = Number(url.searchParams.get('p') ?? url.searchParams.get('page') ?? 1);
    return Number.isSafeInteger(part) && part > 0 ? { id, part } : null;
  } catch {
    return null;
  }
}

function samePage(a, b) {
  return !!a && !!b && a.id === b.id && a.part === b.part;
}

// Only the active document drives the layers. Reuse metadata from the normal
// load request and look it up separately only for player-initiated navigation.
function createOverlayPlayback({ layers, fetchVideoInfo, publishGuestOptions }) {
  const metadata = new Map();
  let options = { danmaku: false, subtitle: false };
  let visible = false;
  let ready = false;
  let page = null;
  let lookup = null;
  let attemptedId = '';
  let mediaKey = '';
  let lastPlayback = null;

  function guestOptions() {
    return { danmaku: visible && options.danmaku, subtitle: visible && options.subtitle };
  }

  function updateVisibility() {
    const active = guestOptions();
    layers.setVisible(ready && (active.danmaku || active.subtitle));
  }

  function abortLookup() {
    lookup?.abort();
    lookup = null;
    attemptedId = '';
  }

  function memoize(id, info) {
    if (!info?.ok || !Array.isArray(info.pages)) return;
    for (const key of new Set([id, info.id].filter(Boolean))) {
      metadata.delete(key);
      metadata.set(key, info);
    }
    while (metadata.size > 8) metadata.delete(metadata.keys().next().value);
  }

  function syncMedia() {
    if (!page) return;
    const info = metadata.get(page.id);
    const partCid = info?.pages.find(item => item.page === page.part)?.cid;
    const value = partCid ?? (page.part === 1 ? info?.cid : null);
    const cid = Number.isSafeInteger(value) && value > 0 ? value : null;
    const id = info?.id || page.id;
    const key = `${id}:${page.part}:${cid ?? ''}`;
    if (key === mediaKey) return;
    mediaKey = key;
    layers.setMedia({ id, cid });
    if (lastPlayback) layers.updatePlayback({ ...lastPlayback, seek: true });
  }

  function rememberVideoInfo(id, info) {
    memoize(id, info);
    if (page && (page.id === id || page.id === info?.id)) syncMedia();
  }

  function lookupMetadata() {
    const id = page?.id;
    if (!id || !ready || metadata.has(id) || attemptedId === id) return;
    abortLookup();
    attemptedId = id;
    const request = new AbortController();
    lookup = request;
    fetchVideoInfo(id, { signal: request.signal }).then(info => {
      if (lookup === request && !request.signal.aborted) rememberVideoInfo(id, info);
    }).catch(() => {}).finally(() => {
      if (lookup === request) lookup = null;
    });
  }

  function resetDocument() {
    abortLookup();
    ready = false;
    page = null;
    mediaKey = '';
    lastPlayback = null;
    layers.setMedia(null);
    updateVisibility();
  }

  function setOptions(settings) {
    const next = {
      danmaku: settings.enableDanmakuProjection === true,
      subtitle: settings.enableSubtitleSprite === true
    };
    const changed = next.danmaku !== options.danmaku || next.subtitle !== options.subtitle;
    options = next;
    layers.setOptions(settings);
    if (changed) {
      if (!next.danmaku && !next.subtitle) abortLookup();
      updateVisibility();
      publishGuestOptions(guestOptions());
    }
  }

  function setVisible(on) {
    if (visible === on) return;
    visible = on;
    if (!on) abortLookup();
    // Wait for a fresh status before showing the layers after restoring the window.
    ready = false;
    lastPlayback = null;
    updateVisibility();
    publishGuestOptions(guestOptions());
  }

  function receive(frameUrl, report) {
    const active = guestOptions();
    if (!active.danmaku && !active.subtitle) return;
    const current = videoPage(frameUrl);
    if (!current) {
      resetDocument();
      return;
    }
    if (!samePage(current, videoPage(report?.url))) return;
    if (!samePage(current, page)) {
      if (page?.id !== current.id) abortLookup();
      ready = false;
      updateVisibility();
      page = current;
      lastPlayback = null;
      mediaKey = '';
      layers.setMedia(null);
      syncMedia();
    }
    const time = report.time;
    ready = report.ready === true && Number.isFinite(time) && time >= 0 && time < 7 * 86400;
    if (!ready) {
      lastPlayback = null;
      updateVisibility();
      return;
    }
    const rate = Number.isFinite(report.rate) ? Math.max(0.25, Math.min(3, report.rate)) : 1;
    lastPlayback = {
      time,
      rate,
      playing: report.playing === true,
      seek: report.seek === true,
      ...(active.subtitle && typeof report.subtitleText === 'string' ? { subtitleText: report.subtitleText.slice(0, 500) } : {})
    };
    layers.updatePlayback(lastPlayback);
    updateVisibility();
    lookupMetadata();
  }

  function dispose() {
    abortLookup();
    layers.dispose();
  }

  return { guestOptions, rememberVideoInfo, resetDocument, setOptions, setVisible, receive, refreshBounds: layers.refreshBounds, dispose };
}

module.exports = { createOverlayPlayback };
