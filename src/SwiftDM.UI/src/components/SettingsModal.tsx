import React, { useState } from 'react';
import { hostApi } from '../bridge';
import type { AppSettings } from '../types';

interface SettingsModalProps {
  settings: AppSettings;
  onClose: () => void;
}

export const SettingsModal: React.FC<SettingsModalProps> = ({ settings, onClose }) => {
  const [baseDir, setBaseDir] = useState(settings.baseDownloadDirectory);
  const [speedLimitMb, setSpeedLimitMb] = useState(
    String(Math.round((settings.speedLimitBytesPerSec / (1024 * 1024)) * 100) / 100)
  );
  const [maxConcurrent, setMaxConcurrent] = useState(settings.maxConcurrentDownloads);
  const [defaultConns, setDefaultConns] = useState(settings.defaultConnections || 32);
  const [theme, setTheme] = useState<'light' | 'dark'>(
    settings.theme === 'dark' ? 'dark' : 'light'
  );
  const [clipboardMonitor, setClipboardMonitor] = useState(settings.clipboardMonitorEnabled);
  const [saving, setSaving] = useState(false);

  const handleBrowseDir = async () => {
    try {
      const res = await hostApi.pickFolder(baseDir);
      if (res.path) setBaseDir(res.path);
    } catch {
      // cancelled
    }
  };

  const handleThemePick = async (next: 'light' | 'dark') => {
    setTheme(next);
    document.documentElement.setAttribute('data-theme', next);
    try {
      localStorage.setItem('swiftdm-theme', next);
      await hostApi.updateSettings({ theme: next });
    } catch {
      // ignore
    }
  };

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault();
    setSaving(true);
    try {
      const parsedSpeedMb = Math.max(0.05, Number.parseFloat(speedLimitMb) || 1);
      await hostApi.updateSettings({
        baseDownloadDirectory: baseDir,
        speedLimitBytesPerSec: Math.round(parsedSpeedMb * 1024 * 1024),
        maxConcurrentDownloads: maxConcurrent,
        defaultConnections: defaultConns,
        theme,
        clipboardMonitorEnabled: clipboardMonitor,
      });
      onClose();
    } finally {
      setSaving(false);
    }
  };

  return (
    <div
      className="modal-backdrop"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <form
        className="modal-card"
        onSubmit={handleSave}
        style={{
          width: 540,
          maxWidth: '100%',
          padding: 28,
          display: 'flex',
          flexDirection: 'column',
          gap: 16,
        }}
      >
        <h1 style={{ margin: 0, fontSize: 22, fontWeight: 600 }}>Settings</h1>

        {/* Appearance selector */}
        <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
          <span style={{ fontWeight: 500 }}>Appearance</span>
          <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
            {(['light', 'dark'] as const).map((mode) => {
              const active = theme === mode;
              return (
                <button
                  key={mode}
                  type="button"
                  aria-pressed={active}
                  onClick={() => handleThemePick(mode)}
                  style={{
                    height: 38,
                    borderRadius: 7,
                    border: `1px solid ${active ? 'var(--accent)' : 'var(--border-strong)'}`,
                    background: active ? 'var(--bg-selected)' : 'var(--bg-input)',
                    fontWeight: active ? 600 : 400,
                    textTransform: 'capitalize',
                  }}
                >
                  {mode} mode
                </button>
              );
            })}
          </div>
        </div>

        <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
          <span style={{ fontWeight: 500 }}>Default download folder</span>
          <div style={{ display: 'flex', gap: 8 }}>
            <input
              type="text"
              value={baseDir}
              onChange={(e) => setBaseDir(e.target.value)}
              className="mono"
              style={{
                flex: 1,
                height: 40,
                padding: '0 12px',
                border: '1px solid var(--border-strong)',
                borderRadius: 7,
                fontSize: 12,
              }}
            />
            <button type="button" className="btn-secondary" onClick={handleBrowseDir}>
              Browse…
            </button>
          </div>
        </div>

        <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr 1fr', gap: 12 }}>
          <label style={{ display: 'flex', flexDirection: 'column', gap: 6, fontWeight: 500, fontSize: 13 }}>
            Speed limit (MB/s)
            <input
              type="number"
              step="0.25"
              min="0.05"
              value={speedLimitMb}
              onChange={(e) => setSpeedLimitMb(e.target.value)}
              className="mono"
              style={{
                height: 38,
                padding: '0 10px',
                border: '1px solid var(--border-strong)',
                borderRadius: 7,
                fontWeight: 400,
              }}
            />
          </label>

          <label style={{ display: 'flex', flexDirection: 'column', gap: 6, fontWeight: 500, fontSize: 13 }}>
            Max active
            <select
              value={maxConcurrent}
              onChange={(e) => setMaxConcurrent(Number(e.target.value))}
              style={{
                height: 38,
                padding: '0 8px',
                border: '1px solid var(--border-strong)',
                borderRadius: 7,
              }}
            >
              {[1, 2, 3, 4, 5, 8].map((v) => (
                <option key={v} value={v}>
                  {v}
                </option>
              ))}
            </select>
          </label>

          <label style={{ display: 'flex', flexDirection: 'column', gap: 6, fontWeight: 500, fontSize: 13 }}>
            Connections
            <select
              value={defaultConns}
              onChange={(e) => setDefaultConns(Number(e.target.value))}
              style={{
                height: 38,
                padding: '0 8px',
                border: '1px solid var(--border-strong)',
                borderRadius: 7,
              }}
            >
              {[4, 8, 16, 32].map((v) => (
                <option key={v} value={v}>
                  {v}
                </option>
              ))}
            </select>
          </label>
        </div>

        <label style={{ display: 'flex', alignItems: 'center', gap: 10, cursor: 'pointer' }}>
          <input
            type="checkbox"
            checked={clipboardMonitor}
            onChange={(e) => setClipboardMonitor(e.target.checked)}
            style={{ width: 16, height: 16 }}
          />
          <span>Monitor clipboard automatically in the background for file links</span>
        </label>

        <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8, marginTop: 4 }}>
          <button type="button" className="btn-secondary" onClick={onClose}>
            Cancel
          </button>
          <button type="submit" className="btn-primary" disabled={saving}>
            {saving ? 'Saving…' : 'Save settings'}
          </button>
        </div>
      </form>
    </div>
  );
};
