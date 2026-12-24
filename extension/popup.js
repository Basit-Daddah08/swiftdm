const statusPill = document.getElementById('statusPill');
const mediaListEl = document.getElementById('mediaList');
const tokenInput = document.getElementById('tokenInput');
const saveTokenBtn = document.getElementById('saveTokenBtn');
const interceptChk = document.getElementById('interceptChk');
const overlayChk = document.getElementById('overlayChk');
const feedbackEl = document.getElementById('feedback');

function setFeedback(text, isErr = false) {
  feedbackEl.textContent = text;
  feedbackEl.className = isErr ? 'msg err' : 'msg';
}

function checkStatus() {
  chrome.runtime.sendMessage({ type: 'SWIFTDM_CHECK_STATUS' }, (res) => {
    if (!res || !res.running) {
      statusPill.textContent = 'App offline';
      statusPill.className = 'pill err';
      return;
    }
    if (!res.paired) {
      statusPill.textContent = 'Needs token';
      statusPill.className = 'pill';
      return;
    }
    statusPill.textContent = 'Connected';
    statusPill.className = 'pill ok';
  });
}

chrome.storage.local.get(
  { bridgeToken: '', interceptDownloads: true, showVideoOverlay: true },
  (cfg) => {
    tokenInput.value = cfg.bridgeToken || '';
    interceptChk.checked = Boolean(cfg.interceptDownloads);
    overlayChk.checked = Boolean(cfg.showVideoOverlay);
    checkStatus();
  }
);

saveTokenBtn.addEventListener('click', () => {
  const token = tokenInput.value.trim();
  chrome.storage.local.set({ bridgeToken: token }, () => {
    setFeedback(token ? 'Token saved. Checking connection…' : 'Token cleared.');
    checkStatus();
  });
});

interceptChk.addEventListener('change', () => {
  chrome.storage.local.set({ interceptDownloads: interceptChk.checked });
});

overlayChk.addEventListener('change', () => {
  chrome.storage.local.set({ showVideoOverlay: overlayChk.checked });
});

// Load detected media for the active tab
chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
  const activeTab = tabs[0];
  if (!activeTab?.id) return;

  chrome.runtime.sendMessage(
    { type: 'SWIFTDM_GET_TAB_MEDIA', tabId: activeTab.id },
    (res) => {
      const items = res?.items || [];
      mediaListEl.innerHTML = '';

      if (items.length === 0) {
        const empty = document.createElement('div');
        empty.className = 'empty';
        empty.textContent =
          'No downloadable video or audio streams detected yet. Start playing a video to capture it.';
        mediaListEl.appendChild(empty);
        return;
      }

      for (const item of items) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'media-btn';
        btn.innerHTML = `<span style="font-weight:500">${item.label}</span><span class="mono">${item.sizeText}</span>`;
        btn.addEventListener('click', () => {
          const cleanTitle = (activeTab.title || 'video')
            .replace(/[\\/:*?"<>|]/g, '')
            .trim()
            .slice(0, 80);
          const ext = item.ext.toLowerCase();
          const fileName = `${cleanTitle || 'video'}.${ext === 'hls' || ext === 'dash' ? 'mp4' : ext}`;

          chrome.runtime.sendMessage(
            {
              type: 'SWIFTDM_CAPTURE',
              payload: {
                url: item.url,
                fileName,
                referer: activeTab.url,
                pageTitle: activeTab.title,
                autoStart: false,
              },
            },
            (resp) => {
              if (resp?.ok) {
                setFeedback('Opened in SwiftDM New download dialog.');
              } else {
                setFeedback(resp?.error || 'Could not reach SwiftDM.', true);
              }
            }
          );
        });
        mediaListEl.appendChild(btn);
      }
    }
  );
});
