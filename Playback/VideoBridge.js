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
    let normalRate = null;
    let heldRate = null;
    let resumePlayback = null;
    let manualPlaybackPart = null;
    const reading = ['play', 'pause', 'playing', 'waiting', 'timeupdate', 'seeking', 'seeked', 'ended', 'ratechange', 'volumechange', 'loadstart', 'emptied', 'loadedmetadata', 'loadeddata', 'error', 'resize'];
    const playerShell = '.bpx-player-container,#bilibili-player';
    const rateOption = '.bpx-player-ctrl-playbackrate-menu-item[data-value]';
    const captionWrap = '.bpx-player-subtitle-wrap,.bilibili-player-video-subtitle';
    const captionLine = '[role="caption"],.bili-subtitle-x-subtitle-panel-text,.bpx-player-subtitle-panel-text,.bilibili-player-video-subtitle-item-text';
    const captionTrack = '.bpx-player-ctrl-subtitle-language-item[data-lan]:not([data-lan=""])';
    let captionRoot = null, compactCaption = null, captionActivation = null;
    const captionObserver = new MutationObserver(() => report('subtitle', true));
    const protectedUi = `${playerShell},.bpx-player-control-wrap,.bpx-player-control-bottom,.bili-mini-login,video`;
    const extraPanels = '.recommend-list-v1,.video-toolbar-container,.comment-container,.video-sections-container,.bili-video-card,.pop-live-small-mode,.fixed-sidenav-storage-component,.ad-report';
    // Keep Bilibili's original right column, multipart list and comments visible in every page mode.
    const preservedContent = '.right-container,#reco_list,#commentapp,.bili-comments,.video-sections-container,.video-pod,.recommend-list-v1';
    const leanMarker = 'data-gifa-lean-panel';
    let leanStyle = null;
    let leanPanels = new Set();
    let bearingSurface, bearingContext, lastBearingFrame;
    let positionSurface, positionContext;
    let reportedVideo, reportedSource, reportedPart, mediaRevision = 0;
    let bufferedBearing = null;
    try {
        if (typeof createBearingBuffer === 'function') bufferedBearing = createBearingBuffer(gifaBearingAtStart);
    } catch { /* Older WebView2 runtimes still use the current video frame. */ }

    function refreshLeanPanels() {
        if (!leanStyle) return;
        const shell = current?.closest(playerShell) || current?.parentElement;
        const next = new Set(shell ? [...document.querySelectorAll(extraPanels)].filter(panel =>
            !panel.closest(preservedContent) && !panel.contains(shell) && !shell.contains(panel) &&
            !panel.matches(protectedUi) && !panel.querySelector(protectedUi)) : []);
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
        // The modern Bilibili renderer uses <br>; innerText depends on the source being visible.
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
            // Compact mode intentionally hides the source with visibility, not display.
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

    function partKey(address = location) {
        const query = new URLSearchParams(address.search);
        const raw = query.get('p') ?? query.get('page');
        const part = /^\d+$/.test(raw) ? Number(raw) : 0;
        return `${address.pathname.replace(/\/$/, '')}?p=${Number.isSafeInteger(part) && part > 0 ? part : 1}`;
    }

    function enableWebCaptions() {
        if (!subtitles || !current?.isConnected || current.readyState < 2) return;
        const control = current.closest(playerShell)?.querySelector('.bpx-player-ctrl-subtitle');
        if (!control) return;
        const part = partKey();
        const src = current.currentSrc;
        if (captionActivation?.control === control && captionActivation.video === current &&
            captionActivation.part === part && captionActivation.src === src) return;
        const languages = control.querySelector('.bpx-player-ctrl-subtitle-language');
        const loginNotice = control.querySelector('.bpx-player-ctrl-subtitle-language-unlogin');
        // Bilibili builds hidden language buttons even for tracks that require login.
        if (!languages || getComputedStyle(languages).display === 'none' ||
            (loginNotice && getComputedStyle(loginNotice).display !== 'none')) return;
        const tracks = languages.querySelector('.bpx-player-ctrl-subtitle-major-inner');
        if (!tracks) return;
        const active = tracks.querySelector(`${captionTrack}.bpx-state-active`);
        const closed = control.querySelector('.bpx-player-ctrl-subtitle-close-switch[data-action="close"].bpx-state-active');
        const option = closed && !active && tracks.querySelector(`${captionTrack}:not(.bpx-state-disabled):not([aria-disabled="true"])`);
        if (!active && !option) return;
        // Keep the selected language, and don't fight a manual CC-off click during this part.
        captionActivation = { control, video: current, part, src };
        if (option) option.click();
    }

    function syncCaptions() {
        const ready = (compact || subtitles) && current?.isConnected && current.readyState >= 2 && !current.seeking && !current.ended;
        const dom = ready ? domCaptions() : '';
        // Chromium still draws native text tracks on the video; only copy the hidden DOM captions.
        if (compact) drawCompactCaption(dom);
        const next = subtitles && ready ? (dom || nativeCaptions()) : '';
        const changed = subtitle !== next;
        subtitle = next;
        return changed;
    }

    function report(kind, captionsOnly = false) {
        const now = performance.now();
        if (kind === 'timeupdate' && now - lastSent < 350) return;
        const captionsChanged = syncCaptions();
        if (captionsOnly && !captionsChanged) return;
        lastSent = now;
        const source = current?.currentSrc ?? '';
        const part = partKey();
        // The URL can switch to another part while the previous source is still playing.
        if (reportedVideo !== current || reportedSource !== source || kind === 'loadedmetadata') {
            reportedVideo = current;
            reportedSource = source;
            reportedPart = part;
            mediaRevision++;
        }
        const quality = current?.getVideoPlaybackQuality?.();
        chrome.webview.postMessage({ type: 'gifa-video', kind, url: location.href,
            title: document.title.slice(0, 256), ready: current?.readyState ?? 0,
            position: current?.currentTime || 0, duration: Number.isFinite(current?.duration) ? current.duration : 0,
            playing: !!current && !current.paused && !current.ended, ended: current?.ended === true, seeking: current?.seeking === true,
            volume: current?.volume ?? 0, muted: current?.muted ?? true, rate: current?.playbackRate ?? 1,
            width: current?.videoWidth ?? 0, height: current?.videoHeight ?? 0, error: current?.error?.code ?? 0,
            frames: quality?.totalVideoFrames ?? 0, dropped: quality?.droppedVideoFrames ?? 0, subtitle,
            mediaRevision, mediaMatchesPart: reportedPart === part });
    }

    const validRate = rate => Number.isFinite(rate) && rate >= 0.25 && rate <= 3;
    function restoreRate() {
        if (!current || normalRate === null) return;
        if (current.defaultPlaybackRate !== normalRate) current.defaultPlaybackRate = normalRate;
        const effective = heldRate ?? normalRate;
        if (current.playbackRate !== effective) current.playbackRate = effective;
    }

    // Media ratechange events are also fired for script/decoder resets. Only a click on an
    // actual speed menu option is a new preference; ordinary events use the saved rate.
    document.addEventListener('click', event => {
        if (!event.isTrusted || !configured || !current?.isConnected || heldRate !== null) return;
        const option = event.target?.closest?.(rateOption);
        if (!option || !current.closest(playerShell)?.contains(option)) return;
        const rate = Number(option.getAttribute('data-value'));
        if (!validRate(rate) || rate === normalRate) return;
        normalRate = rate;
        restoreRate();
        report('rate-selected');
    }, true);

    function cancelResumePlayback() {
        manualPlaybackPart = partKey();
        resumePlayback = null;
    }

    const playbackControl = 'video,.bpx-player-video-wrap,.bpx-player-video-perch,.bpx-player-ctrl-play,.bpx-player-progress,.bilibili-player-video-btn-start';
    function notePlaybackClick(event) {
        if (!event.isTrusted || !current?.isConnected) return;
        const control = event.target?.closest?.(playbackControl);
        if (control && current.closest(playerShell)?.contains(control)) cancelResumePlayback();
    }
    document.addEventListener('pointerdown', notePlaybackClick, true);
    document.addEventListener('click', notePlaybackClick, true);
    document.addEventListener('keydown', event => {
        if (event.isTrusted && current?.isConnected && ['Space', 'KeyK', 'MediaPlayPause', 'MediaPause'].includes(event.code) &&
            !event.target?.closest?.('input,textarea,select,button,[contenteditable="true"]')) cancelResumePlayback();
    }, true);
    document.addEventListener('visibilitychange', () => { if (document.hidden) resumePlayback = null; });

    function hasLoginPrompt() {
        // In compact mode the page's dialog can have layout without being visible.
        return !!first('.bili-mini-mask:not(.fade-leave-active)')?.getClientRects().length;
    }

    function checkResumePlayback(retry = false) {
        const pending = resumePlayback;
        if (!pending) return;
        const { video } = pending;
        if (video !== current || !video.isConnected || video.currentSrc !== pending.source || pending.part !== partKey() ||
            video.ended || video.error || document.hidden || performance.now() >= pending.expires) {
            resumePlayback = null;
            return;
        }
        if (video.seeking || video.readyState < 2) return;
        if (retry && video.paused && hasLoginPrompt()) {
            resumePlayback = null;
            report('resume-login');
            return;
        }
        const target = Number.isFinite(video.duration) && video.duration > 0
            ? Math.min(pending.position, Math.max(0, video.duration - 1)) : pending.position;
        const offset = video.currentTime - target;
        if (pending.landed === null && Math.abs(offset) <= .8) pending.landed = video.currentTime;
        if (pending.landed === null) return;
        if (!video.paused && video.currentTime - pending.landed >= .8) {
            resumePlayback = null;
            return;
        }
        // The page can pause during or just after the seek. Retry only near the saved point,
        // at most twice on the existing discovery tick; never try again during normal playback.
        if (retry && video.paused && offset >= -.8 && offset <= 1.5 && pending.retries < 2) {
            pending.retries++;
            video.play().catch(() => {});
        }
    }

    const onMedia = event => {
        if (['pause', 'waiting', 'seeking', 'ended', 'loadstart', 'emptied', 'error'].includes(event.type))
            bufferedBearing?.suspend();
        restoreRate();
        if (resumePlayback) {
            if (event.type === 'seeking') resumePlayback.landed = null;
            checkResumePlayback();
        }
        report(event.type);
    };

    function discover() {
        const found = find();
        const videoChanged = found !== current;
        const addressChanged = lastAddress !== location.href;
        if (videoChanged) {
            for (const name of reading) current?.removeEventListener(name, onMedia);
            current = found;
            for (const name of reading) current?.addEventListener(name, onMedia);
            if (compact) markCompactVideo();
        }
        restoreRate();
        watchCaptionRoot();
        enableWebCaptions();
        if (videoChanged) report('media');
        if (addressChanged) {
            lastAddress = location.href;
            if (manualPlaybackPart !== partKey()) manualPlaybackPart = null;
            report('navigation');
        }
        if (videoChanged || addressChanged) {
            bufferedBearing?.suspend();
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
          .bili-header, #biliMainHeader, .international-header { display:none !important; }
          html, body { background:#000 !important; }
          ${compact ? `html, body { overflow:hidden !important; }
          body * { visibility:hidden !important; }
          [data-gifa-video-path] { transform:none !important; contain:none !important; overflow:visible !important; }
          video[data-gifa-video] { visibility:visible !important; position:fixed !important; inset:0 !important; width:100vw !important; height:100vh !important;
             max-width:none !important; max-height:none !important; object-fit:contain !important; margin:0 !important; z-index:2147483646 !important; }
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

    function drawCrop(context, image, width, height, area, edge, top) {
        context.drawImage(image, area.x * width, area.y * height,
            area.width * width, area.height * height, 0, top, edge, edge);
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
        const position = video.currentTime;
        let preview = null;
        try { preview = bufferedBearing?.read(video, generation, request.dense === true, quality); }
        catch { bufferedBearing?.suspend(); }
        const epoch = preview?.epoch ?? 0;
        let ahead = null;
        if (preview?.frame) {
            const frame = preview.frame;
            try {
                if (frame.displayWidth === request.width && frame.displayHeight === request.height) {
                    const time = frame.timestamp / 1_000_000;
                    const pixels = bearingPixels(frame, request.width, request.height, areas, edge);
                    if (pixels) ahead = { time, pixels };
                }
            } finally { frame.close(); }
        }
        const coverage = request.coverage;
        let cached = false;
        if (epoch && epoch === request.epoch && Array.isArray(coverage) && coverage.length <= 288) {
            for (let index = 0; index + 1 < coverage.length; index += 2) {
                if (position >= coverage[index] && position < coverage[index + 1]) { cached = true; break; }
            }
        }
        let live = null;
        if (!cached) {
            const presented = (quality?.totalVideoFrames ?? 0) - (quality?.droppedVideoFrames ?? 0);
            const frame = presented > 0 ? presented : position;
            const media = video.currentSrc;
            const sameFrame = lastBearingFrame?.video === video && lastBearingFrame.media === media &&
                lastBearingFrame.url === request.url && lastBearingFrame.generation === generation &&
                lastBearingFrame.counted === (presented > 0) && lastBearingFrame.frame === frame;
            if (!sameFrame) {
                lastBearingFrame = { video, media, url: request.url, generation, counted: presented > 0, frame };
                live = bearingPixels(video, request.width, request.height, areas, edge);
            }
        }
        return epoch ? { position, epoch, cached, live, ahead } : live;
    }

    function positionFrame(request) {
        const video = current;
        if (!video?.isConnected || video.readyState < 2 || video.ended || video.seeking || document.hidden ||
            reportedVideo !== video || reportedSource !== video.currentSrc || reportedPart !== partKey() ||
            request?.url !== location.href || request.mediaRevision !== mediaRevision ||
            request.width !== video.videoWidth || request.height !== video.videoHeight) return null;
        const area = request.area;
        if (!area || ![area.x, area.y, area.width, area.height].every(Number.isFinite) ||
            area.x <= -.5 || area.y <= -.5 || area.x >= 1 || area.y >= 1 ||
            area.width <= 0 || area.height <= 0 || area.width > 1 || area.height > 2) return null;

        const time = video.currentTime;
        const edge = 212;
        try {
            if (!positionSurface) {
                positionSurface = document.createElement('canvas');
                positionSurface.width = positionSurface.height = edge;
                positionContext = positionSurface.getContext('2d', { willReadFrequently: true });
            }
            positionContext.clearRect(0, 0, edge, edge);
            drawCrop(positionContext, video, request.width, request.height, area, edge, 0);
            const rgba = positionContext.getImageData(0, 0, edge, edge).data;
            const gray = new Uint8Array(edge * edge);
            for (let i = 0, j = 0; i < gray.length; i++, j += 4)
                gray[i] = (77 * rgba[j] + 150 * rgba[j + 1] + 29 * rgba[j + 2]) >> 8;
            return { time, pixels: encodePixels(gray) };
        } catch {
            positionSurface = positionContext = null;
            return null;
        }
    }

    function bearingPixels(image, width, sourceHeight, areas, edge) {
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
            for (const [index, area] of areas.entries()) drawCrop(bearingContext, image, width, sourceHeight, area, edge, index * edge);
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
            resumePlayback = null;
            const part = partKey();
            if (!current?.isConnected || manualPlaybackPart === part) return;
            if (value.autoplay === false && !current.paused) current.pause();
            if (value.autoplay !== true) return;
            if (Number.isFinite(value.resumePosition) && value.resumePosition > .5) {
                resumePlayback = { video: current, part, source: current.currentSrc, position: value.resumePosition,
                    expires: performance.now() + 7000, landed: null, retries: 0 };
                checkResumePlayback();
            }
            if (current.paused && !hasLoginPrompt()) current.play().catch(() => {});
        },
        preferences(value) {
            if (validRate(value.rate)) normalRate = value.rate;
            heldRate = validRate(value.heldRate) ? value.heldRate : null;
            if (!current) return;
            current.volume = value.volume;
            current.muted = value.muted;
            restoreRate();
        },
        leanPage(value) { setLeanPage(value === true); },
        restorePosition: seekTo,
        seek(value) { cancelResumePlayback(); seekTo(value); },
        jump(value) {
            const video = current;
            if (!video?.isConnected || video.readyState < 2 || !Number.isFinite(value) || value === 0 ||
                !Number.isFinite(video.duration) || video.duration <= 0 || !Number.isFinite(video.currentTime) ||
                video !== find() || (lastAddress !== location.href && partKey(new URL(lastAddress)) !== partKey())) return;
            // Seeking to the exact duration can trigger Bilibili's autoplay for the next part.
            // Leave room before the end for a forward jump; normal playback can still finish.
            const limit = value > 0 ? video.duration - Math.min(1, video.duration / 2) : video.duration;
            const target = Math.max(0, Math.min(limit, video.currentTime + value));
            if (target === video.currentTime || (value > 0 && target < video.currentTime)) return;
            operations.seek(target);
        },
        toggle() { if (!current?.isConnected) return; if (current.paused) operations.play(); else operations.pause(); },
        pause() { cancelResumePlayback(); current?.pause(); },
        play() { cancelResumePlayback(); current?.play().catch(() => {}); },
        prepare() {
            if (!current?.paused || manualPlaybackPart === partKey() || hasLoginPrompt()) return;
            current.preload = 'auto';
            current.muted = true;
            current.play().catch(() => {});
        },
        compact(value) {
            if (compact === (value === true)) return;
            compact = value === true;
            if (!compact) {
                compactCaption?.remove();
                compactCaption = null;
            }
            markCompactVideo();
            style();
            watchCaptionRoot();
            report('subtitle', true);
        },
        subtitles(value) {
            if (subtitles === (value === true)) return;
            subtitles = value === true;
            if (!subtitles) captionActivation = null;
            watchCaptionRoot();
            enableWebCaptions();
            report('subtitle');
        },
        sample() { report('sample'); },
        frameBatch,
        positionFrame,
        frame(area) {
            if (!current || current.readyState < 2 || !area || !current.videoWidth || !current.videoHeight) return null;
            const edge = Math.max(8, Math.min(160, Number(area.edge) || 96));
            const surface = document.createElement('canvas'); surface.width = surface.height = edge;
            try {
                const context = surface.getContext('2d', { willReadFrequently: true });
                drawCrop(context, current, current.videoWidth, current.videoHeight, area, edge, 0);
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
            bufferedBearing?.expire();
            checkResumePlayback(true);
            if (!configured && current?.readyState >= 2) report('heartbeat');
            else if (compact || subtitles) report('subtitle', true);
        }, 700);
    }
    document.addEventListener('visibilitychange', () => { if (document.hidden) bufferedBearing?.suspend(); });
    if (document.readyState === 'loading') window.addEventListener('DOMContentLoaded', start, { once: true });
    else start();
})();
