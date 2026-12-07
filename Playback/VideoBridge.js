(() => {
    'use strict';
    if (top !== window || location.origin !== 'https://www.bilibili.com' || !location.pathname.startsWith('/video/')) return;
    const first = selector => document.querySelector(selector);
    const find = () => first('.bpx-player-video-wrap video') || first('video');
    let current = null;
    let configured = false;
    let compact = false;
    let subtitles = false;
    let lastSent = 0;
    let lastAddress = location.href;
    let fitAttempts = 0;
    let subtitle = '';
    const reading = ['play', 'pause', 'playing', 'waiting', 'timeupdate', 'seeked', 'ended', 'ratechange', 'volumechange', 'loadedmetadata', 'loadeddata', 'error', 'resize'];
    const playerShell = '.bpx-player-container,#bilibili-player';
    const protectedUi = `${playerShell},.bpx-player-control-wrap,.bpx-player-control-bottom,.bili-mini-login,video`;
    const extraPanels = '.recommend-list-v1,.video-toolbar-container,.comment-container,.video-sections-container,.bili-video-card,.pop-live-small-mode,.fixed-sidenav-storage-component,.ad-report';
    const leanMarker = 'data-gifa-lean-panel';
    let leanStyle = null;
    let leanPanels = new Set();
    let bearingSurface, bearingContext, lastBearingFrame;

    function refreshLeanPanels() {
        if (!leanStyle) return;
        const shell = current?.closest(playerShell) || current?.parentElement;
        const next = new Set(shell ? [...document.querySelectorAll(extraPanels)].filter(panel =>
            !panel.contains(shell) && !shell.contains(panel) && !panel.matches(protectedUi) && !panel.querySelector(protectedUi)) : []);
        for (const panel of leanPanels) if (!next.has(panel)) panel.removeAttribute(leanMarker);
        for (const panel of next) if (!leanPanels.has(panel)) panel.setAttribute(leanMarker, '');
        leanPanels = next;
    }

    function setLeanPage(enabled) {
        if (enabled === Boolean(leanStyle)) return;
        if (!enabled) {
            leanStyle.remove();
            leanStyle = null;
            for (const panel of leanPanels) panel.removeAttribute(leanMarker);
            leanPanels.clear();
            return;
        }
        leanStyle = document.createElement('style');
        leanStyle.id = 'gifa-native-lean';
        leanStyle.textContent = `[${leanMarker}]:not(.bili-mini-login):not(:has(${protectedUi})) { display:none !important; }`;
        (document.head || document.documentElement).appendChild(leanStyle);
        refreshLeanPanels();
    }

    function readSubtitle() {
        if (!subtitles || !current) return '';
        const lines = [];
        for (const track of current.textTracks || []) {
            if (track.kind !== 'subtitles' && track.kind !== 'captions') continue;
            for (const cue of track.activeCues || []) if (typeof cue.text === 'string') lines.push(cue.text.slice(0, 500));
            if (lines.length >= 4) break;
        }
        if (!lines.length) {
            for (const row of document.querySelectorAll('.bpx-player-subtitle-panel-text, .bilibili-player-video-subtitle-item-text')) {
                if (row.getClientRects().length && row.textContent.trim()) lines.push(row.textContent.trim().slice(0, 500));
                if (lines.length >= 4) break;
            }
        }
        return [...new Set(lines)].join('\n').slice(0, 500);
    }

    function report(kind) {
        const now = performance.now();
        if (kind === 'timeupdate' && now - lastSent < 350) return;
        lastSent = now;
        if (subtitles) subtitle = readSubtitle();
        const quality = current?.getVideoPlaybackQuality?.();
        chrome.webview.postMessage({ type: 'gifa-video', kind, url: location.href,
            title: document.title.slice(0, 256), ready: current?.readyState ?? 0,
            position: current?.currentTime || 0, duration: Number.isFinite(current?.duration) ? current.duration : 0,
            playing: !!current && !current.paused && !current.ended, ended: current?.ended === true, seeking: current?.seeking === true,
            volume: current?.volume ?? 0, muted: current?.muted ?? true, rate: current?.playbackRate ?? 1,
            width: current?.videoWidth ?? 0, height: current?.videoHeight ?? 0, error: current?.error?.code ?? 0,
            frames: quality?.totalVideoFrames ?? 0, dropped: quality?.droppedVideoFrames ?? 0, subtitle });
    }

    const onMedia = event => report(event.type);
    function discover() {
        const found = find();
        const videoChanged = found !== current;
        const addressChanged = lastAddress !== location.href;
        if (videoChanged) {
            for (const name of reading) current?.removeEventListener(name, onMedia);
            current = found;
            for (const name of reading) current?.addEventListener(name, onMedia);
            report('media');
        }
        if (addressChanged) {
            lastAddress = location.href;
            configured = false;
            report('navigation');
        }
        if (videoChanged || addressChanged) {
            lastBearingFrame = null;
            refreshLeanPanels();
        }
        if (fitAttempts < 14 && current) {
            fitAttempts += 1;
            const button = first('.bpx-player-ctrl-web');
            if (button) {
                fitAttempts = 14;
                if (!first('.bpx-state-webscreen, .bpx-player-container[data-screen="web"]')) button.click();
            }
        }
    }

    function style() {
        const node = document.getElementById('gifa-native-style') || document.createElement('style');
        node.id = 'gifa-native-style';
        node.textContent = `
          .bili-header, #biliMainHeader, .international-header, .right-container, #reco_list, #commentapp, .bili-comments { display:none !important; }
          html, body { background:#000 !important; }
          ${compact ? `html, body { overflow:hidden !important; }
          body * { visibility:hidden !important; }
          [data-gifa-video-path] { transform:none !important; contain:none !important; overflow:visible !important; }
          video[data-gifa-video] { visibility:visible !important; position:fixed !important; inset:0 !important; width:100vw !important; height:100vh !important;
             max-width:none !important; max-height:none !important; object-fit:contain !important; margin:0 !important; z-index:2147483647 !important; }` : ''}`;
        if (!node.isConnected) (document.head || document.documentElement).appendChild(node);
        if (compact && current) {
            current.setAttribute('data-gifa-video', '');
            for (let parent = current.parentElement; parent; parent = parent.parentElement) parent.setAttribute('data-gifa-video-path', '');
        }
    }

    function drawCrop(context, video, area, edge, top) {
        context.drawImage(video, area.x * video.videoWidth, area.y * video.videoHeight,
            area.width * video.videoWidth, area.height * video.videoHeight, 0, top, edge, edge);
    }

    function encodePixels(bytes) {
        let text = '';
        for (let offset = 0; offset < bytes.length; offset += 2048) text += String.fromCharCode(...bytes.subarray(offset, offset + 2048));
        return btoa(text);
    }

    function frameBatch(request) {
        const video = current;
        if (!video?.isConnected || video.readyState < 2 || video.paused || video.ended || video.seeking || document.hidden ||
            !video.videoWidth || !video.videoHeight || request?.url !== location.href ||
            request.width !== video.videoWidth || request.height !== video.videoHeight) return null;
        const { areas, generation } = request;
        if (!Number.isSafeInteger(generation) || !Array.isArray(areas) || areas.length < 1 || areas.length > 2) return null;
        const edge = areas[0]?.edge;
        if (!Number.isInteger(edge) || edge < 8 || edge > 160 || areas.some(area => area?.edge !== edge ||
            ![area.x, area.y, area.width, area.height].every(Number.isFinite) || area.x < 0 || area.y < 0 ||
            area.width <= 0 || area.height <= 0 || area.x + area.width > 1 + Number.EPSILON || area.y + area.height > 1 + Number.EPSILON)) return null;

        const quality = video.getVideoPlaybackQuality?.();
        const presented = (quality?.totalVideoFrames ?? 0) - (quality?.droppedVideoFrames ?? 0);
        const frame = presented > 0 ? presented : video.currentTime;
        const media = video.currentSrc;
        if (lastBearingFrame?.video === video && lastBearingFrame.media === media && lastBearingFrame.url === request.url &&
            lastBearingFrame.generation === generation && lastBearingFrame.counted === (presented > 0) && lastBearingFrame.frame === frame) return null;
        lastBearingFrame = { video, media, url: request.url, generation, counted: presented > 0, frame };

        // Keep the two crops independently resampled, but read/encode one atlas from a single script task.
        const height = edge * areas.length;
        try {
            bearingSurface ??= document.createElement('canvas');
            if (bearingSurface.width !== edge || bearingSurface.height !== height) {
                bearingSurface.width = edge;
                bearingSurface.height = height;
            }
            bearingContext ??= bearingSurface.getContext('2d', { willReadFrequently: true });
            bearingContext.clearRect(0, 0, edge, height);
            for (const [index, area] of areas.entries()) drawCrop(bearingContext, video, area, edge, index * edge);
            return encodePixels(bearingContext.getImageData(0, 0, edge, height).data);
        } catch {
            // A tainted canvas stays tainted until discarded or resized.
            bearingSurface = bearingContext = null;
            return false;
        }
    }

    const operations = {
        ready(value) {
            operations.preferences(value);
            operations.leanPage(value.leanPage);
            configured = true;
            if (value.autoplay && current.paused) current.play().catch(() => {});
        },
        preferences(value) { if (!current) return; current.volume = value.volume; current.muted = value.muted; current.playbackRate = value.rate; },
        leanPage(value) { setLeanPage(value === true); },
        seek(value) { if (current && Number.isFinite(value)) current.currentTime = Math.max(0, Math.min(current.duration || value, value)); },
        jump(value) { if (current) operations.seek(current.currentTime + value); },
        toggle() { if (current) { if (current.paused) current.play().catch(() => {}); else current.pause(); } },
        pause() { current?.pause(); },
        play() { current?.play().catch(() => {}); },
        prepare() {
            if (!current?.paused) return;
            current.preload = 'auto';
            current.muted = true;
            current.play().catch(() => {});
        },
        compact(value) {
            compact = value === true;
            for (const item of document.querySelectorAll('[data-gifa-video-path], [data-gifa-video]')) {
                item.removeAttribute('data-gifa-video-path'); item.removeAttribute('data-gifa-video');
            }
            style();
        },
        subtitles(value) { subtitles = value === true; subtitle = ''; report('subtitle'); },
        sample() { report('sample'); },
        frameBatch,
        frame(area) {
            if (!current || current.readyState < 2 || !area || !current.videoWidth || !current.videoHeight) return null;
            const edge = Math.max(8, Math.min(160, Number(area.edge) || 96));
            const surface = document.createElement('canvas'); surface.width = surface.height = edge;
            try {
                const context = surface.getContext('2d', { willReadFrequently: true });
                drawCrop(context, current, area, edge, 0);
                return encodePixels(context.getImageData(0, 0, edge, edge).data);
            } catch { return null; }
        }
    };
    Object.defineProperty(window, '__gifaPlayback', { value: (action, value) => Object.hasOwn(operations, action) ? operations[action](value) : null });
    function start() {
        discover(); style();
        setInterval(() => {
            const before = current;
            discover();
            if (compact && before !== current) style();
            if (!configured && current?.readyState >= 2 || subtitles && current?.paused && readSubtitle() !== subtitle) report('heartbeat');
        }, 700);
    }
    if (document.readyState === 'loading') window.addEventListener('DOMContentLoaded', start, { once: true });
    else start();
})();
