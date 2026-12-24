(() => {
  if (window.top !== window) return;

  let mediaItems = [];
  let overlayEnabled = true;
  let dropdownOpen = false;
  let hostEl = null;
  let shadowRoot = null;

  chrome.storage.local.get({ showVideoOverlay: true }, (res) => {
    overlayEnabled = Boolean(res.showVideoOverlay);
    renderOverlay();
  });

  chrome.storage.onChanged.addListener((changes) => {
    if (changes.showVideoOverlay) {
      overlayEnabled = Boolean(changes.showVideoOverlay.newValue);
      renderOverlay();
    }
  });

  chrome.runtime.onMessage.addListener((msg) => {
    if (msg?.type === 'SWIFTDM_MEDIA_LIST') {
      mediaItems = Array.isArray(msg.items) ? msg.items : [];
      renderOverlay();
    }
  });

  // Request already-sniffed media for this tab on load
  chrome.runtime.sendMessage({ type: 'SWIFTDM_GET_TAB_MEDIA' }, (res) => {
    if (chrome.runtime.lastError) return;
    if (res && Array.isArray(res.items)) {
      mediaItems = res.items;
      renderOverlay();
    }
  });

  function findPrimaryVideoRect() {
    const videos = Array.from(document.querySelectorAll('video')).filter((v) => {
      const r = v.getBoundingClientRect();
      return r.width >= 200 && r.height >= 120 && r.bottom > 0 && r.top < window.innerHeight;
    });
    if (videos.length === 0) return null;
    videos.sort((a, b) => {
      const ra = a.getBoundingClientRect();
      const rb = b.getBoundingClientRect();
      return rb.width * rb.height - ra.width * ra.height;
    });
    return videos[0].getBoundingClientRect();
  }

  function ensureHost() {
    if (hostEl) return;
    hostEl = document.createElement('div');
    hostEl.id = 'swiftdm-video-capture-host';
    hostEl.style.cssText = 'position:fixed;z-index:2147483647;pointer-events:none;';
    shadowRoot = hostEl.attachShadow({ mode: 'closed' });
    document.documentElement.appendChild(hostEl);
  }

  function positionHost() {
    if (!hostEl) return;
    const rect = findPrimaryVideoRect();
    if (rect) {
      const top = Math.max(12, Math.min(window.innerHeight - 60, rect.top + 12));
      const right = Math.max(12, window.innerWidth - rect.right + 12);
      hostEl.style.top = `${top}px`;
      hostEl.style.right = `${right}px`;
    } else {
      hostEl.style.top = '16px';
      hostEl.style.right = '16px';
    }
  }

  function sanitizeFilenameFromTitle(title, ext) {
    const clean = (title || 'video')
      .replace(/[\\/:*?"<>|]/g, '')
      .replace(/\s+/g, ' ')
      .trim()
      .slice(0, 90);
    const e = (ext || 'mp4').toLowerCase();
    return `${clean || 'video'}.${e === 'hls' || e === 'dash' ? 'mp4' : e}`;
  }

  function renderOverlay() {
    if (!overlayEnabled || mediaItems.length === 0) {
      if (hostEl) {
        hostEl.remove();
        hostEl = null;
        shadowRoot = null;
      }
      return;
    }

    ensureHost();
    positionHost();

    shadowRoot.innerHTML = '';

    const style = document.createElement('style');
    style.textContent = `
      .wrap {
        pointer-events: auto;
        width: 272px;
        display: flex;
        flex-direction: column;
        align-items: flex-end;
        gap: 6px;
        font-family: 'IBM Plex Sans', system-ui, -apple-system, 'Segoe UI', sans-serif;
        font-size: 14px;
        color: #16202C;
      }
      .cta {
        height: 40px;
        padding: 0 14px;
        border: 0;
        border-radius: 7px;
        background: #1E50D8;
        color: #FFFFFF;
        font-weight: 600;
        font-size: 14px;
        cursor: pointer;
        box-shadow: 0 4px 14px rgba(22, 32, 44, 0.25);
        display: inline-flex;
        align-items: center;
        gap: 8px;
      }
      .cta:hover { background: #163C9F; }
      .menu {
        width: 100%;
        box-sizing: border-box;
        padding: 6px;
        border-radius: 9px;
        background: #FFFFFF;
        box-shadow: 0 10px 28px rgba(22, 32, 44, 0.26);
        border: 1px solid #DCE2EA;
        display: flex;
        flex-direction: column;
      }
      .item {
        display: flex;
        justify-content: space-between;
        align-items: center;
        min-height: 44px;
        padding: 0 10px;
        border: 0;
        border-radius: 6px;
        background: transparent;
        color: #16202C;
        cursor: pointer;
        text-align: left;
        font-family: inherit;
        font-size: 14px;
      }
      .item:hover { background: #E6EDFD; }
      .name { font-weight: 500; }
      .size {
        font-family: 'IBM Plex Mono', ui-monospace, Consolas, monospace;
        font-size: 12px;
        color: #4A5766;
      }
      .note {
        padding: 6px 10px;
        font-size: 12px;
        color: #B3261E;
      }
    `;
    shadowRoot.appendChild(style);

    const wrap = document.createElement('div');
    wrap.className = 'wrap';

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'cta';
    btn.setAttribute('aria-expanded', String(dropdownOpen));
    btn.textContent =
      mediaItems.length === 1
        ? 'Download this video'
        : `Download this video (${mediaItems.length})`;
    btn.addEventListener('click', () => {
      dropdownOpen = !dropdownOpen;
      renderOverlay();
    });
    wrap.appendChild(btn);

    if (dropdownOpen) {
      const menu = document.createElement('div');
      menu.className = 'menu';

      for (const item of mediaItems) {
        const row = document.createElement('button');
        row.type = 'button';
        row.className = 'item';

        const nameSpan = document.createElement('span');
        nameSpan.className = 'name';
        nameSpan.textContent = item.label;

        const sizeSpan = document.createElement('span');
        sizeSpan.className = 'size';
        sizeSpan.textContent = item.sizeText;

        row.appendChild(nameSpan);
        row.appendChild(sizeSpan);

        row.addEventListener('click', () => {
          chrome.runtime.sendMessage(
            {
              type: 'SWIFTDM_CAPTURE',
              payload: {
                url: item.url,
                fileName: sanitizeFilenameFromTitle(document.title, item.ext),
                referer: window.location.href,
                pageTitle: document.title,
                autoStart: false,
              },
            },
            (resp) => {
              if (!resp?.ok) {
                const note = document.createElement('div');
                note.className = 'note';
                note.textContent = resp?.error || 'Could not reach SwiftDM.';
                menu.appendChild(note);
              } else {
                dropdownOpen = false;
                renderOverlay();
              }
            }
          );
        });

        menu.appendChild(row);
      }

      wrap.appendChild(menu);
    }

    shadowRoot.appendChild(wrap);
  }

  window.addEventListener('scroll', positionHost, { passive: true });
  window.addEventListener('resize', positionHost, { passive: true });
})();
