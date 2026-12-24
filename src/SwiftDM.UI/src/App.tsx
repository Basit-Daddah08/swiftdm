import React, { useEffect, useMemo, useState } from 'react';
import { hostApi, isHostAvailable } from './bridge';
import { NewDownloadModal } from './components/NewDownloadModal';
import { RefreshLinkModal } from './components/RefreshLinkModal';
import { SettingsModal } from './components/SettingsModal';
import {
  formatAddedAt,
  formatBytes,
  formatEta,
  formatSpeed,
  formatTotalSpeed,
} from './format';
import type {
  BrowserCapturePayload,
  DownloadItemView,
  DownloadPriority,
  DownloadStatus,
  EngineSnapshot,
} from './types';

type FilterKey =
  | 'all'
  | 'Video'
  | 'Music'
  | 'Documents'
  | 'Compressed'
  | 'Programs'
  | 'unfinished'
  | 'finished';

const DEFAULT_SNAPSHOT: EngineSnapshot = {
  downloads: [],
  settings: {
    baseDownloadDirectory: 'Downloads',
    dailyDataBudgetBytes: 5 * 1024 * 1024 * 1024,
    speedLimitEnabled: false,
    speedLimitBytesPerSec: 1024 * 1024,
    nightWindowStartHour: 0,
    nightWindowEndHour: 5,
    maxConcurrentDownloads: 3,
    defaultConnections: 32,
    theme: 'light',
    clipboardMonitorEnabled: false,
    bridgePort: 45821,
    bridgeToken: '',
  },
  dailyUsage: {
    date: new Date().toISOString().slice(0, 10),
    bytesDownloaded: 0,
  },
  totalSpeedBytesPerSec: 0,
  isNightWindowActive: false,
  ytDlpAvailable: false,
  ffmpegAvailable: false,
};

function statusPresentation(
  item: DownloadItemView
): { color: string; label: string; action: string } {
  switch (item.status as DownloadStatus) {
    case 'Active':
      return {
        color: 'var(--status-active)',
        label: item.totalBytes > 0 ? `${item.percent}% · Downloading` : 'Downloading…',
        action: 'Pause',
      };
    case 'Paused':
      return {
        color: 'var(--status-paused)',
        label: `${item.percent}% · Paused`,
        action: 'Resume',
      };
    case 'Failed':
      return {
        color: 'var(--status-failed)',
        label: `${item.percent}% · ${item.isLinkExpired ? 'Link expired' : 'Failed'}`,
        action: item.isLinkExpired ? 'Refresh link' : 'Retry',
      };
    case 'Queued':
    case 'NightQueued':
      return {
        color: 'var(--status-queued)',
        label: 'Queued',
        action: 'Start now',
      };
    case 'Done':
      return {
        color: 'var(--status-done)',
        label: 'Complete',
        action: 'Open',
      };
  }
}

function matchesFilter(item: DownloadItemView, key: FilterKey): boolean {
  switch (key) {
    case 'all':
      return true;
    case 'unfinished':
      return item.status !== 'Done';
    case 'finished':
      return item.status === 'Done';
    default:
      return item.category === key;
  }
}

