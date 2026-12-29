'use strict';

const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { test } = require('node:test');
const vm = require('node:vm');

const bridge = readFileSync(join(__dirname, '..', 'Playback', 'VideoBridge.js'), 'utf8');
const base = 'https://www.bilibili.com/video/BV1KZ4y1Z7tJ/';

function events() {
    const listeners = new Map();
    return {
        addEventListener(name, callback) {
            if (!listeners.has(name)) listeners.set(name, new Set());
            listeners.get(name).add(callback);
        },
        removeEventListener(name, callback) { listeners.get(name)?.delete(callback); },
        emit(type, detail) { for (const callback of listeners.get(type) ?? []) callback({ type, target: this, ...detail }); }
    };
}

function fixture({ loginRequired = false, hasTrack = true, selected = false, bearing = null } = {}) {
    let rows = [], observer, tick, optionClicks = 0, now = 1000, loginPrompt = false;
    const messages = [];
    const nodes = [];
    const crops = [];
    const makeElement = () => {
        const attrs = new Map();
        const node = {
            isConnected: false, textContent: '', hidden: false,
            setAttribute(key, value) { attrs.set(key, value); },
            getAttribute(key) { return attrs.get(key) ?? null; },
            removeAttribute(key) { attrs.delete(key); },
            appendChild(child) { child.parentElement = this; child.isConnected = true; },
            remove() { this.isConnected = false; }
        };
        nodes.push(node);
        return node;
    };
    const captionRoot = {
        isConnected: true,
        querySelectorAll(selector) {
            return rows.filter(row => selector.includes(`.${row.className}`) || row.modern && selector.includes('[role="caption"]'));
        }
    };
    const languages = { display: loginRequired ? 'none' : 'block', querySelector: () => tracks };
    const loginNotice = { display: loginRequired ? 'block' : 'none' };
    const option = { click() { optionClicks++; selected = true; } };
    const tracks = { querySelector(selector) {
        return hasTrack && (!selector.includes('.bpx-state-active') || selected) ? option : null;
    } };
    const control = { querySelector(selector) {
        if (selector === '.bpx-player-ctrl-subtitle-language') return languages;
        if (selector === '.bpx-player-ctrl-subtitle-language-unlogin') return loginNotice;
        if (selector.includes('close-switch')) return !selected ? { display: 'none' } : null;
        return null;
    } };
    const shell = {
        ...makeElement(), contains: node => node.fromThisPlayer === true,
        querySelector(selector) {
            if (selector.includes('subtitle-wrap')) return captionRoot;
            if (selector === '.bpx-player-ctrl-subtitle') return control;
            return null;
        }
    };
    function newVideo() {
        return Object.assign(makeElement(), events(), {
            tagName: 'VIDEO', isConnected: true, parentElement: shell, closest: () => shell,
            readyState: 4, currentTime: 23, duration: 100, currentSrc: 'blob:one', paused: true,
            videoWidth: 1920, videoHeight: 1080,
            playbackRate: 1, defaultPlaybackRate: 1, textTracks: [], playCalls: 0,
            play() {
                this.playCalls++;
                if (this.rejectPlay) return Promise.reject(new Error('play blocked'));
                this.paused = false;
                this.emit('play');
                return Promise.resolve();
            },
            pause() { this.paused = true; this.emit('pause'); }
        });
    }
    let video = newVideo();
    const document = Object.assign(events(), {
        title: 'fixture', readyState: 'complete', head: makeElement(), body: makeElement(),
        querySelector(selector) {
            if (selector.endsWith('video')) return video;
            if (selector === '.bili-mini-mask:not(.fade-leave-active)') return { getClientRects: () => loginPrompt ? [{}] : [] };
            return null;
        },
        querySelectorAll() { return nodes.filter(node => node.getAttribute('data-gifa-video') !== null || node.getAttribute('data-gifa-video-path') !== null); },
        getElementById: id => nodes.find(node => node.isConnected && node.id === id) ?? null,
        createElement(tag) {
            const node = makeElement();
            if (tag === 'canvas') {
                node.getContext = () => ({
                    clearRect() {},
                    drawImage(image) { crops.push(image); },
                    getImageData(_x, _y, width, height) { return { data: new Uint8Array(width * height * 4) }; }
                });
            }
            return node;
        },
        createTreeWalker(row) {
            const parts = row.parts;
            return { nextNode: () => parts.shift() };
        }
    });
    const window = {};
    const location = new URL(`${base}?p=1`);
    vm.runInNewContext(bridge, {
        document, window, top: window, location, URL, URLSearchParams, performance: { now: () => now },
        btoa, gifaBearingAtStart: true, createBearingBuffer: bearing ? () => bearing : undefined,
        chrome: { webview: { postMessage: message => messages.push(message) } },
        Node: { TEXT_NODE: 3 }, NodeFilter: { SHOW_ELEMENT: 1, SHOW_TEXT: 4 },
        getComputedStyle: node => ({ display: node.display ?? 'block' }),
        MutationObserver: class {
            constructor(callback) { observer = this; this.callback = callback; }
            observe(node) { this.root = node; }
            disconnect() { this.root = null; }
        },
        setInterval: callback => { tick = callback; }
    });
    const command = window.__gifaPlayback;
    command('ready', { volume: .6, muted: true, rate: 1.5 });
    return {
        command, messages, tick, location, crops,
        advance(ms = 700) { now += ms; tick(); },
        setHidden(hidden) { document.hidden = hidden; document.emit('visibilitychange'); },
        setLoginPrompt(active) { loginPrompt = active; },
        pagePause(trusted = true) {
            const control = { fromThisPlayer: true };
            document.emit('click', { isTrusted: trusted, target: { closest: selector =>
                selector.split(',').includes('.bpx-player-ctrl-play') ? control : null } });
            video.pause();
        },
        get video() { return video; },
        get clicks() { return optionClicks; },
        get subtitle() { return messages.at(-1)?.subtitle; },
        get mirror() { return document.getElementById('gifa-native-caption'); },
        get pageStyle() { return document.getElementById('gifa-native-style')?.textContent ?? ''; },
        replaceVideo() {
            video.isConnected = false;
            video = newVideo();
            document.emit('loadstart', { target: video });
        },
        selectRate(value, { trusted = true, fromThisPlayer = true } = {}) {
            const item = { fromThisPlayer, getAttribute: name => name === 'data-value' ? value : null };
            document.emit('click', { isTrusted: trusted, target: { closest: selector =>
                selector === '.bpx-player-ctrl-playbackrate-menu-item[data-value]' ? item : null } });
        },
        closeCaptions() { selected = false; },
        unlock() { languages.display = 'block'; loginNotice.display = 'none'; },
        cues(...next) { rows = next; if (observer?.root) observer.callback(); }
    };
}

