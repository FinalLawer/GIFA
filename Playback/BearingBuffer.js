function createBearingBuffer(captureAtStart) {
    'use strict';
    if (typeof VideoDecoder !== 'function' || typeof EncodedVideoChunk !== 'function' ||
        typeof MediaSource !== 'function' || typeof SourceBuffer !== 'function') return null;

    const second = 1_000_000; // WebCodecs timestamps are in microseconds.
    const byteLimit = 24 * 1024 * 1024;
    const decodeMargin = 200_000; // Allow reordered AVC frames just past the preview horizon.
    const maxSampleDelay = 50_000; // A skipped picture must have a decoded successor within 50 ms.
    const readyLimit = 3;
    const sources = new WeakMap();
    const buffers = new WeakMap();
    const urls = new Map();
    let fragments = [];
    let bytesHeld = 0;
    let captureUntil = captureAtStart ? performance.now() + 8000 : 0;
    let serial = 0;
    let session = null;

    function* boxes(view, start = 0, end = view.byteLength) {
        while (start < end) {
            if (end - start < 8) throw new RangeError('Incomplete MP4 box');
            let size = view.getUint32(start);
            const type = fourcc(view, start + 4);
            let header = 8;
            if (size === 1) { size = Number(view.getBigUint64(start + 8)); header = 16; }
            if (size === 0) size = end - start;
            if (size < header || size > end - start) throw new RangeError('Incomplete MP4 box');
            yield { type, start, data: start + header, end: start + size };
            start += size;
        }
    }

    const fourcc = (view, at) => String.fromCharCode(
        view.getUint8(at), view.getUint8(at + 1), view.getUint8(at + 2), view.getUint8(at + 3));

    function child(view, box, type, skip = 0) {
        if (!box) return null;
        for (const item of boxes(view, box.data + skip, box.end)) if (item.type === type) return item;
        return null;
    }

    function editOffset(view, track, scale) {
        const edit = child(view, child(view, track, 'edts'), 'elst');
        if (!edit || view.getUint32(edit.data + 4) === 0) return 0;
        // MSE supports a single rate-one edit. Its media time is the origin of the presentation timeline.
        const version = view.getUint8(edit.data);
        const start = edit.data + (version === 1 ? 16 : 12);
        const rate = start + (version === 1 ? 8 : 4);
        if (version > 1 || view.getUint32(edit.data + 4) !== 1 || rate + 4 > edit.end ||
            view.getUint32(rate) !== 0x00010000) return null;
        const origin = version === 1 ? Number(view.getBigInt64(start)) : view.getInt32(start);
        return Number.isSafeInteger(origin) && origin >= 0 ? -origin / scale : null;
    }

    function readInit(view, moov) {
        for (const track of boxes(view, moov.data, moov.end)) {
            if (track.type !== 'trak') continue;
            const mdia = child(view, track, 'mdia');
            const minf = child(view, mdia, 'minf');
            const stsd = child(view, child(view, minf, 'stbl'), 'stsd');
            const avc = child(view, stsd, 'avc1', 8) ?? child(view, stsd, 'avc3', 8);
            const config = child(view, avc, 'avcC', 78);
            const tkhd = child(view, track, 'tkhd');
            const mdhd = child(view, mdia, 'mdhd');
            if (!config || !tkhd || !mdhd || config.end - config.data < 7) continue;
            const field = box => box.data + (view.getUint8(box.data) === 1 ? 20 : 12);
            const id = view.getUint32(field(tkhd));
            const scale = view.getUint32(field(mdhd));
            if (!id || !scale || config.end - config.data > 8192) continue;
            const edit = editOffset(view, track, scale);
            if (edit === null) continue;
            const description = new Uint8Array(view.buffer, view.byteOffset + config.data, config.end - config.data).slice();
            const profile = Array.from(description.subarray(1, 4), b => b.toString(16).padStart(2, '0')).join('');
            const mvex = child(view, moov, 'mvex');
            let defaults = { duration: 0, size: 0, flags: 0 };
            if (mvex) {
                for (const box of boxes(view, mvex.data, mvex.end)) {
                    if (box.type !== 'trex' || view.getUint32(box.data + 4) !== id) continue;
                    defaults = {
                        duration: view.getUint32(box.data + 12),
                        size: view.getUint32(box.data + 16),
                        flags: view.getUint32(box.data + 20)
                    };
                    break;
                }
            }
            const nalLength = (description[4] & 3) + 1;
            return { id, scale, edit, defaults, nalLength, config: { codec: `${avc.type}.${profile}`, description } };
        }
        return null;
    }

    function readFragment(view, moof, mdat, init, offset) {
        const traf = child(view, moof, 'traf');
        const tfhd = child(view, traf, 'tfhd');
        const tfdt = child(view, traf, 'tfdt');
        if (!tfhd || !tfdt || view.getUint32(tfhd.data + 4) !== init.id) return null;
        const headerFlags = view.getUint32(tfhd.data) & 0xffffff;
        let at = tfhd.data + 8;
        const base = headerFlags & 1 ? Number(view.getBigUint64(at)) : moof.start;
        if (headerFlags & 1) at += 8;
        if (headerFlags & 2) {
            if (view.getUint32(at) !== 1) return null;
            at += 4;
        }
        const durationDefault = headerFlags & 8 ? view.getUint32(at) : init.defaults.duration;
        if (headerFlags & 8) at += 4;
        const sizeDefault = headerFlags & 16 ? view.getUint32(at) : init.defaults.size;
        if (headerFlags & 16) at += 4;
        const flagsDefault = headerFlags & 32 ? view.getUint32(at) : init.defaults.flags;
        let dts = view.getUint8(tfdt.data) === 1 ? Number(view.getBigUint64(tfdt.data + 4)) : view.getUint32(tfdt.data + 4);
        let cursor = mdat.data;
        let start = Infinity, end = -Infinity;
        const chunks = [];
        for (const run of boxes(view, traf.data, traf.end)) {
            if (run.type !== 'trun') continue;
            const header = view.getUint32(run.data);
            const count = view.getUint32(run.data + 4);
            if (count > 900 - chunks.length) return null;
            at = run.data + 8;
            if (header & 1) {
                cursor = base + view.getInt32(at);
                at += 4;
            }
            let firstFlags = flagsDefault;
            if (header & 4) { firstFlags = view.getUint32(at); at += 4; }
            for (let index = 0; index < count; index++) {
                const duration = header & 0x100 ? view.getUint32(at) : durationDefault;
                if (header & 0x100) at += 4;
                const size = header & 0x200 ? view.getUint32(at) : sizeDefault;
                if (header & 0x200) at += 4;
                const flags = header & 0x400 ? view.getUint32(at) : index === 0 ? firstFlags : flagsDefault;
                if (header & 0x400) at += 4;
                const cts = header & 0x800 ? (header >>> 24 ? view.getInt32(at) : view.getUint32(at)) : 0;
                if (header & 0x800) at += 4;
                if (at > run.end || !duration || !size || cursor < mdat.data || cursor + size > mdat.end) return null;
                const timestamp = Math.round((offset + init.edit + (dts + cts) / init.scale) * second);
                const length = Math.round(duration / init.scale * second);
                if (!Number.isSafeInteger(timestamp) || length <= 0) return null;
                chunks.push({
                    at: cursor, size, timestamp, length,
                    key: !(flags & 0x10000) && (flags >>> 24 & 3) !== 1,
                    isReference: (flags >>> 22 & 3) === 1
                });
                start = Math.min(start, timestamp);
                end = Math.max(end, timestamp + length);
                cursor += size;
                dts += duration;
            }
        }
        return chunks[0]?.key ? { chunks, start, end } : null;
    }

    function media(source) {
        let record = sources.get(source);
        if (!record) sources.set(source, record = { video: null });
        return record;
    }

    function forget(predicate) {
        fragments = fragments.filter(fragment => {
            if (!predicate(fragment)) return true;
            bytesHeld -= fragment.bytes.byteLength;
            return false;
        });
    }

    function recordAppend(track, input, offset, first, last) {
        const inputLength = input.byteLength;
        if (inputLength < 8 || inputLength > byteLimit) return;
        const data = ArrayBuffer.isView(input)
            ? new Uint8Array(input.buffer, input.byteOffset, inputLength) : new Uint8Array(input);
        const view = new DataView(data.buffer, data.byteOffset, data.byteLength);
        const top = [];
        for (const box of boxes(view)) {
            if (top.length === 64) return;
            top.push(box);
        }
        const moov = top.find(box => box.type === 'moov');
        if (moov) {
            track.init = readInit(view, moov);
            forget(fragment => fragment.track === track);
        }
        if (!track.init || captureUntil <= performance.now() || (session && session.track !== track)) return;
        for (let index = 0; index < top.length - 1; index++) {
            const moof = top[index], mdat = top[index + 1];
            if (moof.type !== 'moof' || mdat.type !== 'mdat') continue;
            const fragment = readFragment(view, moof, mdat, track.init, offset);
            if (!fragment || fragment.end <= first || fragment.start >= last) continue;
            fragment.start = Math.max(fragment.start, first);
            fragment.end = Math.min(fragment.end, last);
            const position = session ? session.video.currentTime * second : 0;
            if (fragment.end <= position - second / 2) continue;
            if (fragments.some(old => old.track === track && old.start === fragment.start && old.end === fragment.end)) continue;
            // Retain only the bytes containing the encoded video samples.
            const length = mdat.end - mdat.data;
            while (fragments.length && (fragments.length >= 32 || bytesHeld + length > byteLimit)) {
                const farthest = fragments.at(-1);
                if (farthest.start < fragment.start) break;
                bytesHeld -= fragments.pop().bytes.byteLength;
            }
            if (bytesHeld + length > byteLimit || fragments.length >= 32) continue;
            const bytes = data.slice(mdat.data, mdat.end);
            for (const chunk of fragment.chunks) chunk.at -= mdat.data;
            fragments.push({ ...fragment, track, bytes });
            fragments.sort((a, b) => a.start - b.start);
            bytesHeld += bytes.byteLength;
        }
    }

    const newUrl = URL.createObjectURL;
    const addBuffer = MediaSource.prototype.addSourceBuffer;
    const removeBuffer = MediaSource.prototype.removeSourceBuffer;
    const append = SourceBuffer.prototype.appendBuffer;
    const changeType = SourceBuffer.prototype.changeType;
    if (typeof newUrl !== 'function' || typeof addBuffer !== 'function' || typeof append !== 'function') return null;

    URL.createObjectURL = function (source) {
        const url = newUrl.apply(this, arguments);
        if (source instanceof MediaSource) {
            urls.set(url, media(source));
            if (urls.size > 16) urls.delete(urls.keys().next().value);
        }
        return url;
    };
    MediaSource.prototype.addSourceBuffer = function (type) {
        const buffer = addBuffer.apply(this, arguments);
        if (typeof type === 'string' && /^video\/mp4(?:\s*;|$)/i.test(type)) {
            const record = media(this);
            const track = { init: null };
            if (record.video) forget(fragment => fragment.track === record.video);
            record.video = track;
            buffers.set(buffer, track);
        }
        return buffer;
    };
    if (removeBuffer) MediaSource.prototype.removeSourceBuffer = function (buffer) {
        removeBuffer.apply(this, arguments);
        const record = sources.get(this), track = buffers.get(buffer);
        if (track && record?.video === track) record.video = null;
        if (track) forget(fragment => fragment.track === track);
        buffers.delete(buffer);
    };
    if (changeType) SourceBuffer.prototype.changeType = function () {
        changeType.apply(this, arguments);
        const track = buffers.get(this);
        if (track) {
            track.init = null;
            forget(fragment => fragment.track === track);
        }
    };
    SourceBuffer.prototype.appendBuffer = function (input) {
        const result = append.apply(this, arguments);
        const track = buffers.get(this);
        if (track && this.mode === 'segments') {
            try {
                recordAppend(track, input, this.timestampOffset, this.appendWindowStart * second, this.appendWindowEnd * second);
            } catch { /* Playback has already accepted the data. Unsupported fragments have no preview. */ }
        }
        return result;
    };

    function cancelDecode(active) {
        if (active.job?.decoder && active.job.decoder.state !== 'closed') active.job.decoder.close();
        active.job = null;
        for (const frame of active.ready) frame.close();
        active.ready.length = 0;
        active.lastSample = -Infinity;
    }

    function suspend() { if (session) cancelDecode(session); }

    function expire() {
        if (captureUntil > performance.now()) return;
        if (session) cancelDecode(session);
        session = null;
        fragments.length = bytesHeld = 0;
    }

    function isDisposable(chunk, bytes, nalLength) {
        if (chunk.key || chunk.isReference) return false;
        const end = chunk.at + chunk.size;
        let offset = chunk.at;
        let hasSlice = false;
        while (offset + nalLength < end) {
            let size = 0;
            for (let index = 0; index < nalLength; index++) size = size * 256 + bytes[offset++];
            if (!size || size > end - offset) return false;
            const header = bytes[offset];
            if (header & 0xe0) return false; // Forbidden bit or nal_ref_idc.
            const type = header & 31;
            if (type === 1) hasSlice = true;
            else if (type !== 9 && type !== 12) return false; // Keep parameter sets, SEI and unknown types.
            offset += size;
        }
        return hasSlice && offset === end;
    }

    function selectDecodeChunks(fragment, nalLength) {
        if (nalLength === 3) return fragment.chunks; // Reserved AVC length-field size.
        const reversePresentation = fragment.chunks.slice().sort((a, b) => b.timestamp - a.timestamp);
        const skipped = new Set();
        let next = Infinity;
        for (const chunk of reversePresentation) {
            const delay = next - chunk.timestamp;
            if (next < fragment.end && delay > 0 && delay <= maxSampleDelay &&
                isDisposable(chunk, fragment.bytes, nalLength)) {
                skipped.add(chunk);
            } else {
                next = chunk.timestamp;
            }
        }
        // Submit in the original decode order, even when B pictures are presented out of order.
        return skipped.size ? fragment.chunks.filter(chunk => !skipped.has(chunk)) : fragment.chunks;
    }

    function startDecode(active, fragment, from) {
        const chunks = fragment.decodeChunks ??= selectDecodeChunks(fragment, active.init.nalLength);
        let index = 0;
        for (let n = 1; n < chunks.length; n++) {
            const chunk = chunks[n];
            if (chunk.timestamp > from) break;
            if (chunk.key) index = n;
        }
        const job = { fragment, chunks, index, decoder: null, flushing: false };
        active.job = job;
        const fail = () => {
            if (active.job !== job) return;
            active.failed = true;
            cancelDecode(active);
        };
        job.fail = fail;
        const init = active.init;
        init.supported ??= VideoDecoder.isConfigSupported(init.config).then(result => result.supported, () => false);
        init.supported.then(supported => {
            if (session !== active || active.job !== job) return;
            if (!supported) { fail(); return; }
            try {
                job.decoder = new VideoDecoder({
                    error: fail,
                    output(frame) {
                        const time = frame.timestamp;
                        if (session === active && active.job === job && active.video.currentSrc === active.src &&
                            time >= active.from && time >= fragment.start && time < fragment.end &&
                            time <= active.until + decodeMargin &&
                            time > active.lastSample + active.step - 2000 && active.ready.length < readyLimit) {
                            active.lastSample = time;
                            active.ready.push(frame);
                        } else frame.close();
                    }
                });
                job.decoder.configure(init.config);
            } catch { fail(); }
        });
    }

    function feed(active) {
        const job = active.job;
        if (!job?.decoder || job.flushing || active.ready.length > 0) return;
        const { fragment, chunks, decoder } = job;
        const feedUntil = Math.min(active.until + decodeMargin,
            Math.max(active.from, active.lastSample) + active.step * (readyLimit - 1) + decodeMargin);
        try {
            // Limit the auxiliary decoder's queue and the number submitted on each playback tick.
            for (let count = 0; count < 12 && decoder.decodeQueueSize < 12 && job.index < chunks.length; count++) {
                const chunk = chunks[job.index];
                if (chunk.timestamp > feedUntil) break;
                decoder.decode(new EncodedVideoChunk({
                    type: chunk.key ? 'key' : 'delta', timestamp: chunk.timestamp, duration: chunk.length,
                    data: fragment.bytes.subarray(chunk.at, chunk.at + chunk.size)
                }));
                job.index++;
            }
            if (job.index < chunks.length) return;
            job.flushing = true;
            decoder.flush().then(() => {
                if (active.job !== job) return;
                active.decodedThrough = fragment.end;
                decoder.close();
                active.job = null;
            }, job.fail);
        } catch { job.fail(); }
    }

    function read(video, generation, dense, quality) {
        const now = performance.now();
        captureUntil = now + 1200;
        const src = video.currentSrc;
        const track = urls.get(src)?.video;
        if (session && (session.video !== video || session.src !== src || session.generation !== generation ||
            session.track !== track || session.init !== track?.init)) {
            suspend();
            session = null;
        }
        // Limit background work to the initial AVC/1080p path. The current-frame reader handles the rest.
        if (!track?.init || video.videoWidth * video.videoHeight > 1920 * 1080) return null;
        const active = session ??= {
            video, src, track, init: track.init, generation, epoch: ++serial,
            ready: [], job: null, decodedThrough: -Infinity, lastSample: -Infinity, from: 0, until: 0,
            step: 200_000, checkedAt: now, dropped: quality?.droppedVideoFrames ?? 0, pausedUntil: 0, failed: false
        };
        const position = video.currentTime * second;
        if (now - active.checkedAt >= 300) {
            const dropped = quality?.droppedVideoFrames ?? 0;
            if (dropped > active.dropped) active.pausedUntil = now + 2500;
            active.checkedAt = now;
            active.dropped = dropped;
        }
        let bufferedEnd = position;
        for (let i = 0; i < video.buffered.length; i++) {
            if (video.buffered.start(i) * second <= position + 1000 && video.buffered.end(i) * second > position) {
                bufferedEnd = video.buffered.end(i) * second;
                break;
            }
        }
        active.from = position + 100_000;
        active.until = Math.min(position + 4 * second, bufferedEnd);
        active.step = dense ? 100_000 : 200_000;
        const result = { epoch: active.epoch, frame: null };
        if (active.failed || video.readyState < 3 || bufferedEnd - position < .8 * second * Math.max(1, video.playbackRate) ||
            now < active.pausedUntil) {
            cancelDecode(active);
            return result;
        }
        forget(fragment => fragment.track !== track || fragment.end <= position - second / 2);
        while (active.ready.length) {
            const frame = active.ready[0];
            if (frame.timestamp > active.until) break; // Keep the reordered frame until it enters the preview window.
            active.ready.shift();
            if (frame.timestamp > position) {
                result.frame = frame;
                break;
            }
            frame.close();
        }
        if (active.job?.fragment.end <= active.from) cancelDecode(active);
        if (!active.job && active.ready.length === 0) {
            const fragment = fragments.find(item => item.track === track && item.end > Math.max(active.from, active.decodedThrough) &&
                item.start < active.until - 150_000);
            if (fragment) startDecode(active, fragment, active.from);
        }
        feed(active);
        return result;
    }

    return { read, suspend, expire };
}