export const App: React.FC = () => {
  const [snapshot, setSnapshot] = useState<EngineSnapshot>(DEFAULT_SNAPSHOT);
  const [filter, setFilter] = useState<FilterKey>('all');
  const [searchQuery, setSearchQuery] = useState('');
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [checkedIds, setCheckedIds] = useState<Set<string>>(() => new Set());
  const [lastCheckedId, setLastCheckedId] = useState<string | null>(null);
  const [deletingChecked, setDeletingChecked] = useState(false);
  const [copiedField, setCopiedField] = useState<'path' | 'url' | null>(null);
  const [showNewModal, setShowNewModal] = useState(false);
  const [capturePayload, setCapturePayload] = useState<BrowserCapturePayload | null>(null);
  const [refreshItem, setRefreshItem] = useState<DownloadItemView | null>(null);
  const [showSettings, setShowSettings] = useState(false);
  const [toastError, setToastError] = useState<string | null>(null);

  const isDark = snapshot.settings.theme === 'dark';

  useEffect(() => {
    const theme = isDark ? 'dark' : 'light';
    document.documentElement.setAttribute('data-theme', theme);
    try {
      localStorage.setItem('swiftdm-theme', theme);
    } catch {
      // ignore
    }
  }, [isDark]);

  useEffect(() => {
    if (!isHostAvailable()) return;

    const unsubSnap = hostApi.onSnapshot((snap) => {
      setSnapshot(snap);
      const validIds = new Set(snap.downloads.map((d) => d.id));
      setCheckedIds((prev) => {
        if (prev.size === 0) return prev;
        let changed = false;
        const next = new Set<string>();
        prev.forEach((id) => {
          if (validIds.has(id)) next.add(id);
          else changed = true;
        });
        return changed ? next : prev;
      });
    });
    const unsubCap = hostApi.onBrowserCapture((payload) => {
      setCapturePayload(payload);
      setShowNewModal(true);
    });

    hostApi
      .getSnapshot()
      .then((snap) => setSnapshot(snap))
      .catch(() => {});

    return () => {
      unsubSnap();
      unsubCap();
    };
  }, []);

  const showError = (err: unknown) => {
    const msg = err instanceof Error ? err.message : String(err);
    setToastError(msg);
    window.setTimeout(() => setToastError((cur) => (cur === msg ? null : cur)), 4500);
  };

  const filteredDownloads = useMemo(() => {
    const q = searchQuery.trim().toLowerCase();
    return snapshot.downloads.filter(
      (d) =>
        matchesFilter(d, filter) &&
        (!q || d.fileName.toLowerCase().includes(q) || d.host.toLowerCase().includes(q))
    );
  }, [snapshot.downloads, filter, searchQuery]);

  const selectedItem = useMemo(() => {
    if (!selectedId) return null;
    return snapshot.downloads.find((d) => d.id === selectedId) ?? null;
  }, [selectedId, snapshot.downloads]);

  const handleCopyField = async (kind: 'path' | 'url', text: string) => {
    try {
      await hostApi.copyText(text);
      setCopiedField(kind);
      window.setTimeout(() => setCopiedField((cur) => (cur === kind ? null : cur)), 1600);
    } catch {
      // ignore
    }
  };

  const handleRowAction = async (item: DownloadItemView) => {
    setSelectedId(item.id);
    try {
      if (item.status === 'Active') {
        await hostApi.pauseDownload(item.id);
      } else if (item.status === 'Done') {
        await hostApi.openFile(item.id);
      } else if (item.status === 'Failed' && item.isLinkExpired) {
        setRefreshItem(item);
      } else {
        await hostApi.startDownload(item.id);
      }
    } catch (err) {
      showError(err);
    }
  };

  const handleToggleSpeedLimit = async () => {
    try {
      await hostApi.updateSettings({
        speedLimitEnabled: !snapshot.settings.speedLimitEnabled,
      });
    } catch (err) {
      showError(err);
    }
  };

  const handleToggleTheme = async () => {
    const nextTheme = isDark ? 'light' : 'dark';
    setSnapshot((prev) => ({
      ...prev,
      settings: { ...prev.settings, theme: nextTheme },
    }));
    try {
      await hostApi.updateSettings({ theme: nextTheme });
    } catch (err) {
      showError(err);
    }
  };

  const handleDeleteSelectedItem = async () => {
    if (!selectedItem) return;
    try {
      await hostApi.removeDownload(selectedItem.id, true);
      setCheckedIds((prev) => {
        if (!prev.has(selectedItem.id)) return prev;
        const next = new Set(prev);
        next.delete(selectedItem.id);
        return next;
      });
    } catch (err) {
      showError(err);
    }
  };

  const toggleRowCheck = (id: string, shiftKey: boolean) => {
    setCheckedIds((prev) => {
      const next = new Set(prev);
      if (shiftKey && lastCheckedId) {
        const idxA = filteredDownloads.findIndex((d) => d.id === lastCheckedId);
        const idxB = filteredDownloads.findIndex((d) => d.id === id);
        if (idxA !== -1 && idxB !== -1) {
          const [start, end] = idxA < idxB ? [idxA, idxB] : [idxB, idxA];
          const shouldCheck = !prev.has(id);
          for (let i = start; i <= end; i++) {
            if (shouldCheck) next.add(filteredDownloads[i].id);
            else next.delete(filteredDownloads[i].id);
          }
          return next;
        }
      }
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
    setLastCheckedId(id);
    setSelectedId(id);
  };

  const visibleCheckedCount = useMemo(
    () => filteredDownloads.filter((d) => checkedIds.has(d.id)).length,
    [filteredDownloads, checkedIds]
  );

  const allVisibleChecked =
    filteredDownloads.length > 0 && visibleCheckedCount === filteredDownloads.length;
  const someVisibleChecked =
    visibleCheckedCount > 0 && visibleCheckedCount < filteredDownloads.length;

  const toggleAllVisible = () => {
    setCheckedIds((prev) => {
      const next = new Set(prev);
      if (allVisibleChecked) {
        filteredDownloads.forEach((d) => next.delete(d.id));
      } else {
        filteredDownloads.forEach((d) => next.add(d.id));
      }
      return next;
    });
  };

  const handleDeleteChecked = async () => {
    const ids = Array.from(checkedIds);
    if (ids.length === 0) return;
    setDeletingChecked(true);
    try {
      await hostApi.removeDownloads(ids, true);
      setCheckedIds(new Set());
      setLastCheckedId(null);
    } catch (err) {
      showError(err);
    } finally {
      setDeletingChecked(false);
    }
  };

  const handleSetPriority = async (id: string, priority: DownloadPriority) => {
    setSnapshot((prev) => ({
      ...prev,
      downloads: prev.downloads.map((d) => (d.id === id ? { ...d, priority } : d)),
    }));
    try {
      await hostApi.setPriority(id, priority);
    } catch (err) {
      showError(err);
    }
  };

  const handleOpenFolder = async () => {
    if (!selectedItem) return;
    try {
      await hostApi.openFolder(selectedItem.id);
    } catch (err) {
      showError(err);
    }
  };

  const libraryNav: Array<[FilterKey, string]> = [
    ['all', 'All downloads'],
    ['Video', 'Video'],
    ['Music', 'Music'],
    ['Documents', 'Documents'],
    ['Compressed', 'Compressed'],
    ['Programs', 'Programs'],
  ];

  const statusNav: Array<[FilterKey, string]> = [
    ['unfinished', 'Unfinished'],
    ['finished', 'Finished'],
  ];

  const speedLimitLabel = snapshot.settings.speedLimitEnabled
    ? formatBytes(snapshot.settings.speedLimitBytesPerSec, 1) + '/s'
    : 'Off';

  const selectedLook = selectedItem ? statusPresentation(selectedItem) : null;

  return (
    <div
      style={{
        display: 'flex',
        width: '100%',
        height: '100vh',
        overflow: 'hidden',
        background: 'var(--bg)',
        color: 'var(--text)',
      }}
    >
      {/* Left sidebar */}
      <nav
        aria-label="Library"
        style={{
          width: 232,
          flex: 'none',
          padding: '20px 12px',
          background: 'var(--bg-sidebar)',
          borderRight: '1px solid var(--border)',
          display: 'flex',
          flexDirection: 'column',
          gap: 22,
          overflowY: 'auto',
        }}
      >
        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'space-between',
            padding: '0 6px 0 10px',
          }}
        >
          {/* Adaptive Swift SVG wordmark (exact paths from swift-logo.svg) */}
          <svg
            xmlns="http://www.w3.org/2000/svg"
            height="25"
            viewBox="0 -81.3 366.0 88.5"
            role="img"
            aria-label="Swift"
            style={{ display: 'block', width: 'auto', userSelect: 'none' }}
          >
            <path
              transform="translate(-4.21 -91.86) scale(1.0531)"
              fill="var(--accent)"
              d="M50 94C43 89 40 81 41 71C23 63 7 43 4 10C17 32 30 43 44 45L37 14L50 29L63 14L56 45C70 43 83 32 96 10C93 43 77 63 59 71C60 81 57 89 50 94Z"
            />
            <path
              transform="translate(115.49 0)"
              fill="var(--text)"
              d="M27.6 1.7Q16.4 1.7 10.1 -3.1Q3.7 -7.8 3.4 -16.2H15.9Q16.2 -13.4 19 -11.1Q21.8 -8.8 27.8 -8.8Q32.8 -8.8 35.8 -10.6Q38.7 -12.4 38.7 -15.5Q38.7 -18.2 36.5 -19.8Q34.2 -21.4 28.8 -21.9L24 -22.4Q14.9 -23.4 10 -27.6Q5.1 -31.8 5.1 -38.8Q5.1 -44.4 7.9 -48.2Q10.7 -52 15.7 -54Q20.6 -55.9 27 -55.9Q37 -55.9 43.2 -51.5Q49.4 -47.1 49.7 -38.6H37.2Q37 -41.4 34.4 -43.4Q31.8 -45.4 26.9 -45.4Q22.5 -45.4 20.1 -43.7Q17.7 -42 17.7 -39.3Q17.7 -36.7 19.6 -35.3Q21.6 -33.9 26 -33.4L30.8 -32.9Q40.4 -31.9 45.9 -27.6Q51.3 -23.3 51.3 -16Q51.3 -10.6 48.4 -6.7Q45.4 -2.7 40.1 -0.5Q34.8 1.7 27.6 1.7ZM70.7 0 55.9 -54.3H69.4L80.5 -11.4H82.6L90.7 -52.5H106.7L116 -11.4H118.1L128 -54.3H140.6L127.5 0H107.6L98.6 -38.9L90.6 0ZM153.1 0V-43.9H145.5V-54.3H167V0ZM158.2 -60.8Q154.1 -60.8 152.2 -63Q150.2 -65.1 150.2 -68.4Q150.2 -71.7 152.2 -73.8Q154.1 -75.9 158.2 -75.9Q162.3 -75.9 164.2 -73.8Q166.1 -71.7 166.1 -68.4Q166.1 -65.1 164.2 -63Q162.3 -60.8 158.2 -60.8ZM183.3 0V-43.2H176.5V-53.4H183.3V-55.6Q183.3 -64.9 188.5 -69.3Q193.6 -73.8 203.7 -73.8H210.5V-63.1H202.7Q199.6 -63.1 198 -61.5Q196.3 -59.8 196.3 -56.8V-53.4H211.4V-43.2H196.3V0ZM242.7 0.7Q235.2 0.7 230.4 -1.2Q225.5 -3.2 223.1 -7.8Q220.7 -12.5 220.7 -20.4V-44.1H212.1V-54.3H220.8V-69.6H233.8V-54.3H250.5V-44.1H233.7V-19.5Q233.7 -15.5 235.9 -13.4Q238 -11.2 242 -11.2H250.5V0.7Z"
            />
          </svg>

          <div style={{ display: 'flex', alignItems: 'center', gap: 2 }}>
            <button
              type="button"
              className="icon-btn"
              title={isDark ? 'Switch to light mode' : 'Switch to dark mode'}
              aria-label={isDark ? 'Switch to light mode' : 'Switch to dark mode'}
              onClick={handleToggleTheme}
            >
              {isDark ? (
                <svg width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                  <circle cx="12" cy="12" r="4" />
                  <path d="M12 2v2M12 20v2M4.93 4.93l1.41 1.41M17.66 17.66l1.41 1.41M2 12h2M20 12h2M6.34 17.66l-1.41 1.41M19.07 4.93l-1.41 1.41" />
                </svg>
              ) : (
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                  <path d="M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z" />
                </svg>
              )}
            </button>
            <button
              type="button"
              className="icon-btn"
              title="Settings"
              aria-label="Settings"
              onClick={() => setShowSettings(true)}
            >
              <svg width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2">
                <circle cx="12" cy="12" r="3" />
                <path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 0 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z" />
              </svg>
            </button>
          </div>
        </div>

        <div style={{ display: 'flex', flexDirection: 'column', gap: 2 }}>
          <div style={{ padding: '0 10px 4px', fontSize: 12, color: 'var(--text-muted)' }}>
            Library
          </div>
          {libraryNav.map(([key, label]) => {
            const count = snapshot.downloads.filter((d) => matchesFilter(d, key)).length;
            const active = filter === key;
            return (
              <button
                key={key}
                type="button"
                aria-pressed={active}
                onClick={() => setFilter(key)}
                className={`nav-btn${active ? ' active' : ''}`}
                style={{
                  display: 'flex',
                  justifyContent: 'space-between',
                  alignItems: 'center',
                  minHeight: 36,
                  padding: '0 10px',
                  border: 0,
                  borderRadius: 6,
                  background: active ? 'var(--bg-elevated)' : 'transparent',
                  fontWeight: active ? 600 : 400,
                  textAlign: 'left',
                }}
              >
                <span>{label}</span>
                <span className="mono" style={{ fontSize: 12, color: 'var(--text-muted)' }}>
                  {count}
                </span>
              </button>
            );
          })}
        </div>

        <div style={{ display: 'flex', flexDirection: 'column', gap: 2 }}>
          <div style={{ padding: '0 10px 4px', fontSize: 12, color: 'var(--text-muted)' }}>
            Status
          </div>
          {statusNav.map(([key, label]) => {
            const count = snapshot.downloads.filter((d) => matchesFilter(d, key)).length;
            const active = filter === key;
            return (
              <button
                key={key}
                type="button"
                aria-pressed={active}
                onClick={() => setFilter(key)}
                className={`nav-btn${active ? ' active' : ''}`}
                style={{
                  display: 'flex',
                  justifyContent: 'space-between',
                  alignItems: 'center',
                  minHeight: 36,
                  padding: '0 10px',
                  border: 0,
                  borderRadius: 6,
                  background: active ? 'var(--bg-elevated)' : 'transparent',
                  fontWeight: active ? 600 : 400,
                  textAlign: 'left',
                }}
              >
                <span>{label}</span>
                <span className="mono" style={{ fontSize: 12, color: 'var(--text-muted)' }}>
                  {count}
                </span>
              </button>
            );
          })}
        </div>
      </nav>

      {/* Main content area */}
      <main style={{ flex: 1, minWidth: 0, display: 'flex', flexDirection: 'column' }}>
        {/* Top toolbar */}
        <div
          style={{
            display: 'flex',
            flexWrap: 'wrap',
            alignItems: 'center',
            gap: 8,
            padding: '16px 20px',
            borderBottom: '1px solid var(--border)',
          }}
        >
          <button
            type="button"
            className="btn-primary"
            onClick={() => {
              setCapturePayload(null);
              setShowNewModal(true);
            }}
          >
            + New download
          </button>
          <button
            type="button"
            className="btn-secondary"
            onClick={() => hostApi.resumeAll().catch(showError)}
          >
            Resume all
          </button>
          <button
            type="button"
            className="btn-secondary"
            onClick={() => hostApi.pauseAll().catch(showError)}
          >
            Pause all
          </button>
          {checkedIds.size > 0 && (
            <button
              type="button"
              className="btn-danger"
              disabled={deletingChecked}
              onClick={handleDeleteChecked}
              title="Permanently delete selected downloads and all associated files from disk"
            >
              <svg
                width="16"
                height="16"
                viewBox="0 0 24 24"
                fill="none"
                stroke="currentColor"
                strokeWidth="2.1"
                strokeLinecap="round"
                strokeLinejoin="round"
                aria-hidden="true"
              >
                <path d="M3 6h18" />
                <path d="M8 6V4a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v2" />
                <path d="M6 6l1 14a2 2 0 0 0 2 2h6a2 2 0 0 0 2-2l1-14" />
                <path d="M10 11v6" />
                <path d="M14 11v6" />
              </svg>
              <span>
                {deletingChecked
                  ? 'Deleting…'
                  : checkedIds.size === 1
                    ? 'Delete'
                    : `Delete (${checkedIds.size})`}
              </span>
            </button>
          )}
          <div style={{ flex: '1 1 20px' }} />
          <input
            type="search"
            aria-label="Search downloads"
            placeholder="Search downloads"
            value={searchQuery}
            onChange={(e) => setSearchQuery(e.target.value)}
            style={{
              height: 40,
              width: 220,
              padding: '0 12px',
              border: '1px solid var(--border-strong)',
              borderRadius: 7,
            }}
          />
          <button
            type="button"
            aria-pressed={snapshot.settings.speedLimitEnabled}
            onClick={handleToggleSpeedLimit}
            className="btn-secondary"
            style={{
              background: snapshot.settings.speedLimitEnabled
                ? 'var(--bg-amber)'
                : 'var(--bg-elevated)',
            }}
          >
            Speed limit: {speedLimitLabel}
          </button>
          <div
            className="mono"
            style={{
              minWidth: 96,
              textAlign: 'right',
              fontSize: 16,
              fontWeight: 500,
            }}
          >
            {formatTotalSpeed(snapshot.totalSpeedBytesPerSec)}
          </div>
        </div>

        {toastError && (
          <div
            style={{
              padding: '8px 20px',
              background: 'var(--bg-danger-soft)',
              color: 'var(--status-failed)',
              borderBottom: '1px solid var(--border-danger-soft)',
              fontSize: 13,
              display: 'flex',
              justifyContent: 'space-between',
              alignItems: 'center',
            }}
          >
            <span>{toastError}</span>
            <button
              type="button"
              onClick={() => setToastError(null)}
              style={{
                border: 0,
                background: 'transparent',
                color: 'var(--status-failed)',
                fontWeight: 600,
              }}
            >
              Dismiss
            </button>
          </div>
        )}

        {/* Download list table */}
        <div style={{ flex: 1, overflowY: 'auto', overflowX: 'auto' }}>
          <div style={{ minWidth: 820 }}>
            <div
              style={{
                position: 'sticky',
                top: 0,
                zIndex: 2,
                background: 'var(--bg)',
                display: 'grid',
                gridTemplateColumns: '28px minmax(0,1fr) 82px 210px 92px 76px 116px',
                gap: 14,
                alignItems: 'center',
                height: 36,
                padding: '0 20px',
                borderBottom: '1px solid var(--border)',
                fontSize: 12,
                color: 'var(--text-muted)',
              }}
            >
              <button
                type="button"
                role="checkbox"
                aria-checked={
                  allVisibleChecked ? 'true' : someVisibleChecked ? 'mixed' : 'false'
                }
                aria-label="Select all downloads"
                onClick={toggleAllVisible}
                disabled={filteredDownloads.length === 0}
                className={`row-checkbox${
                  allVisibleChecked ? ' checked' : someVisibleChecked ? ' indeterminate' : ''
                }`}
              >
                {allVisibleChecked && (
                  <svg width="12" height="12" viewBox="0 0 12 12" fill="none" stroke="currentColor" strokeWidth="2.1" strokeLinecap="round" strokeLinejoin="round">
                    <path d="M2.2 6.2L4.8 8.8L9.8 3.2" />
                  </svg>
                )}
                {someVisibleChecked && (
                  <svg width="10" height="10" viewBox="0 0 10 10" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round">
                    <path d="M2 5h6" />
                  </svg>
                )}
              </button>
              <span>File</span>
              <span>Size</span>
              <span>Progress</span>
              <span>Speed</span>
              <span>Left</span>
              <span />
            </div>

            {filteredDownloads.map((item) => {
              const look = statusPresentation(item);
              const isSelected = selectedItem?.id === item.id;
              const isChecked = checkedIds.has(item.id);
              const isRunning = item.status === 'Active';

              return (
                <div
                  key={item.id}
                  className={`row-item${isSelected || isChecked ? ' selected' : ''}`}
                  style={{
                    display: 'grid',
                    gridTemplateColumns: '28px minmax(0,1fr) 82px 210px 92px 76px 116px',
                    gap: 14,
                    alignItems: 'center',
                    height: 60,
                    padding: '0 20px',
                    borderBottom: '1px solid var(--border-row)',
                  }}
                >
                  <button
                    type="button"
                    role="checkbox"
                    aria-checked={isChecked}
                    aria-label={`Select ${item.fileName}`}
                    onClick={(e) => {
                      e.stopPropagation();
                      toggleRowCheck(item.id, e.shiftKey);
                    }}
                    className={`row-checkbox${isChecked ? ' checked' : ''}`}
                  >
                    {isChecked && (
                      <svg width="12" height="12" viewBox="0 0 12 12" fill="none" stroke="currentColor" strokeWidth="2.1" strokeLinecap="round" strokeLinejoin="round">
                        <path d="M2.2 6.2L4.8 8.8L9.8 3.2" />
                      </svg>
                    )}
                  </button>
                  <button
                    type="button"
                    onClick={() => setSelectedId(item.id)}
                    style={{
                      display: 'flex',
                      alignItems: 'center',
                      gap: 12,
                      height: '100%',
                      minWidth: 0,
                      padding: 0,
                      border: 0,
                      background: 'transparent',
                      textAlign: 'left',
                    }}
                  >
                    <span
                      className="mono"
                      style={{
                        flex: 'none',
                        width: 40,
                        height: 32,
                        display: 'flex',
                        alignItems: 'center',
                        justifyContent: 'center',
                        borderRadius: 5,
                        border: '1px solid var(--border-strong)',
                        background: 'var(--bg-elevated)',
                        fontSize: 11,
                        fontWeight: 500,
                      }}
                    >
                      {item.extension}
                    </span>
                    <span style={{ minWidth: 0, display: 'flex', flexDirection: 'column' }}>
                      <span
                        style={{
                          whiteSpace: 'nowrap',
                          overflow: 'hidden',
                          textOverflow: 'ellipsis',
                          fontWeight: 500,
                        }}
                      >
                        {item.fileName}
                      </span>
                      <span style={{ fontSize: 12, color: 'var(--text-muted)', display: 'flex', alignItems: 'center', gap: 6 }}>
                        <span>{item.host}</span>
                        {item.priority === 'High' && (
                          <span
                            className="mono"
                            style={{
                              fontSize: 10,
                              fontWeight: 600,
                              padding: '1px 5px',
                              borderRadius: 4,
                              background: 'var(--bg-selected)',
                              color: 'var(--accent-link)',
                            }}
                          >
                            HIGH
                          </span>
                        )}
                        {item.priority === 'Low' && (
                          <span
                            className="mono"
                            style={{
                              fontSize: 10,
                              fontWeight: 500,
                              padding: '1px 5px',
                              borderRadius: 4,
                              background: 'var(--bg-track)',
                              color: 'var(--text-muted)',
                            }}
                          >
                            LOW
                          </span>
                        )}
                      </span>
                    </span>
                  </button>

                  <span className="mono" style={{ fontSize: 13 }}>
                    {formatBytes(item.totalBytes)}
                  </span>

                  <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
                    <div
                      style={{
                        height: 6,
                        borderRadius: 3,
                        background: 'var(--bg-track)',
                        overflow: 'hidden',
                      }}
                    >
                      <div
                        style={{
                          width: `${item.percent}%`,
                          height: '100%',
                          borderRadius: 3,
                          background: look.color,
                          transition: 'width 0.2s linear',
                        }}
                      />
                    </div>
                    <span style={{ fontSize: 12, color: look.color }}>{look.label}</span>
                  </div>

                  <span className="mono" style={{ fontSize: 13 }}>
                    {isRunning ? formatSpeed(item.speedBytesPerSec) : '—'}
                  </span>

                  <span className="mono" style={{ fontSize: 13 }}>
                    {isRunning ? formatEta(item.etaSeconds) : '—'}
                  </span>

                  <button
                    type="button"
                    onClick={() => handleRowAction(item)}
                    className="btn-secondary"
                    style={{
                      height: 36,
                      width: '100%',
                      borderRadius: 6,
                      fontSize: 13,
                      padding: '0 10px',
                    }}
                  >
                    {look.action}
                  </button>
                </div>
              );
            })}

            {filteredDownloads.length === 0 && (
              <div style={{ padding: '52px 20px', textAlign: 'center', color: 'var(--text-muted)' }}>
                Nothing here. Use <strong>+ New download</strong> to add a link.
              </div>
            )}
          </div>
        </div>

        {/* Bottom details panel — shown when a download row is tapped */}
        {selectedItem && selectedLook && (
          <section
            aria-label="Selected download"
            style={{
              padding: '18px 22px 20px',
              borderTop: '1px solid var(--border)',
              background: 'var(--bg-panel)',
              display: 'flex',
              flexDirection: 'column',
              gap: 14,
            }}
          >
            <div
              style={{
                display: 'flex',
                alignItems: 'flex-start',
                gap: 18,
              }}
            >
              {/* Stylized folder icon — click to open folder */}
              <button
                type="button"
                onClick={handleOpenFolder}
                title="Open containing folder"
                style={{
                  flex: 'none',
                  padding: 0,
                  border: 0,
                  background: 'transparent',
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  marginTop: 2,
                }}
              >
                <svg width="58" height="68" viewBox="0 0 64 76" fill="none" aria-hidden="true">
                  <path d="M8 10L26 10L31 16H54C56.2 16 58 17.8 58 20V60C58 62.2 56.2 64 54 64H10C7.8 64 6 62.2 6 60V12C6 10.9 6.9 10 8 10Z" fill="#E8C76A" />
                  <path d="M6 12C6 10.9 6.9 10 8 10L22 18V70L8 62C6.8 61.3 6 60 6 58.6V12Z" fill="#F5DF96" />
                  <path d="M22 18L56 18C57.1 18 58 18.9 58 20V60C58 62.2 56.2 64 54 64H22V18Z" fill="#F0D27A" />
                </svg>
              </button>

              {/* File metadata block */}
              <div
                style={{
                  flex: 1,
                  minWidth: 0,
                  display: 'flex',
                  flexDirection: 'column',
                  gap: 6,
                }}
              >
                {/* Row 1: File name */}
                <div
                  style={{
                    fontSize: 16,
                    fontWeight: 600,
                    color: 'var(--text)',
                    whiteSpace: 'nowrap',
                    overflow: 'hidden',
                    textOverflow: 'ellipsis',
                  }}
                >
                  {selectedItem.fileName}
                </div>

                {/* Row 2: Save folder path + copy icon */}
                <div
                  style={{
                    display: 'flex',
                    alignItems: 'center',
                    gap: 8,
                    color: 'var(--text-muted)',
                    fontSize: 13,
                    minWidth: 0,
                  }}
                >
                  <span
                    className="mono"
                    style={{
                      fontSize: 12.5,
                      whiteSpace: 'nowrap',
                      overflow: 'hidden',
                      textOverflow: 'ellipsis',
                    }}
                    title={selectedItem.saveDirectory}
                  >
                    {selectedItem.saveDirectory}
                  </span>
                  <button
                    type="button"
                    onClick={() => handleCopyField('path', selectedItem.saveDirectory)}
                    title="Copy folder path"
                    aria-label="Copy folder path"
                    style={{
                      flex: 'none',
                      display: 'inline-flex',
                      alignItems: 'center',
                      gap: 4,
                      padding: '2px 5px',
                      border: 0,
                      borderRadius: 4,
                      background: 'transparent',
                      color: copiedField === 'path' ? 'var(--status-done)' : 'var(--text-muted)',
                    }}
                  >
                    {copiedField === 'path' ? (
                      <span style={{ fontSize: 11, fontWeight: 600 }}>Copied</span>
                    ) : (
                      <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                        <rect x="9" y="9" width="13" height="13" rx="2" ry="2" />
                        <path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1" />
                      </svg>
                    )}
                  </button>
                </div>

                {/* Row 3: Downloaded | Added at | Connections | Priority */}
                <div
                  style={{
                    display: 'flex',
                    flexWrap: 'wrap',
                    alignItems: 'center',
                    gap: '6px 22px',
                    fontSize: 13,
                    color: 'var(--text-muted)',
                    marginTop: 2,
                  }}
                >
                  <span>
                    Downloaded:{' '}
                    <strong className="mono" style={{ color: 'var(--text)', fontWeight: 500 }}>
                      {formatBytes(selectedItem.downloadedBytes)}
                      {selectedItem.totalBytes > 0 && selectedItem.status !== 'Done'
                        ? ` / ${formatBytes(selectedItem.totalBytes)}`
                        : ''}
                    </strong>
                  </span>
                  <span>
                    Added at:{' '}
                    <strong style={{ color: 'var(--text)', fontWeight: 500 }}>
                      {formatAddedAt(selectedItem.createdAtUtc)}
                    </strong>
                  </span>
                  <span>
                    Connections:{' '}
                    <strong className="mono" style={{ color: 'var(--text)', fontWeight: 500 }}>
                      {selectedItem.segments.length || selectedItem.requestedConnections}
                    </strong>
                  </span>
                  <span style={{ display: 'inline-flex', alignItems: 'center', gap: 6 }}>
                    <span>Priority:</span>
                    <span
                      role="group"
                      aria-label="Download priority"
                      style={{
                        display: 'inline-flex',
                        borderRadius: 6,
                        border: '1px solid var(--border-strong)',
                        overflow: 'hidden',
                        background: 'var(--bg-input)',
                      }}
                    >
                      {(['Low', 'Normal', 'High'] as const).map((level) => {
                        const active = (selectedItem.priority || 'Normal') === level;
                        return (
                          <button
                            key={level}
                            type="button"
                            aria-pressed={active}
                            onClick={() => handleSetPriority(selectedItem.id, level)}
                            style={{
                              height: 24,
                              padding: '0 9px',
                              border: 0,
                              borderRight: level !== 'High' ? '1px solid var(--border)' : 'none',
                              background: active ? 'var(--accent)' : 'transparent',
                              color: active ? '#FFFFFF' : 'var(--text-muted)',
                              fontSize: 12,
                              fontWeight: active ? 600 : 400,
                              lineHeight: 1,
                              transition: 'background-color 0.12s ease, color 0.12s ease',
                            }}
                          >
                            {level}
                          </button>
                        );
                      })}
                    </span>
                  </span>
                </div>

                {/* Row 4: Clickable source URL + copy icon */}
                <div
                  style={{
                    display: 'flex',
                    alignItems: 'center',
                    gap: 8,
                    fontSize: 13,
                    color: 'var(--text-muted)',
                    minWidth: 0,
                  }}
                >
                  <span style={{ flex: 'none' }}>File:</span>
                  <button
                    type="button"
                    onClick={() => hostApi.openExternalUrl(selectedItem.finalUrl).catch(showError)}
                    title={selectedItem.finalUrl}
                    className="mono"
                    style={{
                      padding: 0,
                      border: 0,
                      background: 'transparent',
                      color: 'var(--accent-link)',
                      textDecoration: 'underline',
                      fontSize: 12.5,
                      whiteSpace: 'nowrap',
                      overflow: 'hidden',
                      textOverflow: 'ellipsis',
                      textAlign: 'left',
                      minWidth: 0,
                    }}
                  >
                    {selectedItem.finalUrl}
                  </button>
                  <button
                    type="button"
                    onClick={() => handleCopyField('url', selectedItem.finalUrl)}
                    title="Copy download link"
                    aria-label="Copy download link"
                    style={{
                      flex: 'none',
                      display: 'inline-flex',
                      alignItems: 'center',
                      gap: 4,
                      padding: '2px 5px',
                      border: 0,
                      borderRadius: 4,
                      background: 'transparent',
                      color: copiedField === 'url' ? 'var(--status-done)' : 'var(--text-muted)',
                    }}
                  >
                    {copiedField === 'url' ? (
                      <span style={{ fontSize: 11, fontWeight: 600 }}>Copied</span>
                    ) : (
                      <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                        <rect x="9" y="9" width="13" height="13" rx="2" ry="2" />
                        <path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1" />
                      </svg>
                    )}
                  </button>
                </div>
              </div>

              {/* Right-side actions + dismiss */}
              <div style={{ display: 'flex', alignItems: 'center', gap: 8, flex: 'none' }}>
                <button
                  type="button"
                  className="btn-dark"
                  onClick={() => handleRowAction(selectedItem)}
                >
                  {selectedLook.action}
                </button>
                <button
                  type="button"
                  className="btn-secondary"
                  style={{ height: 36, borderRadius: 6 }}
                  onClick={handleOpenFolder}
                >
                  Open folder
                </button>
                <button
                  type="button"
                  className="btn-secondary"
                  style={{ height: 36, borderRadius: 6, color: 'var(--status-failed)' }}
                  onClick={handleDeleteSelectedItem}
                  title="Delete this download and all its files from disk"
                >
                  <svg
                    width="15"
                    height="15"
                    viewBox="0 0 24 24"
                    fill="none"
                    stroke="currentColor"
                    strokeWidth="2.1"
                    strokeLinecap="round"
                    strokeLinejoin="round"
                    aria-hidden="true"
                  >
                    <path d="M3 6h18" />
                    <path d="M8 6V4a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v2" />
                    <path d="M6 6l1 14a2 2 0 0 0 2 2h6a2 2 0 0 0 2-2l1-14" />
                    <path d="M10 11v6" />
                    <path d="M14 11v6" />
                  </svg>
                  Delete
                </button>
                <button
                  type="button"
                  className="icon-btn"
                  onClick={() => setSelectedId(null)}
                  title="Close details"
                  aria-label="Close details"
                  style={{ fontSize: 18, lineHeight: 1 }}
                >
                  ×
                </button>
              </div>
            </div>

            {/* Live multi-segment progress bar */}
            <div style={{ display: 'flex', flexDirection: 'column', gap: 4 }}>
              <div style={{ display: 'flex', gap: 2, height: 14 }}>
                {(selectedItem.segments.length > 0
                  ? selectedItem.segments
                  : [{ index: 1, percent: selectedItem.percent, status: 'Pending' }]
                ).map((seg) => (
                  <div
                    key={seg.index}
                    title={`Segment #${seg.index}: ${selectedItem.status === 'Done' ? 100 : seg.percent}%`}
                    style={{
                      flex: 1,
                      borderRadius: 3,
                      background: 'var(--bg-track)',
                      overflow: 'hidden',
                    }}
                  >
                    <div
                      style={{
                        width: `${selectedItem.status === 'Done' ? 100 : seg.percent}%`,
                        height: '100%',
                        background: selectedLook.color,
                        transition: 'width 0.2s linear',
                      }}
                    />
                  </div>
                ))}
              </div>
              {selectedItem.errorMessage && (
                <div style={{ fontSize: 12, color: 'var(--status-failed)' }}>
                  {selectedItem.errorMessage}
                </div>
              )}
            </div>
          </section>
        )}
      </main>

      {showNewModal && (
        <NewDownloadModal
          settings={snapshot.settings}
          initialCapture={capturePayload}
          onClose={() => {
            setShowNewModal(false);
            setCapturePayload(null);
          }}
          onAdded={(id) => setSelectedId(id)}
        />
      )}

      {refreshItem && (
        <RefreshLinkModal
          item={refreshItem}
          onClose={() => setRefreshItem(null)}
        />
      )}

      {showSettings && (
        <SettingsModal
          settings={snapshot.settings}
          onClose={() => setShowSettings(false)}
        />
      )}
    </div>
  );
};