test('bearing cache reads a shared future atlas without recapturing the current frame', () => {
    let closed = 0, suspended = 0;
    const frame = { displayWidth: 1920, displayHeight: 1080, timestamp: 23_400_000, close() { closed++; } };
    const f = fixture({
        bearing: { read: () => ({ epoch: 1, frame }), suspend() { suspended++; }, expire() {} }
    });
    f.video.play();
    const request = {
        url: f.location.href, width: 1920, height: 1080, generation: 4,
        epoch: 1, coverage: [22.9, 23.1],
        areas: [
            { x: .1, y: .1, width: .09, height: .16, edge: 96 },
            { x: .05, y: .05, width: .2, height: .36, edge: 96 }
        ]
    };
    const hit = f.command('frameBatch', request);
    assert.equal(hit.cached, true);
    assert.equal(hit.live, null);
    assert.equal(hit.ahead.time, 23.4);
    assert.equal(hit.ahead.pixels.length, 96 * 96 * 4 * 2 / 3 * 4);
    assert.deepEqual(f.crops, [frame, frame]);
    assert.equal(closed, 1);

    const miss = f.command('frameBatch', { ...request, epoch: 0 });
    assert.equal(miss.cached, false);
    assert.equal(typeof miss.live, 'string');
    assert.deepEqual(f.crops.slice(-2), [f.video, f.video]);
    f.video.seeking = true;
    f.video.emit('seeking');
    assert.ok(suspended > 0);
    assert.equal(f.command('frameBatch', request), null);
});

test('bearing still reads and deduplicates live frames when no buffered decoder is available', () => {
    const f = fixture();
    f.video.play();
    const request = {
        url: f.location.href, width: 1920, height: 1080, generation: 1,
        epoch: 1, coverage: [22, 24], areas: [{ x: .1, y: .1, width: .09, height: .16, edge: 96 }]
    };
    assert.equal(typeof f.command('frameBatch', request), 'string');
    assert.equal(f.command('frameBatch', request), null);
    assert.deepEqual(f.crops, [f.video]);
});

