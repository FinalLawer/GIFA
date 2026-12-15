// Offline smoke tests for the embedded bridge. Run with node --test Tests/VideoBridge.js.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../Playback/VideoBridge.js'), 'utf8');

function fixture() {
    const nodes = [];
    const samples = [];
    const crops = [];
    const createElement = () => {
        const attrs = new Set(), events=new Map();
        const item = {
            attrs, setAttribute: key => attrs.add(key), removeAttribute: key => attrs.delete(key),
            addEventListener(k,f) {events.set(k,f)}, removeEventListener(k) {events.delete(k)}, fire(type){events.get(type)?.({type})},
            getContext: () => ({
                clearRect() {}, drawImage: (...args) => crops.push(args),
                getImageData: () => ({ data: new Uint8Array(8 * 8 * 4) })
            })
        };
        nodes.push(item);
        return item;
    };
    const makeVideo = () => Object.assign(createElement(), {
        parentElement: createElement(), closest: () => null, textTracks: [], isConnected: true, videoWidth: 1280, videoHeight: 720,
        getBoundingClientRect: () => ({ left:0, top:0, width:1920, height:1080 }),
        readyState: 4, currentTime: 42, duration: 100, paused: false,
        play() { this.paused = false; return Promise.resolve(); }, pause() { this.paused = true; }
    });
    let active = makeVideo();
    let tick;
    const document = {
        title: 'fixture', addEventListener() {}, head: { appendChild(item) { item.isConnected = true; } },
        getElementById: id => nodes.find(item => item.id === id), createElement,
        querySelector: selector => selector === 'video' ? active : null,
        querySelectorAll: selector => selector.includes('data-gifa-video') ? nodes.filter(n => n.attrs.size) : []
    };
    const location = new URL('https://www.bilibili.com/video/BV1xx411c7mD/');
    const window = { innerWidth:1920, innerHeight:1080 };
    vm.runInNewContext(source, {
        document, window, top: window, location, performance, btoa, URL, URLSearchParams,
        MutationObserver: class { observe() {} disconnect() {} },
        getComputedStyle: () => ({ visibility: 'visible', objectFit: 'contain' }),
        chrome: { webview: { postMessage: sample => samples.push(sample) } },
        setInterval(callback) { tick = callback; }
    });
    return {
        samples, crops, location, tick, command: window.__gifaPlayback, get video() { return active; },
        get css() { return document.getElementById('gifa-native-style').textContent; },
        replace() { active = makeVideo(); tick(); },
        nextPart() { active = makeVideo(); location.search = '?p=2'; tick(); }
    };
}

test('compact keeps only the active video through a part change and restores page styling', () => {
    const f = fixture();
    const original = f.css;
    const first = f.video;
    assert.equal(f.command('compact', true), true);
    assert.match(f.css, /object-fit:contain/);
    assert.match(f.css, /object-position:center/);
    assert.ok(first.attrs.has('data-gifa-video'));
    f.nextPart();
    assert.equal(first.attrs.size, 0);
    assert.equal(first.parentElement.attrs.size, 0);
    assert.ok(f.video.attrs.has('data-gifa-video'));
    assert.ok(f.video.parentElement.attrs.has('data-gifa-video-path'));
    assert.equal(f.samples.at(-1).url, f.location.href);
    f.command('compact', false);
    assert.equal(f.css, original);
    assert.equal(f.video.attrs.size, 0);
    assert.equal(f.video.parentElement.attrs.size, 0);
});

test('playback and frame sampling share the original video and source pixels in fullscreen', () => {
    const f = fixture();
    f.command('compact', true);
    f.command('toggle');
    assert.ok(f.video.paused);
    f.command('seek', 76);
    f.command('toggle');
    f.command('sample');
    assert.equal(f.samples.at(-1).playing, true);
    assert.equal(f.samples.at(-1).position, 76);
    const request = { generation: 1, url: f.location.href, width: 1280, height: 720,
        areas: [{ x: .25, y: .5, width: .125, height: .25, edge: 8 }] };
    assert.equal(typeof f.command('frameBatch', request), 'string');
    assert.deepEqual(f.crops[0], [f.video, 320, 360, 160, 180, 0, 0, 8, 8]);
    f.command('compact', false);
    assert.equal(f.command('frameBatch', request), null);
    assert.equal(f.crops.length, 1);
});


