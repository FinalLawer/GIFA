'use strict';

const API = 'https://api.bilibili.com';
const JSON_LIMIT = 2 * 1024 * 1024;
const XML_LIMIT = 4 * 1024 * 1024;
const MAX_TIME = 365 * 24 * 60 * 60;
const MAX_SUBTITLE = 500;
const MAX_DANMAKU = 20000;
const MAX_CUES = 10000;
const CDN_PATHS = new Map([
  ['i0.hdslb.com', '/bfs/subtitle/'],
  ['i1.hdslb.com', '/bfs/subtitle/'],
  ['i2.hdslb.com', '/bfs/subtitle/'],
  ['aisubtitle.hdslb.com', '/bfs/ai_subtitle/']
]);

function mediaId(value) {
  if (typeof value !== 'string') return null;
  if (/^BV[A-Za-z0-9]{10}$/.test(value)) return value;
  const aid = /^av(\d{1,20})$/i.exec(value);
  const cid = partId(aid?.[1]);
  return cid ? `av${cid}` : null;
}

function partId(value) {
  if (typeof value === 'number' && Number.isSafeInteger(value) && value > 0) return String(value);
  if (typeof value !== 'string' || !/^[1-9]\d{0,19}$/.test(value)) return null;
  return BigInt(value) <= 18446744073709551615n ? value : null;
}

function mediaTime(value) {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0 && value <= MAX_TIME;
}

function subtitleText(value) {
  if (typeof value !== 'string') return '';
  return value.slice(0, MAX_SUBTITLE * 2).replace(/\r\n?/g, '\n').trim().slice(0, MAX_SUBTITLE);
}

function subtitleURL(raw) {
  if (typeof raw !== 'string' || raw.length > 2048 || /[\s\\\u0000-\u001f]/.test(raw)) return null;
  try {
    const url = new URL(raw.startsWith('//') ? `https:${raw}` : raw);
    const prefix = CDN_PATHS.get(url.hostname);
    if (!prefix || !url.pathname.startsWith(prefix) || url.port || url.username || url.password || url.hash) return null;
    // 官方旧版字幕会返回 HTTP 地址。固定使用同一个 CDN 的 HTTPS 端点。
    if (url.protocol !== 'https:' && url.protocol !== 'http:') return null;
    if (!/^[a-z\d_./-]+$/i.test(url.pathname.slice(prefix.length))) return null;
    url.protocol = 'https:';
    return url.href;
  } catch {
    return null;
  }
}

async function fetchText(biliFetch, url, { signal, accept, limit, referer, credentials }) {
  signal.throwIfAborted();
  const headers = { Accept: accept };
  if (referer) headers.Referer = referer;
  const response = await biliFetch(url, headers, { signal, redirect: 'error', credentials });
  if (signal.aborted || !response.ok || response.redirected || (response.url && response.url !== url) ||
      Number(response.headers.get('content-length')) > limit || !response.body) {
    if (response.body) await response.body.cancel().catch(() => {});
    throw new Error('Invalid overlay asset response');
  }

  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  const chunks = [];
  let bytes = 0;
  let complete = false;
  const cancel = () => { reader.cancel().catch(() => {}); };
  signal.addEventListener('abort', cancel, { once: true });
  try {
    for (;;) {
      signal.throwIfAborted();
      const { done, value } = await reader.read();
      signal.throwIfAborted();
      if (done) break;
      bytes += value.byteLength;
      if (bytes > limit) throw new Error('Overlay asset exceeds response limit');
      chunks.push(decoder.decode(value, { stream: true }));
    }
    complete = true;
    chunks.push(decoder.decode());
    return chunks.join('');
  } finally {
    signal.removeEventListener('abort', cancel);
    if (!complete) cancel();
    reader.releaseLock();
  }
}

const XML_ENTITIES = new Map([['lt', '<'], ['gt', '>'], ['amp', '&'], ['quot', '"'], ['apos', "'"]]);

