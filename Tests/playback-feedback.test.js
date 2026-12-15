'use strict';

const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { test } = require('node:test');
const vm = require('node:vm');

const bridge = readFileSync(join(__dirname, '..', 'Playback', 'VideoBridge.js'), 'utf8');

function events() {
    const listeners = new Map();
    return {
        addEventListener(name, callback) {
            if (!listeners.has(name)) listeners.set(name, new Set());
            listeners.get(name).add(callback);
        },
        removeEventListener(name, callback) { listeners.get(name)?.delete(callback); },
        emit(type, target = this) { for (const callback of listeners.get(type) ?? []) callback({ type, target }); }
    };
}

function fixture() {
    const messages = [], nodes = [];
    let rows = [], observer, tick, optionClicks = 0, loginRequired = false;
    function element() {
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
    }
    const captionRoot = {
        isConnected: true,
        querySelectorAll(selector) { return rows.filter(row => selector.includes(row.selector)); }
    };
    const option = { click() { optionClicks++; } };
    const tracks = { querySelector: selector => selector.includes('.bpx-state-active') ? null : option };
    const language = { querySelector: () => tracks };
    const loginNotice = {};
    const captionControl = { querySelector(selector) {
        if (selector.endsWith('-unlogin')) return loginRequired ? loginNotice : null;
        if (selector.includes('-language')) return language;
        if (selector.includes('-close-switch')) return {};
        return null;
    } };
    const shell = Object.assign(element(), { querySelector(selector) {
        if (selector.includes('subtitle-wrap')) return captionRoot;
        return selector === '.bpx-player-ctrl-subtitle' ? captionControl : null;
    } });
    const newVideo = () => Object.assign(element(), events(), {
        tagName: 'VIDEO', isConnected: true, parentElement: shell, closest: () => shell,
        getBoundingClientRect: () => ({ left: 0, top: 0, width: 1280, height: 720 }),
        readyState: 4, currentTime: 23, duration: 100, paused: true, textTracks: []
    });
    let video = newVideo();
    const document = Object.assign(events(), {
        title: 'synthetic playback', readyState: 'complete', head: element(), body: element(),
        querySelector: selector => selector.endsWith('video') ? video : null,
        querySelectorAll: () => nodes.filter(node => node.getAttribute('data-gifa-video') !== null || node.getAttribute('data-gifa-video-path') !== null),
        getElementById: id => nodes.find(node => node.isConnected && node.id === id) ?? null,
        createElement: element,
        createTreeWalker(row) {
            const parts = row.parts.slice();
            return { nextNode: () => parts.shift() };
        }
    });
    const window = { innerWidth: 1280, innerHeight: 720 };
    const location = new URL('https://www.bilibili.com/video/BV1KZ4y1Z7tJ/?p=1');
    vm.runInNewContext(bridge, {
        document, window, top: window, location, URL, URLSearchParams, performance: { now: () => 1000 },
        chrome: { webview: { postMessage: message => messages.push(message) } },
        Node: { TEXT_NODE: 3 }, NodeFilter: { SHOW_ELEMENT: 1, SHOW_TEXT: 4 }, getComputedStyle: () => ({ display: 'block', visibility: 'visible', objectFit: 'contain' }),
        MutationObserver: class {
            constructor(callback) { observer = this; this.callback = callback; }
            observe(node) { this.root = node; }
            disconnect() { this.root = null; }
        },
        setInterval: callback => { tick = callback; }
    });
    const command = window.__gifaPlayback;
    command('ready', { volume: .6, muted: true, rate: 1 });
    return {
        command, location, tick,
        get video() { return video; },
        get clicks() { return optionClicks; },
        get subtitle() { return messages.at(-1)?.subtitle; },
        get mirror() { return document.getElementById('gifa-native-caption'); },
        requireLogin() { loginRequired = true; },
        replaceVideo(beforeReport) {
            const prior = video;
            prior.isConnected = false;
            video = newVideo();
            beforeReport?.(prior);
            document.emit('loadstart', video);
        },
        cues(...next) { rows = next; if (observer?.root) observer.callback(); }
    };
}

function cue(textContent, { selector = '.bili-subtitle-x-subtitle-panel-text', visible = true, multiline = false } = {}) {
    return {
        textContent, selector, getClientRects: () => visible ? [{}] : [],
        querySelector: name => name === 'br' && multiline ? {} : null,
        parts: [{ nodeType: 3, nodeValue: '第一行' }, { nodeName: 'BR' }, { nodeType: 3, nodeValue: '第二行' }]
    };
}