test('missing or cropped player rolls back instead of hiding the entire page', () => {
    const f = fixture();
    const before = f.css;
    f.video.isConnected = false;
    assert.equal(f.command('compact', true), false);
    f.video.isConnected = true;
    f.video.getBoundingClientRect = () => ({ left:20, top:10, width:900, height:500 });
    assert.equal(f.command('compact', true), false);
    assert.equal(f.css, before);
});
test('temporary and normal rate samples carry distinct revisions', () => {
    const f = fixture();
    for (const [rate, rateRevision] of [[2,11],[1,12]]) {
        f.command('preferences', { volume:1, rate, rateRevision });
        f.command('sample');
        assert.equal(f.samples.at(-1).rateRevision, rateRevision);
        assert.equal(f.samples.at(-1).rate, rate);
    }
});

test('a quality switch replaces the video without a URL change', () => {
    const f = fixture();
    const url = f.location.href;
    const first = f.video;
    assert.equal(f.command('compact', true), true);
    f.command('ready', { leanPage:false, muted:true, volume:0, rate:1, rateRevision:1 });
    const start = f.samples.length;
    f.replace();
    assert.deepEqual(f.samples.slice(start).map(sample => sample.kind), ['media']);
    assert.equal(f.samples.at(-1).url, url);
    assert.equal(first.attrs.size, 0);
    assert.ok(f.video.attrs.has('data-gifa-video'));
    f.video.getBoundingClientRect = () => ({ left:0, top:0, width:0, height:0 });
    assert.equal(f.command('compact', true), false);
    assert.equal(f.video.attrs.size, 0);
});

test('calibration reads a timestamped square even while paused, rejects stale media', () => {
    const f=fixture();
    f.command('pause');
    const request={url:f.location.href,width:1280,height:720,side:446};
    assert.equal(f.command('mapSample', request).time,42);
    assert.deepEqual(f.crops.at(-1).slice(1),[0,0,446,446,0,0,256,256]);
    f.video.seeking=true;
    assert.equal(f.command('mapSample',request),null);
    f.video.seeking=false;
    f.nextPart();
    assert.equal(f.command('mapSample',request),null);
});

test('follow captures paused media and only accepts a matching single-use rewind', () => {
    const f=fixture();
    f.command('pause');
    const args={url:f.location.href,width:1280,height:720,area:{x:-.01,y:0,width:.25,height:.4,edge:160}};
    const frame=f.command('followFrame',args);
    assert.equal(frame.time,42);
    assert.equal(frame.baseline,null);
    const both=f.command('followFrame',{...args,reference:{x:0,y:0,width:.25,height:.5,edge:160}});
    assert.ok(both.baseline && both.pixels);
    assert.deepEqual(f.crops.at(-1).slice(1),[0,0,320,360,0,0,160,160]);
    assert.equal(both.revision,frame.revision);
    const offer={url:args.url,stamp:frame.revision,time:21,deadline:Date.now()+3000};
    assert.equal(f.command('followReady',offer),true);
    assert.equal(f.command('followBack',{...offer,time:45}),false);
    assert.equal(f.command('followBack',{...offer,deadline:0}),false);
    assert.equal(f.video.currentTime,42);
    assert.equal(f.command('followBack',offer),true);
    assert.equal(f.video.currentTime,21);
    assert.equal(f.command('followReady',offer),false);
    assert.equal(f.video.paused,true);
    f.video.currentTime=42;
    assert.equal(f.command('followBack',offer),false);
    offer.stamp=f.command('followFrame',args).revision;
    f.replace();
    assert.equal(f.command('followBack',offer),false);
    offer.stamp=f.command('followFrame',args).revision;
    f.video.currentSrc='changed';
    assert.equal(f.command('followBack',offer),false);
    f.nextPart();
    assert.equal(f.command('followFrame',args),null);
    assert.equal(f.command('followBack',offer),false);
    assert.equal(f.video.currentTime,42);
});

test('same element part transition requires metadata, in either event order', () => {
    const f=fixture();
    const frame=()=>f.command('followFrame',{url:f.location.href,width:1280,height:720,area:{edge:160}});
    f.location.hash='#changed'; f.tick();
    assert.ok(frame());
    f.location.search='?p=2'; f.tick();
    assert.equal(frame(),null);
    f.video.fire('loadedmetadata');
    assert.ok(frame());
    f.location.search='?p=3';
    f.video.fire('loadedmetadata');
    f.tick();
    const stamp=frame().revision;
    const back=()=>f.command('followBack',{url:f.location.href,stamp,time:12,deadline:Date.now()+1500});
    f.video.seekable={length:1,start:()=>14,end:()=>60};
    assert.equal(back(),false);
    f.video.seekable=null;
    f.video.fire('seeking');
    assert.equal(back(),false);
});