function decodeXML(text) {
  return text.replace(/&(lt|gt|amp|quot|apos|#x[\da-fA-F]{1,6}|#\d{1,7});/g, (match, entity) => {
    if (XML_ENTITIES.has(entity)) return XML_ENTITIES.get(entity);
    const code = entity.startsWith('#x') ? parseInt(entity.slice(2), 16) : Number(entity.slice(1));
    return code > 0 && code <= 0x10ffff && !(code >= 0xd800 && code <= 0xdfff) ? String.fromCodePoint(code) : match;
  });
}

function parseDanmaku(xml) {
  const items = [];
  // 只接受弹幕详情中简单的 d 元素。实体按字面解码，不解析 DTD 或外部实体。
  const rows = /<d\s+p=(?:"([^"<>]{1,256})"|'([^'<>]{1,256})')[^<>]{0,256}>([^<]*)<\/d>/g;
  for (const row of xml.matchAll(rows)) {
    const [timestamp, mode, , rgb] = (row[1] ?? row[2]).split(',');
    const t = Number(timestamp);
    if (!timestamp || !mediaTime(t) || !/^[1-6]$/.test(mode)) continue;
    const text = decodeXML(row[3].slice(0, 600)).replace(/\s+/g, ' ').trim().slice(0, 150);
    if (!text) continue;
    const color = /^\d{1,8}$/.test(rgb) && Number(rgb) <= 0xffffff
      ? `#${Number(rgb).toString(16).padStart(6, '0')}` : '#ffffff';
    items.push({ t, text, color });
    if (items.length === MAX_DANMAKU) break;
  }
  items.sort((a, b) => a.t - b.t);
  return items.map((item, idx) => ({ ...item, idx }));
}

function trackOrder(language) {
  const code = typeof language === 'string' ? language.toLowerCase() : '';
  if (/^zh(?:-hans|-cn)?$/.test(code)) return 0;
  if (/^zh-/.test(code)) return 1;
  if (/^ai-zh(?:-|$)/.test(code)) return 2;
  return 3;
}

function parseCues(doc) {
  const cues = [];
  if (!Array.isArray(doc?.body)) return cues;
  for (const row of doc.body) {
    if (!row || !mediaTime(row.from) || !mediaTime(row.to) || row.from >= row.to) continue;
    const text = subtitleText(row.content);
    if (!text) continue;
    cues.push({ from: row.from, to: row.to, text });
    if (cues.length === MAX_CUES) break;
  }
  cues.sort((a, b) => a.from - b.from);
  return cues;
}

async function loadDanmaku(biliFetch, { cid }, signal) {
  const xml = await fetchText(biliFetch, `${API}/x/v1/dm/list.so?oid=${cid}`, {
    signal, accept: 'application/xml,text/xml,*/*', limit: XML_LIMIT
  });
  return parseDanmaku(xml);
}

async function loadSubtitle(biliFetch, { id, cid }, signal) {
  const query = id.startsWith('av') ? `aid=${id.slice(2)}` : `bvid=${id}`;
  const options = {
    signal, accept: 'application/json', limit: JSON_LIMIT, referer: `https://www.bilibili.com/video/${id}/`
  };
  let gotTrackList = false;
  for (const endpoint of ['/x/player/wbi/v2', '/x/player/v2']) {
    let doc;
    try {
      const url = `${API}${endpoint}?${query}&cid=${cid}`;
      doc = JSON.parse(await fetchText(biliFetch, url, { ...options, credentials: 'include' }));
    } catch {
      signal.throwIfAborted();
      continue;
    }
    const tracks = doc?.data?.subtitle?.subtitles;
    if (doc?.code !== 0 || !Array.isArray(tracks)) continue;
    gotTrackList = true;
    const track = tracks.slice(0, 64).map((row) => ({
      url: subtitleURL(row?.subtitle_url), order: trackOrder(row?.lan)
    })).filter((row) => row.url).sort((a, b) => a.order - b.order)[0];
    if (track) return parseCues(JSON.parse(await fetchText(biliFetch, track.url, { ...options, credentials: 'omit' })));
  }
  if (!gotTrackList) throw new Error('Subtitle track list unavailable');
  return [];
}

module.exports = { mediaId, partId, mediaTime, subtitleText, loadDanmaku, loadSubtitle };