test('the position marker reads the current frame without starting the bearing decoder', () => {
    let reads = 0;
    const f = fixture({
        bearing: { read() { reads++; }, suspend() {}, expire() {} }
    });
    const request = () => ({
        url: f.location.href, width: 1920, height: 1080,
        mediaRevision: f.messages.at(-1).mediaRevision,
        area: { x: .05, y: .01, width: .22, height: .39 }
    });
    const paused = f.command('positionFrame', request());
    assert.equal(paused.time, 23);
    assert.equal(paused.pixels.length, Math.ceil(212 * 212 / 3) * 4);
    assert.deepEqual(f.crops, [f.video]);

    f.video.play();
    f.video.seeking = true;
    assert.equal(f.command('positionFrame', request()), null);
    f.video.seeking = false;
    f.setHidden(true);
    assert.equal(f.command('positionFrame', request()), null);
    f.setHidden(false);

    f.location.search = 'p=2';
    f.advance();
    assert.equal(f.messages.at(-1).mediaMatchesPart, false);
    const stale = request();
    assert.equal(f.command('positionFrame', stale), null);
    f.video.currentSrc = 'blob:two';
    f.video.currentTime = 3;
    f.video.emit('loadedmetadata');
    assert.equal(f.command('positionFrame', stale), null);
    assert.equal(f.command('positionFrame', request()).time, 3);
    assert.deepEqual(f.crops, [f.video, f.video]);
    assert.equal(reads, 0);
});

function cue(textContent, { legacy = false, visible = true, multiline = false } = {}) {
    return {
        textContent, modern: !legacy,
        className: legacy ? 'bpx-player-subtitle-panel-text' : 'bili-subtitle-x-subtitle-panel-text',
        getClientRects: () => visible ? [{}] : [],
        querySelector: selector => selector === 'br' && multiline ? {} : null,
        get parts() {
            return [{ nodeType: 3, nodeValue: '第一行' }, { nodeName: 'BR' }, { nodeType: 3, nodeValue: '第二行' }];
        }
    };
}

test('normal and lightweight rendering preserve the original right column, parts and comments', () => {
    const f = fixture();
    for (const selector of ['.right-container', '#reco_list', '#commentapp', '.bili-comments', '.video-sections-container', '.video-pod', '.recommend-list-v1'])
        assert.ok(!f.pageStyle.includes(selector), `${selector} must not be hidden by the base page style`);
    const preserved = bridge.match(/const preservedContent = '([^']+)'/)?.[1] ?? '';
    for (const selector of ['.right-container', '#reco_list', '#commentapp', '.bili-comments', '.video-sections-container', '.video-pod', '.recommend-list-v1'])
        assert.ok(preserved.split(',').includes(selector), `${selector} must also be excluded from lightweight hiding`);
    assert.ok(bridge.includes('!panel.closest(preservedContent)'));
    f.command('leanPage', true);
    assert.ok(!f.pageStyle.includes('.right-container'));
});

test('the saved rate survives script resets, source changes, and replacement video elements', () => {
    const f = fixture();
    assert.equal(f.video.defaultPlaybackRate, 1.5);
    f.video.playbackRate = f.video.defaultPlaybackRate = 1;
    f.video.emit('ratechange');
    assert.equal(f.video.playbackRate, 1.5);
    assert.equal(f.video.defaultPlaybackRate, 1.5);
    f.location.search = 'p=2';
    f.video.currentSrc = 'blob:two';
    f.video.playbackRate = 1;
    f.video.emit('loadedmetadata');
    assert.equal(f.video.playbackRate, 1.5);
    f.replaceVideo();
    assert.equal(f.video.playbackRate, 1.5);
    assert.ok(!f.messages.some(message => message.kind === 'rate-selected'));
});

test('only a trusted selection in the active player changes the normal speed; hold remains temporary', () => {
    const f = fixture();
    f.selectRate('1', { trusted: false });
    f.selectRate('1', { fromThisPlayer: false });
    assert.equal(f.video.playbackRate, 1.5);
    f.selectRate('0.75');
    assert.equal(f.messages.at(-1).kind, 'rate-selected');
    assert.equal(f.video.defaultPlaybackRate, .75);
    f.command('preferences', { volume: .6, muted: true, rate: .75, heldRate: 2.5 });
    f.selectRate('1');
    f.location.search = 'p=2';
    f.replaceVideo();
    assert.equal(f.video.defaultPlaybackRate, .75);
    assert.equal(f.video.playbackRate, 2.5);
    f.command('preferences', { volume: .6, muted: true, rate: .75, heldRate: null });
    assert.equal(f.video.playbackRate, .75);
    assert.equal(f.messages.filter(message => message.kind === 'rate-selected').length, 1);
});

