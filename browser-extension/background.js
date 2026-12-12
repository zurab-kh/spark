// Spark: перехват загрузок браузера. Отменяем загрузку в браузере только после того,
// как Spark подтвердил приём ссылки (ok:true); иначе браузер качает сам.
import {
  shouldIntercept, fileNameFor, youtubeCookiesPayload, cookiesSignature, shouldSendCookies, isYouTubeCookieChange,
  COOKIE_SYNC_MIN_MS, LOGIN_OFF_BACKOFF_MS,
} from './filter.js';

const HOST = 'com.spark.downloader';
const ALT_WINDOW_MS = 3000;       // сколько после Alt+клика загрузка считается «браузерной»

let lastAltAt = 0;

const altRecent = () => Date.now() - lastAltAt < ALT_WINDOW_MS;

async function isEnabled() {
  const { enabled = true } = await chrome.storage.local.get('enabled');
  return enabled;
}

function sendToHost(message) {
  return new Promise((resolve, reject) => {
    chrome.runtime.sendNativeMessage(HOST, message, (reply) => {
      const err = chrome.runtime.lastError;
      if (err) reject(new Error(err.message));
      else resolve(reply);
    });
  });
}

async function cookieHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    return cookies.map((c) => `${c.name}=${c.value}`).join('; ');
  } catch {
    return '';
  }
}

async function refreshBadge() {
  const on = await isEnabled();
  await chrome.action.setBadgeText({ text: on ? '' : 'off' });
  await chrome.action.setBadgeBackgroundColor({ color: '#8a8a8a' });
}

chrome.downloads.onCreated.addListener(async (item) => {
  try {
    // shouldIntercept also filters out the download history Chrome replays when the extension starts.
    if (!shouldIntercept(item) || !(await isEnabled()) || altRecent()) return;

    const message = {
      v: 2,                       // protocol version: Spark refuses messages from older extension builds
      startTime: item.startTime,  // Spark double-checks that this is a new download, not browser history
      url: item.url,
      referer: item.referrer || null,
      fileName: fileNameFor(item),  // .torrent detected by MIME type gets a .torrent name
      cookies: await cookieHeader(item.url),
    };
    if (altRecent()) return;   // Alt-клик мог дойти, пока собирали cookies

    let reply;
    try {
      reply = await sendToHost(message);
    } catch (e) {
      console.warn('Spark native host unavailable:', e.message);
      return;                  // хоста нет — браузер качает сам
    }
    if (!reply || reply.ok !== true) return;

    const [current] = await chrome.downloads.search({ id: item.id });
    if (current && current.state === 'complete') return;   // успел скачаться — не трогаем
    await chrome.downloads.cancel(item.id);
    await chrome.downloads.erase({ id: item.id });
  } catch (e) {
    console.warn('Spark interception failed:', e);
  }
});

chrome.runtime.onMessage.addListener((message, sender) => {
  if (message && message.type === 'alt-click' && sender.tab) lastAltAt = Date.now();
});

chrome.runtime.onInstalled.addListener(refreshBadge);
chrome.runtime.onStartup.addListener(refreshBadge);
chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'local' && changes.enabled) refreshBadge();
});

// ---- «YouTube через мой аккаунт»: куки YouTube → Spark (файл на этом компьютере для yt-dlp) ----
// Spark берёт их только с включённой настройкой; иначе отвечает «youtube login off», и мы замолкаем на полчаса.

const SYNC_ALARM = 'spark-youtube-cookies';
let syncTimer = null;

async function syncYouTubeCookies(force = false) {
  try {
    const state = await chrome.storage.local.get(['ytLastSentAt', 'ytLastSignature', 'ytOffUntil']);
    const payload = youtubeCookiesPayload(await chrome.cookies.getAll({ domain: 'youtube.com' }));
    const signature = cookiesSignature(payload);
    const now = Date.now();
    const st = { lastSentAt: state.ytLastSentAt, lastSignature: state.ytLastSignature, offUntil: force ? 0 : state.ytOffUntil };
    if (!shouldSendCookies(st, signature, now)) {
      // Changed, but sent less than a minute ago: come back when the minute is over.
      if (signature !== st.lastSignature && now >= (st.offUntil || 0))
        chrome.alarms.create(SYNC_ALARM, { when: (st.lastSentAt || 0) + COOKIE_SYNC_MIN_MS + 1000 });
      return;
    }
    const reply = await sendToHost({ type: 'youtube-cookies', v: 2, cookies: payload });
    if (reply && reply.ok === true) {
      await chrome.storage.local.set({ ytLastSentAt: now, ytLastSignature: signature, ytOffUntil: 0 });
    } else if (reply && reply.error === 'youtube login off') {
      await chrome.storage.local.set({ ytLastSentAt: now, ytLastSignature: '', ytOffUntil: now + LOGIN_OFF_BACKOFF_MS });
    }
  } catch (e) {
    console.warn('Spark: YouTube cookies not sent:', e.message || e);   // Spark не установлен — браузер работает как обычно
  }
}

// Куки YouTube меняются пачками (вход, ротация сессии): ждём, пока пачка закончится.
chrome.cookies.onChanged.addListener((changeInfo) => {
  if (!isYouTubeCookieChange(changeInfo)) return;
  clearTimeout(syncTimer);
  syncTimer = setTimeout(() => syncYouTubeCookies(), 5000);
});
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === SYNC_ALARM) syncYouTubeCookies();
});
chrome.runtime.onStartup.addListener(() => syncYouTubeCookies());
chrome.runtime.onInstalled.addListener(() => syncYouTubeCookies(true));
// Меню расширения узнало, что вход в Spark включён: отправить сразу, без получасовой паузы.
chrome.runtime.onMessage.addListener((message) => {
  if (message && message.type === 'youtube-login-on') syncYouTubeCookies(true);
});