test('compact keeps active web captions with projection off, and exit restores the original DOM', () => {
    const f = fixture();
    f.cues(cue('网页字幕'));
    f.command('compact', true);
    assert.equal(f.mirror.textContent, '网页字幕');
    assert.equal(f.subtitle, '');
    f.command('subtitles', true);
    assert.equal(f.subtitle, '网页字幕');
    f.command('compact', false);
    assert.equal(f.mirror, null);
    assert.equal(f.video.getAttribute('data-gifa-video'), null);
    assert.equal(f.subtitle, '网页字幕');
});

test('compact does not turn on unselected web captions or try a login-gated language', () => {
    const f = fixture();
    f.command('compact', true);
    f.tick();
    assert.equal(f.clicks, 0);
    assert.equal(f.mirror, null);
    f.requireLogin();
    f.command('subtitles', true);
    f.tick();
    assert.equal(f.clicks, 0);
    assert.equal(f.mirror, null);
    assert.equal(f.subtitle, '');
});

test('modern and legacy cues update while paused; hidden or stale text is cleared', () => {
    const f = fixture();
    f.command('compact', true);
    f.command('subtitles', true);
    f.cues(cue('第一行第二行', { multiline: true }), cue('旧版', { selector: '.bpx-player-subtitle-panel-text' }),
        cue('预览以外不显示', { visible: false }), cue('字幕样式测试'));
    assert.equal(f.subtitle, '第一行\n第二行\n旧版');
    f.video.seeking = true;
    f.video.emit('seeking');
    assert.equal(f.mirror.hidden, true);
    assert.equal(f.subtitle, '');
    f.video.seeking = false;
    f.video.emit('seeked');
    assert.equal(f.mirror.textContent, '第一行\n第二行\n旧版');
    f.cues();
    assert.equal(f.mirror.hidden, true);
    f.replaceVideo();
    assert.equal(f.video.getAttribute('data-gifa-video'), '');
    assert.equal(f.subtitle, '');
});

test('native cues remain native in compact and can be read by the separate projection', () => {
    const f = fixture();
    f.video.textTracks = [{ mode: 'showing', kind: 'captions', activeCues: [{ text: 'Native' }] }];
    f.command('compact', true);
    f.command('subtitles', true);
    assert.equal(f.subtitle, 'Native');
    assert.equal(f.mirror, null);
});

test('relative jumps clamp to the start and do not seek to the next part at the end', () => {
    const f = fixture();
    let position = 2;
    Object.defineProperty(f.video, 'currentTime', {
        get: () => position,
        set(value) {
            position = value;
            if (value >= f.video.duration) f.location.search = 'p=2';
        }
    });
    f.command('jump', -5);
    assert.equal(position, 0);
    f.command('jump', 5);
    assert.equal(position, 5);
    position = 97;
    f.command('jump', 5);
    assert.equal(position, 99);
    position = 99.5;
    f.command('jump', 5);
    assert.equal(position, 99.5);
    f.command('jump', -5);
    assert.equal(position, 94.5);
    position = 0;
    f.video.duration = .4;
    f.command('jump', 5);
    assert.ok(position > 0 && position < .4);
    assert.equal(f.location.search, '?p=1');
});

test('relative jumps ignore an unready or stale part and work again when the current part is ready', () => {
    const f = fixture();
    f.video.readyState = 1;
    f.command('jump', 5);
    assert.equal(f.video.currentTime, 23);
    f.video.readyState = 4;
    f.video.duration = Infinity;
    f.command('jump', 5);
    assert.equal(f.video.currentTime, 23);
    f.video.duration = 100;
    f.location.search = 'p=2';
    assert.equal(f.command('jump', -5), false);
    f.tick();
    assert.equal(f.command('jump', -5), false);
    assert.equal(f.video.currentTime, 23);
    f.replaceVideo(previous => {
        f.command('jump', 5);
        assert.equal(previous.currentTime, 23);
    });
    f.command('jump', 5);
    assert.equal(f.video.currentTime, 28);
    f.location.search = 'page=2&autoplay=1';
    f.command('jump', -5);
    assert.equal(f.video.currentTime, 23);
});

test('a reused video can jump once the next part has metadata', () => {
    const f = fixture();
    f.location.search = 'p=2';
    f.tick();
    assert.equal(f.command('jump', 5), false);
    f.video.emit('loadedmetadata');
    assert.equal(f.command('jump', 5), true);
    assert.equal(f.video.currentTime, 28);
});

test('the bridge still accepts an absolute resume position separately from relative jumps', () => {
    const f = fixture();
    f.command('restorePosition', 42);
    assert.equal(f.video.currentTime, 42);
});