test('compact mode keeps modern web captions independently of the desktop projection', () => {
    const f = fixture({ selected: true });
    f.cues(cue('网页字幕'));
    f.command('compact', true);
    assert.equal(f.mirror.textContent, '网页字幕');
    assert.equal(f.mirror.hidden, false);
    assert.equal(f.subtitle, '');
    f.command('subtitles', true);
    assert.equal(f.subtitle, '网页字幕');
    assert.equal(f.clicks, 0);
    f.command('compact', false);
    assert.equal(f.mirror, null);
    assert.equal(f.subtitle, '网页字幕');
    f.command('subtitles', false);
    assert.equal(f.subtitle, '');
});

test('entering compact mode does not enable web captions or require the projection to update them', () => {
    const f = fixture();
    f.command('compact', true);
    f.advance();
    assert.equal(f.clicks, 0);
    assert.equal(f.mirror, null);
    f.cues(cue('字幕由网页显示'));
    assert.equal(f.mirror.textContent, '字幕由网页显示');
    assert.equal(f.subtitle, '');
    f.cues();
    assert.equal(f.mirror.hidden, true);
    assert.equal(f.clicks, 0);
});

test('short and multiline captions update while paused; previews, hidden text, and stale seeks do not project', () => {
    const f = fixture({ selected: true });
    f.command('compact', true);
    f.command('subtitles', true);
    f.cues(cue('第一行第二行', { multiline: true }), cue('旧版兼容', { legacy: true }), cue('字幕样式测试'), cue('不可见', { visible: false }));
    const text = '第一行\n第二行\n旧版兼容';
    assert.equal(f.subtitle, text);
    assert.equal(f.mirror.textContent, text);
    f.video.seeking = true;
    f.video.emit('seeking');
    assert.equal(f.subtitle, '');
    assert.equal(f.mirror.hidden, true);
    f.video.seeking = false;
    f.video.emit('seeked');
    assert.equal(f.subtitle, text);
    f.cues();
    assert.equal(f.subtitle, '');
    assert.equal(f.mirror.hidden, true);
});

test('showing native tracks can project without duplicating their text in the compact video', () => {
    const f = fixture({ hasTrack: false });
    f.video.textTracks = [{ mode: 'showing', kind: 'captions', activeCues: [{ text: 'Native' }] }];
    f.command('compact', true);
    f.command('subtitles', true);
    assert.equal(f.subtitle, 'Native');
    assert.equal(f.mirror, null);
    assert.equal(f.clicks, 0);
});

test('projection only enables an available CC track once per part, respecting the login gate and manual choice', () => {
    const f = fixture({ loginRequired: true });
    f.command('subtitles', true);
    f.tick();
    assert.equal(f.clicks, 0);
    f.unlock();
    f.tick();
    assert.equal(f.clicks, 1);
    f.closeCaptions();
    f.tick();
    assert.equal(f.clicks, 1);
    f.location.search = 'p=2';
    f.tick();
    assert.equal(f.clicks, 2);
    f.command('subtitles', false);
    f.location.search = 'p=3';
    f.tick();
    assert.equal(f.clicks, 2);
});

test('relative jumps work at the start without seeking to the end and triggering the next part', () => {
    const f = fixture();
    let at = 2;
    Object.defineProperty(f.video, 'currentTime', {
        get: () => at,
        set(value) {
            at = value;
            if (value >= f.video.duration) f.location.search = 'p=2'; // Simulate Bilibili autoplay on ended.
        }
    });
    f.command('jump', -5);
    assert.equal(at, 0);
    f.command('jump', 5);
    assert.equal(at, 5);
    at = 97;
    f.command('jump', 5);
    assert.equal(at, 99);
    assert.equal(f.location.search, '?p=1');
    at = 99.5;
    f.command('jump', 5);
    assert.equal(at, 99.5); // A forward jump cannot go backwards to the safe limit.
    f.command('jump', -5);
    assert.equal(at, 94.5);
    at = 0;
    f.video.duration = .4;
    f.command('jump', 5);
    assert.ok(at > 0 && at < .4);
    assert.equal(f.location.search, '?p=1');
});

test('relative jumps never seek an unready or stale part', () => {
    const f = fixture();
    f.video.readyState = 1;
    f.command('jump', -5);
    f.command('jump', 5);
    assert.equal(f.video.currentTime, 23);
    f.video.readyState = 4;
    f.video.duration = Infinity;
    f.command('jump', 5);
    assert.equal(f.video.currentTime, 23);
    f.video.duration = 100;
    f.location.search = 'p=2';
    f.command('jump', 5);
    assert.equal(f.video.currentTime, 23);
    f.replaceVideo();
    f.command('jump', 5);
    assert.equal(f.video.currentTime, 28);
    f.location.search = 'page=2&autoplay=1'; // Query-only changes that preserve the part are allowed.
    f.command('jump', -5);
    assert.equal(f.video.currentTime, 23);
});

