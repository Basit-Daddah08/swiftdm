const DEFAULT_SETTINGS = {
  bridgePort: 45821,
  bridgeToken: '',
  interceptDownloads: true,
  minInterceptBytes: 2 * 1024 * 1024, // 2 MB
  showVideoOverlay: true,
};

// Per-tab detected media map: tabId -> Map<normalizedUrl, MediaEntry>
const tabMedia = new Map();

async function getSettings() {
  const stored = await chrome.storage.local.get(DEFAULT_SETTINGS);
  return { ...DEFAULT_SETTINGS, ...stored };
}

function formatBytes(bytes) {
  if (!bytes || bytes <= 0) return 'Stream';
  const units = ['B', 'KB', 'MB', 'GB'];
  let idx = 0;
  let val = bytes;
  while (val >= 1024 && idx < units.length - 1) {
    val /= 1024;
    idx++;
  }
  return `${val >= 100 ? Math.round(val) : val.toFixed(val < 10 ? 1 : 0)} ${units[idx]}`;
}

function classifyMedia(url, contentType, contentLength) {
  const lowerUrl = url.toLowerCase().split('?')[0];
  const mime = (contentType || '').toLowerCase().split(';')[0].trim();

  const isHls =
    mime === 'application/vnd.apple.mpegurl' ||
    mime === 'application/x-mpegurl' ||
    lowerUrl.endsWith('.m3u8');
  const isDash = mime === 'application/dash+xml' || lowerUrl.endsWith('.mpd');
  const isVideoMime = mime.startsWith('video/');
  const isAudioMime = mime.startsWith('audio/');
  const isVideoExt = /\.(mp4|webm|mkv|mov|m4v)$/.test(lowerUrl);
  const isAudioExt = /\.(m4a|mp3|ogg|opus|flac|aac)$/.test(lowerUrl);

  if (!isHls && !isDash && !isVideoMime && !isAudioMime && !isVideoExt && !isAudioExt) {
    return null;
  }

  // Skip tiny tracking/probe fragments unless it's a playlist manifest
  if (!isHls && !isDash && contentLength > 0 && contentLength < 256 * 1024) {
    return null;
  }

  // Skip individual .ts HLS chunks when we already capture manifests
  if (lowerUrl.endsWith('.ts') || lowerUrl.endsWith('.m4s')) {
    return null;
  }

  let ext = 'MP4';
  if (isHls) ext = 'HLS';
  else if (isDash) ext = 'DASH';
  else if (lowerUrl.endsWith('.webm') || mime === 'video/webm') ext = 'WEBM';
  else if (lowerUrl.endsWith('.mkv')) ext = 'MKV';
  else if (lowerUrl.endsWith('.m4a') || mime === 'audio/mp4') ext = 'M4A';
  else if (lowerUrl.endsWith('.mp3') || mime === 'audio/mpeg') ext = 'MP3';
  else if (lowerUrl.endsWith('.ogg') || lowerUrl.endsWith('.opus')) ext = 'OGG';

  // Try to infer resolution from URL if present (e.g., 1080p, 720p, 480p)
  const resMatch = url.match(/(2160|1440|1080|720|480|360)p/i);
  let label;
  if (isAudioMime || isAudioExt) {
    label = `Audio only ${ext}`;
  } else if (isHls) {
    label = resMatch ? `${resMatch[1]}p HLS Stream` : 'HLS Video Stream';
  } else if (isDash) {
    label = resMatch ? `${resMatch[1]}p DASH Stream` : 'DASH Video Stream';
  } else if (resMatch) {
    label = `${resMatch[1]}p ${ext}`;
  } else {
    label = `Video ${ext}`;
  }

  return {
    url,
    ext,
    label,
    sizeBytes: contentLength || 0,
    sizeText: formatBytes(contentLength || 0),
    isAudio: isAudioMime || isAudioExt,
    detectedAt: Date.now(),
  };
}

function updateTabBadge(tabId) {
  const map = tabMedia.get(tabId);
  const count = map ? map.size : 0;
  chrome.action.setBadgeText({ tabId, text: count > 0 ? String(count) : '' }).catch(() => {});
  if (count > 0) {
    chrome.action.setBadgeBackgroundColor({ tabId, color: '#1E50D8' }).catch(() => {});
  }
}

function pushMediaToContentScript(tabId) {
  const map = tabMedia.get(tabId);
  const items = map ? Array.from(map.values()) : [];
  chrome.tabs.sendMessage(tabId, { type: 'SWIFTDM_MEDIA_LIST', items }).catch(() => {});
}

