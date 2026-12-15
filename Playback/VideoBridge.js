(() => {
    'use strict';
    if (top !== window || location.origin !== 'https://www.bilibili.com' || !location.pathname.startsWith('/video/')) return;
    const first = selector => document.querySelector(selector);
    const find = () => first('.bpx-player-video-wrap video') || first('video');
    let current = null;
    let configured = false;
    let compact = false;
    let rateRevision = 0;
    let subtitles = false;
    let lastSent = 0;
    let lastAddress = location.href;
    // SPA navigation can change the address before the previous video is replaced.
    let mediaPart = null;
    let fitAttempts = 0;
    let subtitle = '';
    const reading = ['play', 'pause', 'playing', 'waiting', 'timeupdate', 'seeking', 'seeked', 'ended', 'ratechange', 'volumechange', 'loadstart', 'emptied', 'loadedmetadata', 'loadeddata', 'error', 'resize'];
    const playerShell = '.bpx-player-container,#bilibili-player';
    const captionWrap = '.bpx-player-subtitle-wrap,.bilibili-player-video-subtitle';
    const captionLine = '[role="caption"],.bili-subtitle-x-subtitle-panel-text,.bpx-player-subtitle-panel-text,.bilibili-player-video-subtitle-item-text';
    let captionRoot = null, compactCaption = null;
    const captionObserver = new MutationObserver(() => report('subtitle', true));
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

    function watchCaptionRoot() {
        const next = (compact || subtitles) && current?.closest(playerShell)?.querySelector(captionWrap) || null;
        if (next === captionRoot) return;
        captionObserver.disconnect();
        captionRoot = next;
        if (next) captionObserver.observe(next, { subtree: true, childList: true, characterData: true,
            attributes: true, attributeFilter: ['class', 'style', 'hidden'] });
    }

    function captionText(lines) {
        const text = [...new Set(lines)].join('\n').slice(0, 500);
        return /[\uD800-\uDBFF]$/.test(text) ? text.slice(0, -1) : text;
    }

    function domLineText(row) {
        if (!row.querySelector('br')) return row.textContent.slice(0, 500).trim();
        // Modern Bilibili cues use <br>; innerText cannot preserve those breaks while hidden.
        const walker = document.createTreeWalker(row, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT);
        let text = '';
        for (let node; text.length < 500 && (node = walker.nextNode());) {
            if (node.nodeName === 'BR') text += '\n';
            else if (node.nodeType === Node.TEXT_NODE) text += node.nodeValue.slice(0, 500 - text.length);
        }
        return text.trim();
    }

    function domCaptions() {
        if (!captionRoot?.isConnected) return '';
        const lines = [];
        for (const row of captionRoot.querySelectorAll(captionLine)) {
            // Compact mode hides the cue with visibility, not display, so it still has layout.
            if (!row.getClientRects().length) continue;
            const line = domLineText(row);
            if (line && line !== '字幕样式测试') lines.push(line);
            if (lines.length >= 4) break;
        }
        return captionText(lines);
    }

    function nativeCaptions() {
        const lines = [];
        for (const track of current.textTracks || []) {
            if (track.mode !== 'showing' || (track.kind !== 'subtitles' && track.kind !== 'captions')) continue;
            for (const cue of track.activeCues || []) {
                const text = cue.getCueAsHTML?.()?.textContent ?? cue.text;
                if (typeof text === 'string' && text.trim()) lines.push(text.trim().slice(0, 500));
                if (lines.length >= 4) return captionText(lines);
            }
        }
        return captionText(lines);
    }

    function drawCompactCaption(text) {
        if (!compactCaption?.isConnected && text && document.body) {
            compactCaption = document.createElement('div');
            compactCaption.id = 'gifa-native-caption';
            document.body.appendChild(compactCaption);
        }
        if (!compactCaption?.isConnected) return;
        if (compactCaption.textContent !== text) compactCaption.textContent = text;
        if (compactCaption.hidden !== !text) compactCaption.hidden = !text;
    }

    function syncCaptions() {
        const ready = (compact || subtitles) && current?.isConnected && current.readyState >= 2 && !current.seeking && !current.ended;
        const dom = ready ? domCaptions() : '';
        // Chromium still paints native cues on the video; only mirror the hidden DOM cues.
        if (compact) drawCompactCaption(dom);
        const next = subtitles && ready ? (dom || nativeCaptions()) : '';
        const changed = subtitle !== next;
        subtitle = next;
        return changed;
    }

    function partKey(address) {
        const query = new URLSearchParams(address.search);
        const raw = query.get('p') ?? query.get('page');
        const part = /^\d+$/.test(raw) ? Number(raw) : 0;
        return `${address.pathname.replace(/\/$/, '')}?p=${Number.isSafeInteger(part) && part > 0 ? part : 1}`;
    }

    function report(kind, captionsOnly = false) {
        const now = performance.now();
        if (kind === 'timeupdate' && now - lastSent < 350) return;
        const captionsChanged = syncCaptions();
        if (captionsOnly && !captionsChanged) return;
        lastSent = now;
        const quality = current?.getVideoPlaybackQuality?.();
        chrome.webview.postMessage({ type: 'gifa-video', kind, url: location.href,
            title: document.title.slice(0, 256), ready: current?.readyState ?? 0,
            position: current?.currentTime || 0, duration: Number.isFinite(current?.duration) ? current.duration : 0,
            playing: !!current && !current.paused && !current.ended, ended: current?.ended === true, seeking: current?.seeking === true,
            volume: current?.volume ?? 0, muted: current?.muted ?? true, rate: current?.playbackRate ?? 1, rateRevision,
            width: current?.videoWidth ?? 0, height: current?.videoHeight ?? 0, error: current?.error?.code ?? 0,
            frames: quality?.totalVideoFrames ?? 0, dropped: quality?.droppedVideoFrames ?? 0, subtitle });
    }

    let stream;
    let revision = Math.random().toString(36);
    function resetFollow() {
        stream = current?.currentSrc;
        revision = Math.random().toString(36);
    }
    const onMedia = event => {
        if (event.type === 'loadedmetadata') mediaPart = partKey(location);
        if (['loadedmetadata', 'seeking', 'seeked', 'emptied', 'loadstart'].includes(event.type)) resetFollow();
        report(event.type);
    };
    function discover() {
        const found = find();
        const videoChanged = found !== current;
        const addressChanged = lastAddress !== location.href;
        if (videoChanged) {
            for (const name of reading) current?.removeEventListener(name, onMedia);
            current = found;
            mediaPart = current ? partKey(location) : null;
            for (const name of reading) current?.addEventListener(name, onMedia);
            if (compact) markCompactVideo();
        }
        watchCaptionRoot();
        if (videoChanged) report('media');
        if (addressChanged) {
            lastAddress = location.href;
            configured = false;
            report('navigation');
        }
        if (videoChanged || addressChanged) {
            resetFollow();
            lastBearingFrame = null;
            refreshLeanPanels();
            if (compact) style(); // native side rechecks the first ready sample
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
          ${compact && current?.isConnected ? `html, body { overflow:hidden !important; }
          body * { visibility:hidden !important; }
          [data-gifa-video-path] { transform:none !important; contain:none !important; overflow:visible !important; }
          video[data-gifa-video] { visibility:visible !important; position:fixed !important; inset:0 !important; width:100vw !important; height:100vh !important;
             max-width:none !important; max-height:none !important; object-fit:contain !important; object-position:center !important; background:#000 !important;
             transform:none !important; margin:0 !important; z-index:2147483646 !important; }
           #gifa-native-caption:not([hidden]) { visibility:visible !important; display:block !important; position:fixed; z-index:2147483647;
              pointer-events:none; left:50%; bottom:5vh; transform:translateX(-50%); width:max-content; max-width:92vw; box-sizing:border-box;
              padding:.18em .42em; border-radius:.2em; background:#000b; color:white; text-align:center;
              font:600 clamp(12px, 5vh, 28px)/1.3 system-ui,sans-serif; white-space:pre-wrap; overflow-wrap:anywhere; }
           #gifa-native-caption[hidden] { display:none !important; }` : ''}`;
        if (!node.isConnected) (document.head || document.documentElement).appendChild(node);
    }

    function markCompactVideo() {
        for (const item of document.querySelectorAll('[data-gifa-video-path], [data-gifa-video]')) {
            item.removeAttribute('data-gifa-video-path'); item.removeAttribute('data-gifa-video');
        }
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

    function seekTo(value) {
        if (current?.isConnected && Number.isFinite(value)) current.currentTime = Math.max(0, Math.min(current.duration || value, value));
    }

    const operations = {
        ready(value) {
            operations.preferences(value);
            operations.leanPage(value.leanPage);
            configured = true;
            if (value.autoplay && current.paused) current.play().catch(() => {});
        },
        preferences(value) { if (!current) return; rateRevision = value.rateRevision ?? 0; current.volume = value.volume; current.muted = value.muted; current.playbackRate = value.rate; },
        leanPage(value) { setLeanPage(value === true); },
        restorePosition: seekTo,
        seek: seekTo,
        jump(value) {
            const video = current;
            if (!video?.isConnected || video.readyState < 2 || !Number.isFinite(value) || value === 0 ||
                !Number.isFinite(video.duration) || video.duration <= 0 || !Number.isFinite(video.currentTime) ||
                video !== find() || mediaPart !== partKey(location)) return false;
            // Do not seek to the exact duration; Bilibili could treat that as a finished part.
            const limit = value > 0 ? video.duration - Math.min(1, video.duration / 2) : video.duration;
            const target = Math.max(0, Math.min(limit, video.currentTime + value));
            if (target === video.currentTime || (value > 0 && target < video.currentTime)) return false;
            operations.seek(target);
            return true;
        },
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
            if (!compact && value !== true) return true;
            compact = value === true;
            if (!compact) {
                compactCaption?.remove();
                compactCaption = null;
            }
            markCompactVideo();
            style();
            watchCaptionRoot();
            report('subtitle', true);
            if (!compact) return true;
            if (current?.isConnected) {
                const box = current.getBoundingClientRect();
                const css = getComputedStyle(current);
                if (box.width > 0 && box.height > 0 && css.visibility === 'visible' && css.objectFit === 'contain' &&
                    Math.abs(box.left) <= 2 && Math.abs(box.top) <= 2 &&
                    Math.abs(box.width - window.innerWidth) <= 2 && Math.abs(box.height - window.innerHeight) <= 2) return true;
            }
            operations.compact(false);
            return false;
        },
        subtitles(value) {
            if (subtitles === (value === true)) return;
            subtitles = value === true;
            watchCaptionRoot();
            report('subtitle');
        },
        sample() { report('sample'); },
        frameBatch,
        followFrame({url,width,height,area,reference}) {
            if (current?.currentSrc !== stream) resetFollow();
            if (mediaPart !== partKey(location) || lastAddress !== url || location.href !== url || !current?.isConnected ||
                current !== find() || current.seeking || current.ended || document.hidden ||
                current.videoWidth !== width || current.videoHeight !== height ||
                !Number.isFinite(current.currentTime)) return null;
            const pixels = operations.frame(area);
            const baseline = reference ? operations.frame(reference) : null;
            return pixels || baseline ? {pixels, baseline, time:current.currentTime, revision} : null;
        },
        followReady({url,stamp}) {
            return mediaPart === partKey(location) && location.href === url && lastAddress === url && revision === stamp &&
                !!current?.isConnected && current === find() && stream === current.currentSrc &&
                !current.seeking && current.readyState >= 2 && !current.ended && !document.hidden;
        },
        followBack({url,stamp,time,deadline}) {
            if (!operations.followReady({url,stamp}) || !Number.isFinite(deadline) || Date.now() > deadline ||
                !Number.isFinite(time) || time < 0 || !(current.currentTime - time >= 2 && current.currentTime - time <= 150))
                return false;
            if (current.seekable && !Array.from({length:current.seekable.length},
                (_,i)=> time >= current.seekable.start(i) && time <= current.seekable.end(i)).some(Boolean)) return false;
            resetFollow();
            current.currentTime = time;
            return true;
        },
        mapSample({ url, width, height, side }) {
            if (!current?.isConnected || current.seeking || location.href !== url ||
                current.videoWidth !== width || current.videoHeight !== height ||
                !Number.isInteger(side) || side < 64 || side > Math.min(width,height)) return null;
            const pixels = operations.frame({ x:0, y:0, width:side/width, height:side/height, edge:256 });
            return pixels ? { pixels, time:current.currentTime } : null;
        },
        frame(area) {
            if (!current || current.readyState < 2 || !area || !current.videoWidth || !current.videoHeight) return null;
            const edge = Math.max(8, Math.min(256, Number(area.edge) || 96));
            const surface = document.createElement('canvas'); surface.width = surface.height = edge;
            try {
                const context = surface.getContext('2d', { willReadFrequently: true });
                drawCrop(context, current, area, edge, 0);
                return encodePixels(context.getImageData(0, 0, edge, edge).data);
            } catch { return null; }
        }
    };
    Object.defineProperty(window, '__gifaPlayback', { value: (action, value) => Object.hasOwn(operations, action) ? operations[action](value) : null });
    for (const name of ['loadstart', 'loadedmetadata']) {
        document.addEventListener(name, event => {
            if (event.target?.tagName === 'VIDEO' && event.target !== current) discover();
        }, true);
    }
    function start() {
        discover(); style();
        setInterval(() => {
            discover();
            if (!configured && current?.readyState >= 2) report('heartbeat');
            else if (compact || subtitles) report('subtitle', true);
        }, 700);
    }
    if (document.readyState === 'loading') window.addEventListener('DOMContentLoaded', start, { once: true });
    else start();
})();
