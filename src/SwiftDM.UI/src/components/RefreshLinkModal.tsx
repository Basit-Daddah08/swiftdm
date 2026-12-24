import React, { useState } from 'react';
import { hostApi } from '../bridge';
import type { DownloadItemView } from '../types';

interface RefreshLinkModalProps {
  item: DownloadItemView;
  onClose: () => void;
}

export const RefreshLinkModal: React.FC<RefreshLinkModalProps> = ({ item, onClose }) => {
  const [newUrl, setNewUrl] = useState(item.url);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setSaving(true);
    setError(null);
    try {
      await hostApi.refreshLink(item.id, newUrl.trim());
      onClose();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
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
        onSubmit={handleSubmit}
        style={{
          width: 520,
          maxWidth: '100%',
          padding: 28,
          display: 'flex',
          flexDirection: 'column',
          gap: 16,
        }}
      >
        <h1 style={{ margin: 0, fontSize: 20, fontWeight: 600 }}>Refresh download link</h1>
        <p style={{ margin: 0, color: 'var(--text-muted)', lineHeight: 1.5 }}>
          Paste a fresh URL for <strong>{item.fileName}</strong>. Existing progress ({item.percent}
          %) is kept and the download will resume from where it stopped.
        </p>

        <label style={{ display: 'flex', flexDirection: 'column', gap: 6, fontWeight: 500 }}>
          New link
          <input
            type="url"
            autoFocus
            required
            value={newUrl}
            onChange={(e) => setNewUrl(e.target.value)}
            className="mono"
            style={{
              height: 42,
              width: '100%',
              padding: '0 12px',
              border: '1px solid var(--border-strong)',
              borderRadius: 7,
              fontSize: 12,
              fontWeight: 400,
            }}
          />
        </label>

        {error && (
          <div style={{ padding: '10px 12px', borderRadius: 7, background: 'var(--bg-danger-soft)', color: 'var(--status-failed)', fontSize: 13 }}>
            {error}
          </div>
        )}

        <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8 }}>
          <button type="button" className="btn-secondary" onClick={onClose}>
            Cancel
          </button>
          <button type="submit" className="btn-primary" disabled={saving || !newUrl.trim()}>
            {saving ? 'Resuming…' : 'Update & resume'}
          </button>
        </div>
      </form>
    </div>
  );
};