// Sniff downloadable media streams from network responses
chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.tabId < 0 || details.statusCode < 200 || details.statusCode >= 400) return;

    const headers = details.responseHeaders || [];
    let contentType = '';
    let contentLength = 0;

    for (const h of headers) {
      const name = h.name.toLowerCase();
      if (name === 'content-type') contentType = h.value || '';
      if (name === 'content-length') contentLength = parseInt(h.value || '0', 10) || 0;
    }

    const entry = classifyMedia(details.url, contentType, contentLength);
    if (!entry) return;

    let map = tabMedia.get(details.tabId);
    if (!map) {
      map = new Map();
      tabMedia.set(details.tabId, map);
    }

    const key = details.url.split('#')[0];
    if (!map.has(key) || (entry.sizeBytes > (map.get(key).sizeBytes || 0))) {
      map.set(key, entry);
      // Cap entries per tab to keep dropdown concise
      if (map.size > 12) {
        const oldestKey = map.keys().next().value;
        map.delete(oldestKey);
      }
      updateTabBadge(details.tabId);
      pushMediaToContentScript(details.tabId);
    }
  },
  { urls: ['http://*/*', 'https://*/*'] },
  ['responseHeaders']
);

chrome.tabs.onRemoved.addListener((tabId) => {
  tabMedia.delete(tabId);
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo) => {
  if (changeInfo.status === 'loading' && changeInfo.url) {
    tabMedia.delete(tabId);
    updateTabBadge(tabId);
  }
});

async function getCookieHeaderForUrl(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    if (!cookies || cookies.length === 0) return '';
    return cookies.map((c) => `${c.name}=${c.value}`).join('; ');
  } catch {
    return '';
  }
}

async function sendToSwiftDM(payload) {
  const settings = await getSettings();
  if (!settings.bridgeToken) {
    return { ok: false, error: 'Pairing token not configured in SwiftDM extension popup.' };
  }

  const cookies = await getCookieHeaderForUrl(payload.url);
  const body = {
    url: payload.url,
    fileName: payload.fileName || undefined,
    referer: payload.referer || undefined,
    userAgent: navigator.userAgent,
    cookies: cookies || undefined,
    pageTitle: payload.pageTitle || undefined,
    autoStart: Boolean(payload.autoStart),
  };

  try {
    const resp = await fetch(`http://127.0.0.1:${settings.bridgePort}/api/capture`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-SwiftDM-Token': settings.bridgeToken,
      },
      body: JSON.stringify(body),
    });
    const data = await resp.json().catch(() => ({}));
    return resp.ok ? { ok: true, data } : { ok: false, error: data.error || `HTTP ${resp.status}` };
  } catch (err) {
    return { ok: false, error: 'SwiftDM desktop app is not running.' };
  }
}

// Intercept standard browser downloads and route to SwiftDM when active & paired
chrome.downloads.onCreated.addListener(async (downloadItem) => {
  const settings = await getSettings();
  if (!settings.interceptDownloads || !settings.bridgeToken) return;

  const url = downloadItem.finalUrl || downloadItem.url;
  if (!url || !/^https?:\/\//i.test(url)) return;

  // Skip small files unless size is unknown (-1)
  if (downloadItem.fileSize > 0 && downloadItem.fileSize < settings.minInterceptBytes) {
    return;
  }

  // Verify SwiftDM is reachable before canceling browser download
  try {
    const ping = await fetch(`http://127.0.0.1:${settings.bridgePort}/api/ping`);
    if (!ping.ok) return;
  } catch {
    return; // Desktop app not running -> let browser handle normally
  }

  const fileName = downloadItem.filename
    ? downloadItem.filename.split(/[\\/]/).pop()
    : undefined;

  const res = await sendToSwiftDM({
    url,
    fileName,
    referer: downloadItem.referrer || undefined,
    autoStart: false,
  });

  if (res.ok) {
    try {
      await chrome.downloads.cancel(downloadItem.id);
      await chrome.downloads.erase({ id: downloadItem.id });
    } catch {
      // ignore if already finished
    }
  }
});

// Messages from content script & popup
chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (msg?.type === 'SWIFTDM_GET_TAB_MEDIA') {
    const tabId = msg.tabId ?? sender.tab?.id;
    const map = tabId !== undefined ? tabMedia.get(tabId) : null;
    sendResponse({ items: map ? Array.from(map.values()) : [] });
    return true;
  }

  if (msg?.type === 'SWIFTDM_CAPTURE') {
    sendToSwiftDM(msg.payload).then(sendResponse);
    return true;
  }

  if (msg?.type === 'SWIFTDM_CHECK_STATUS') {
    getSettings().then(async (settings) => {
      try {
        const ping = await fetch(`http://127.0.0.1:${settings.bridgePort}/api/ping`);
        if (!ping.ok) {
          sendResponse({ running: false, paired: false });
          return;
        }
        if (!settings.bridgeToken) {
          sendResponse({ running: true, paired: false });
          return;
        }
        const statusResp = await fetch(`http://127.0.0.1:${settings.bridgePort}/api/status`, {
          headers: { 'X-SwiftDM-Token': settings.bridgeToken },
        });
        if (!statusResp.ok) {
          sendResponse({ running: true, paired: false, error: 'Token rejected' });
          return;
        }
        const data = await statusResp.json();
        sendResponse({ running: true, paired: true, status: data });
      } catch {
        sendResponse({ running: false, paired: false });
      }
    });
    return true;
  }

  return false;
});