const resumeAt = { volume: .6, muted: true, rate: 1.5, autoplay: true, resumePosition: 30 };

function landAtResume(f) {
    f.video.seeking = true;
    f.video.emit('seeking');
    f.command('restorePosition', resumeAt.resumePosition);
    f.video.seeking = false;
    f.video.emit('seeked');
}

test('a pause just after reaching the saved position recovers; normal playback is not policed', () => {
    const f = fixture();
    f.command('ready', resumeAt);
    landAtResume(f);
    f.video.currentTime += .25;
    f.pagePause(false); // The page script, not a user, interrupted the seek.
    f.location.search = 'p=1&autoplay=1'; // Tracking/query changes alone are not a new part.
    f.advance();
    assert.equal(f.video.playCalls, 2);
    assert.equal(f.video.paused, false);
    assert.equal(f.video.currentTime, 30.25);
    f.video.currentTime += 1;
    f.video.emit('timeupdate');
    f.video.pause();
    f.advance();
    assert.equal(f.video.playCalls, 2);
    assert.equal(f.video.paused, true);
});

test('resume retries only at a settled position and stops after two tries if playback is rejected', () => {
    const f = fixture();
    f.video.rejectPlay = true;
    f.command('ready', resumeAt);
    f.advance();
    assert.equal(f.video.playCalls, 1); // position is not restored yet
    f.video.seeking = true;
    f.command('restorePosition', 30);
    f.advance();
    assert.equal(f.video.playCalls, 1);
    f.video.seeking = false;
    for (let i = 0; i < 4; i++) f.advance();
    assert.equal(f.video.playCalls, 3);
    assert.equal(f.video.paused, true);
});

test('explicit pause or seek before recovery, and loads requesting pause, do not start playback', () => {
    for (const action of [f => f.command('toggle'), f => f.pagePause(), f => f.command('seek', 31)]) {
        const f = fixture();
        f.command('ready', resumeAt);
        landAtResume(f);
        action(f);
        f.video.pause();
        f.advance();
        assert.equal(f.video.playCalls, 1);
        assert.equal(f.video.paused, true);
    }
    const pausedLoad = fixture();
    pausedLoad.video.paused = false; // The page ignored the non-autoplay URL.
    pausedLoad.command('ready', { ...resumeAt, autoplay: false });
    landAtResume(pausedLoad);
    pausedLoad.advance();
    assert.equal(pausedLoad.video.playCalls, 0);
    assert.equal(pausedLoad.video.paused, true);

    const plainLoad = fixture();
    plainLoad.command('ready', { ...resumeAt, resumePosition: 0 });
    plainLoad.video.pause();
    plainLoad.advance();
    assert.equal(plainLoad.video.playCalls, 1);
    assert.equal(plainLoad.video.paused, true);
});

test('a Bilibili login prompt parks automatic resume without dismissing the prompt or trying to play', () => {
    const f = fixture();
    f.command('ready', resumeAt);
    landAtResume(f);
    f.video.pause();
    f.setLoginPrompt(true);
    f.advance();
    assert.equal(f.messages.at(-1).kind, 'resume-login');
    assert.equal(f.video.playCalls, 1);
    f.setLoginPrompt(false);
    f.advance();
    assert.equal(f.video.playCalls, 1); // Let the website or viewer play after handling the prompt.
    assert.equal(f.video.paused, true);

    const blockedOnOpen = fixture();
    blockedOnOpen.setLoginPrompt(true);
    blockedOnOpen.command('prepare');
    blockedOnOpen.command('ready', resumeAt);
    blockedOnOpen.advance();
    assert.equal(blockedOnOpen.messages.at(-1).kind, 'resume-login');
    assert.equal(blockedOnOpen.video.playCalls, 0);
});

test('resume does not leak into another part, media source, hidden view, or expired window', () => {
    for (const endResume of [
        f => { f.location.search = 'p=2'; },
        f => { f.video.currentSrc = 'blob:two'; },
        f => { f.replaceVideo(); f.video.currentTime = 30; },
        f => { f.setHidden(true); f.setHidden(false); },
        f => { f.video.ended = true; },
        f => { f.advance(7100); }
    ]) {
        const f = fixture();
        f.command('ready', resumeAt);
        landAtResume(f);
        f.video.pause();
        const video = f.video;
        endResume(f);
        f.advance();
        assert.equal(video.playCalls, 1);
        assert.equal(f.video.paused, true);
    }
});
