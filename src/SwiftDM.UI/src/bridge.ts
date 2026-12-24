import type {
  AppSettings,
  BridgeInfo,
  BrowserCapturePayload,
  DownloadItemView,
  DownloadPriority,
  EngineSnapshot,
  ProbeResult,
  StartMode,
} from './types';

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage: (msg: unknown) => void;
        addEventListener: (
          type: 'message',
          listener: (event: { data: unknown }) => void
        ) => void;
        removeEventListener: (
          type: 'message',
          listener: (event: { data: unknown }) => void
        ) => void;
      };
    };
  }
}

type PendingCall = {
  resolve: (value: unknown) => void;
  reject: (reason?: unknown) => void;
};

const pending = new Map<string, PendingCall>();
const snapshotListeners = new Set<(snap: EngineSnapshot) => void>();
const captureListeners = new Set<(payload: BrowserCapturePayload) => void>();

let initialized = false;
let callCounter = 0;

export function isHostAvailable(): boolean {
  return Boolean(window.chrome?.webview);
}

function ensureInitialized() {
  if (initialized || !window.chrome?.webview) return;
  initialized = true;

  window.chrome.webview.addEventListener('message', (event) => {
    const msg =
      typeof event.data === 'string'
        ? JSON.parse(event.data)
        : (event.data as Record<string, unknown>);
    if (!msg || typeof msg !== 'object') return;

    if (msg.type === 'response' && typeof msg.id === 'string') {
      const entry = pending.get(msg.id);
      if (!entry) return;
      pending.delete(msg.id);
      if (msg.ok) {
        entry.resolve(msg.data);
      } else {
        entry.reject(new Error(String(msg.error || 'Host error')));
      }
      return;
    }

    if (msg.type === 'snapshot' && msg.data) {
      const snap = msg.data as EngineSnapshot;
      snapshotListeners.forEach((fn) => fn(snap));
      return;
    }

    if (msg.type === 'browserCapture' && msg.data) {
      const payload = msg.data as BrowserCapturePayload;
      captureListeners.forEach((fn) => fn(payload));
    }
  });
}

function invoke<T>(action: string, payload?: unknown): Promise<T> {
  ensureInitialized();
  const webview = window.chrome?.webview;
  if (!webview) {
    return Promise.reject(new Error('SwiftDM desktop host is not connected.'));
  }

  const id = `req_${Date.now()}_${++callCounter}`;
  return new Promise<T>((resolve, reject) => {
    pending.set(id, {
      resolve: (v) => resolve(v as T),
      reject,
    });
    webview.postMessage({ id, action, payload });
  });
}

export const hostApi = {
  onSnapshot(listener: (snap: EngineSnapshot) => void): () => void {
    ensureInitialized();
    snapshotListeners.add(listener);
    return () => snapshotListeners.delete(listener);
  },

  onBrowserCapture(listener: (payload: BrowserCapturePayload) => void): () => void {
    ensureInitialized();
    captureListeners.add(listener);
    return () => captureListeners.delete(listener);
  },

  getSnapshot: () => invoke<EngineSnapshot>('getSnapshot'),

  probeUrl: (url: string, headers?: Record<string, string>) =>
    invoke<ProbeResult>('probeUrl', { url, headers }),

  addDownload: (req: {
    url: string;
    fileName?: string;
    category?: string;
    saveDirectory?: string;
    connections: number;
    startMode: StartMode;
    headers?: Record<string, string>;
    isMediaStream?: boolean;
    mediaFormatId?: string;
  }) => invoke<DownloadItemView>('addDownload', req),

  startDownload: (id: string) => invoke<{ ok: boolean }>('startDownload', { id }),
  pauseDownload: (id: string) => invoke<{ ok: boolean }>('pauseDownload', { id }),
  pauseAll: () => invoke<{ ok: boolean }>('pauseAll'),
  resumeAll: () => invoke<{ ok: boolean }>('resumeAll'),
  refreshLink: (id: string, url: string) =>
    invoke<{ ok: boolean }>('refreshLink', { id, url }),
  removeDownload: (id: string, deleteFile = false) =>
    invoke<{ ok: boolean }>('removeDownload', { id, deleteFile }),
  removeDownloads: (ids: string[], deleteFile = true) =>
    invoke<{ ok: boolean }>('removeDownloads', { ids, deleteFile }),
  setPriority: (id: string, priority: DownloadPriority) =>
    invoke<{ ok: boolean }>('setPriority', { id, priority }),

  updateSettings: (patch: Partial<AppSettings>) =>
    invoke<AppSettings>('updateSettings', patch),

  pickFolder: (initialDirectory?: string) =>
    invoke<{ path: string | null }>('pickFolder', { initialDirectory }),

  openFile: (id: string) => invoke<{ ok: boolean }>('openFile', { id }),
  openFolder: (id: string) => invoke<{ ok: boolean }>('openFolder', { id }),
  getBridgeInfo: () => invoke<BridgeInfo>('getBridgeInfo'),
  openExtensionFolder: () => invoke<{ ok: boolean; path?: string }>('openExtensionFolder'),
  copyText: (text: string) => invoke<{ ok: boolean }>('copyText', { text }),
  getClipboardUrl: () => invoke<{ url: string | null }>('getClipboardUrl'),
  openExternalUrl: (url: string) => invoke<{ ok: boolean }>('openExternalUrl', { url }),
};
