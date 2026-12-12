// Spark: which browser downloads to hand over. Kept free of chrome.* so it can be unit-tested in Node.

export const FRESH_MS = 15000;            // only downloads that started this recently

// chrome.downloads.onCreated also fires for every item in the browser's download history when the
// extension (or the browser) starts. Those are old, usually completed downloads and must never be
// re-downloaded: only a download that is in progress and started moments ago is a real new one.
// Every such download goes to Spark, whatever its size. Only blob:/data: stay in the browser: the page built
// them in memory, so there is no link Spark could fetch.
export function shouldIntercept(item, now = Date.now()) {
  if (!item || item.state !== 'in_progress') return false;
  const started = Date.parse(item.startTime);
  if (!Number.isFinite(started) || now - started > FRESH_MS || started - now > FRESH_MS) return false;

  let url;
  try { url = new URL(item.finalUrl || item.url); } catch { return false; }
  return url.protocol === 'http:' || url.protocol === 'https:';
}

export const TORRENT_MIME = 'application/x-bittorrent';

const endsWithTorrent = (s) => typeof s === 'string' && /\.torrent$/i.test(s.trim());

function urlPath(raw) {
  try { return decodeURIComponent(new URL(raw).pathname); } catch { return ''; }
}

// A .torrent download: by file name, by URL path, or by MIME type (download.php?id=… answering application/x-bittorrent).
export function isTorrent(item) {
  if (!item) return false;
  if (typeof item.mime === 'string' && item.mime.toLowerCase().split(';')[0].trim() === TORRENT_MIME) return true;
  return endsWithTorrent(baseName(item.filename)) || endsWithTorrent(urlPath(item.finalUrl)) || endsWithTorrent(urlPath(item.url));
}

// File name to send to Spark. Spark routes a link to its torrent engine when the URL or the name ends with
// .torrent, so a torrent recognised only by its MIME type gets a .torrent name.
export function fileNameFor(item) {
  const name = baseName(item && item.filename);
  if (!isTorrent(item) || endsWithTorrent(name)) return name;
  const fromUrl = baseName(urlPath(item.finalUrl || item.url));
  if (endsWithTorrent(fromUrl)) return fromUrl;
  return (name || 'download') + '.torrent';
}

// item.filename is a full local path ("C:\Users\…\file.zip" on Windows) — keep only the file name.
export function baseName(path) {
  if (!path) return null;
  const name = path.split(/[\\/]/).pop();
  return name || null;
}

const YOUTUBE_HOSTS = new Set(['youtube.com', 'www.youtube.com', 'm.youtube.com', 'music.youtube.com']);
const VIDEO_ID = /^[A-Za-z0-9_-]{11}$/;

// The YouTube video a page shows (watch?v=, shorts/, live/, youtu.be/), or null. Mirrors Spark's VideoLinks.
export function youtubeVideoId(raw) {
  let url;
  try { url = new URL(raw); } catch { return null; }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return null;
  let id = null;
  if (url.hostname === 'youtu.be') {
    id = url.pathname.slice(1).split('/')[0];
  } else if (YOUTUBE_HOSTS.has(url.hostname)) {
    if (url.pathname === '/watch') id = url.searchParams.get('v');
    else {
      const m = url.pathname.match(/^\/(shorts|live|embed)\/([^/]+)/);
      if (m) id = m[2];
    }
  }
  return id && VIDEO_ID.test(id) ? id : null;
}

// ---- YouTube sign-in: cookies for Spark («YouTube через мой аккаунт») ----

export const COOKIE_SYNC_MIN_MS = 60_000;          // at most one send a minute: each send starts Spark's native host
export const COOKIE_RESEND_MS = 6 * 3600_000;      // unchanged cookies are re-sent now and then (Spark may have lost them)
export const LOGIN_OFF_BACKOFF_MS = 30 * 60_000;   // Spark said the setting is off: ask again in half an hour

const isYouTubeDomain = (d) => {
  const host = String(d || '').replace(/^\./, '').toLowerCase();
  return host === 'youtube.com' || host.endsWith('.youtube.com');
};

// chrome.cookies.Cookie[] → what Spark's native host takes: youtube.com cookies only, in a stable order.
export function youtubeCookiesPayload(cookies) {
  return (cookies || [])
    .filter((c) => c && isYouTubeDomain(c.domain) && c.name)
    .map((c) => ({
      domain: c.domain, hostOnly: !!c.hostOnly, path: c.path || '/', secure: !!c.secure, httpOnly: !!c.httpOnly,
      expirationDate: c.session ? 0 : Math.floor(c.expirationDate || 0), name: c.name, value: c.value || '',
    }))
    .sort((a, b) => (a.domain + a.path + a.name).localeCompare(b.domain + b.path + b.name));
}

// What changes when the cookies do (expiry dates alone are not worth a send).
export function cookiesSignature(payload) {
  return payload.map((c) => `${c.domain}|${c.path}|${c.name}=${c.value}`).join('\n');
}

// Whether to send now. state: { lastSentAt, lastSignature, offUntil } from chrome.storage.local.
export function shouldSendCookies(state, signature, now = Date.now()) {
  const { lastSentAt = 0, lastSignature = '', offUntil = 0 } = state || {};
  if (now < offUntil) return false;
  if (now - lastSentAt < COOKIE_SYNC_MIN_MS) return false;
  return signature !== lastSignature || now - lastSentAt >= COOKIE_RESEND_MS;
}

export const isYouTubeCookieChange = (changeInfo) => !!(changeInfo && changeInfo.cookie && isYouTubeDomain(changeInfo.cookie.domain));
