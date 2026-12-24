import React, { useEffect, useMemo, useRef, useState } from 'react';
import { hostApi } from '../bridge';
import { formatBytes } from '../format';
import type {
  AppSettings,
  BrowserCapturePayload,
  MediaFormatOption,
  ProbeResult,
} from '../types';

interface NewDownloadModalProps {
  settings: AppSettings;
  initialCapture?: BrowserCapturePayload | null;
  onClose: () => void;
  onAdded: (id: string) => void;
}

const CATEGORIES = ['Compressed', 'Programs', 'Documents', 'Video', 'Music'] as const;

export const NewDownloadModal: React.FC<NewDownloadModalProps> = ({
  settings,
  initialCapture,
  onClose,
  onAdded,
}) => {
  const [url, setUrl] = useState(initialCapture?.url ?? '');
  const [fileName, setFileName] = useState(initialCapture?.fileName ?? '');
  const [category, setCategory] = useState<string>('Programs');
  const [customDir, setCustomDir] = useState<string | null>(null);
  const [probing, setProbing] = useState(false);
  const [probe, setProbe] = useState<ProbeResult | null>(null);
  const [selectedFormatId, setSelectedFormatId] = useState<string>('');
  const [submitting, setSubmitting] = useState(false);
  const [submitError, setSubmitError] = useState<string | null>(null);

  const userEditedNameRef = useRef(Boolean(initialCapture?.fileName));
  const autoPastedRef = useRef(false);
  const probeSeqRef = useRef(0);

  // Automatically paste a valid link from clipboard when opening "+ New download"
  useEffect(() => {
    if (initialCapture?.url) return;
    let cancelled = false;
    hostApi
      .getClipboardUrl()
      .then((res) => {
        if (cancelled || !res?.url) return;
        autoPastedRef.current = true;
        setUrl((prev) => (prev.trim() ? prev : res.url!));
      })
      .catch(() => {});
    return () => {
      cancelled = true;
    };
  }, [initialCapture]);

  const captureHeaders = useMemo(() => {
    const h: Record<string, string> = {};
    if (initialCapture?.referer) h.Referer = initialCapture.referer;
    if (initialCapture?.userAgent) h['User-Agent'] = initialCapture.userAgent;
    if (initialCapture?.cookies) h.Cookie = initialCapture.cookies;
    return Object.keys(h).length > 0 ? h : undefined;
  }, [initialCapture]);

  const activeMediaFormat: MediaFormatOption | undefined = useMemo(() => {
    if (!probe?.isMediaPage || !probe.mediaFormats.length) return undefined;
    return (
      probe.mediaFormats.find((f) => f.formatId === selectedFormatId) ??
      probe.mediaFormats[0]
    );
  }, [probe, selectedFormatId]);

  const effectiveSizeBytes =
    activeMediaFormat?.fileSizeBytes ?? (probe?.ok ? probe.totalBytes : -1);

  useEffect(() => {
    const trimmed = url.trim();
    if (!trimmed || !/^https?:\/\/\S+/i.test(trimmed)) {
      setProbe(null);
      setProbing(false);
      return;
    }

    const immediate =
      (initialCapture && trimmed === initialCapture.url) || autoPastedRef.current;
    autoPastedRef.current = false;

    const seq = ++probeSeqRef.current;
    const timer = window.setTimeout(async () => {
      setProbing(true);
      setSubmitError(null);
      try {
        const res = await hostApi.probeUrl(trimmed, captureHeaders);
        if (seq !== probeSeqRef.current) return;
        setProbe(res);
        if (res.ok) {
          if (!userEditedNameRef.current && res.fileName) {
            setFileName(res.fileName);
          }
          if (res.category && CATEGORIES.includes(res.category as (typeof CATEGORIES)[number])) {
            setCategory(res.category);
          }
          if (res.isMediaPage && res.mediaFormats.length > 0) {
            setSelectedFormatId(res.mediaFormats[0].formatId);
          } else {
            setSelectedFormatId('');
          }
        }
      } catch (err) {
        if (seq !== probeSeqRef.current) return;
        setProbe({
          ok: false,
          url: trimmed,
          finalUrl: trimmed,
          fileName: '',
          extension: 'ERR',
          host: '',
          category: 'Documents',
          categoryDescription: 'File',
          totalBytes: -1,
          supportsResume: false,
          isMediaPage: false,
          mediaFormats: [],
          error: err instanceof Error ? err.message : String(err),
        });
      } finally {
        if (seq === probeSeqRef.current) {
          setProbing(false);
        }
      }
    }, immediate ? 40 : 400);

    return () => window.clearTimeout(timer);
  }, [url, captureHeaders, initialCapture]);

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [onClose]);

  const handleSaveToChange = async (value: string) => {
    if (value === '__custom__') {
      try {
        const res = await hostApi.pickFolder(customDir ?? settings.baseDownloadDirectory);
        if (res.path) {
          setCustomDir(res.path);
        }
      } catch {
        // user canceled
      }
      return;
    }
    setCustomDir(null);
    setCategory(value);
  };

  const handleMediaFormatChange = (formatId: string) => {
    setSelectedFormatId(formatId);
    const fmt = probe?.mediaFormats.find((f) => f.formatId === formatId);
    if (fmt && probe?.mediaTitle && !userEditedNameRef.current) {
      setFileName(`${probe.mediaTitle}.${fmt.extension}`);
    }
    if (fmt && (fmt.extension === 'm4a' || fmt.extension === 'mp3' || fmt.extension === 'opus')) {
      setCategory('Music');
    } else if (fmt) {
      setCategory('Video');
    }
  };

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    const trimmed = url.trim();
    if (!trimmed) {
      setSubmitError('Please enter a valid http:// or https:// download link.');
      return;
    }

    setSubmitting(true);
    setSubmitError(null);
    try {
      const created = await hostApi.addDownload({
        url: activeMediaFormat?.directUrl ?? trimmed,
        fileName: fileName.trim() || undefined,
        category,
        saveDirectory: customDir ?? undefined,
        connections: settings.defaultConnections || 32,
        startMode: 'Now',
        headers: captureHeaders,
        isMediaStream: Boolean(probe?.isMediaPage && !activeMediaFormat?.directUrl),
        mediaFormatId: selectedFormatId || undefined,
      });
      onAdded(created.id);
      onClose();
    } catch (err) {
      setSubmitError(err instanceof Error ? err.message : String(err));
      setSubmitting(false);
    }
  };

  const extBadge = activeMediaFormat
    ? activeMediaFormat.extension.toUpperCase()
    : probe?.ok
      ? probe.extension
      : probing
        ? '…'
        : 'URL';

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
          width: 560,
          maxWidth: '100%',
          padding: 28,
          display: 'flex',
          flexDirection: 'column',
          gap: 16,
          background: 'var(--bg-elevated)',
          color: 'var(--text)',
        }}
      >
        <h1 style={{ margin: 0, fontSize: 22, fontWeight: 600 }}>New download</h1>

        <label style={{ display: 'flex', flexDirection: 'column', gap: 6, fontWeight: 500 }}>
          Link
          <input
            type="url"
            autoFocus
            required
            placeholder="https://example.org/file.zip"
            value={url}
            onChange={(e) => setUrl(e.target.value)}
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

        {/* Live probe card */}
        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            gap: 12,
            padding: '12px 14px',
            borderRadius: 8,
            background: 'var(--bg-sidebar)',
            minHeight: 62,
          }}
        >
          <span
            className="mono"
            style={{
              flex: 'none',
              width: 42,
              height: 34,
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'center',
              borderRadius: 5,
              background: 'var(--bg-elevated)',
              border: '1px solid var(--border-strong)',
              fontSize: 11,
              fontWeight: 500,
            }}
          >
            {extBadge}
          </span>
          <div style={{ display: 'flex', flexDirection: 'column', gap: 2, minWidth: 0 }}>
            {probing ? (
              <>
                <span style={{ fontWeight: 600 }}>Checking link…</span>
                <span style={{ fontSize: 12, color: 'var(--text-muted)' }}>
                  Probing file size and resume support
                </span>
              </>
            ) : probe?.ok ? (
              <>
                <span style={{ fontWeight: 600 }}>
                  {effectiveSizeBytes > 0 ? `${formatBytes(effectiveSizeBytes)} · ` : ''}
                  {probe.categoryDescription}
                </span>
                <span
                  style={{
                    fontSize: 12,
                    color: probe.supportsResume ? 'var(--status-done)' : 'var(--status-paused)',
                  }}
                >
                  {probe.isMediaPage
                    ? 'Streaming media detected · Multi-fragment supported'
                    : probe.supportsResume
                      ? 'Server supports resume'
                      : 'Single-connection download (server does not support resume)'}
                </span>
              </>
            ) : probe && !probe.ok ? (
              <>
                <span style={{ fontWeight: 600, color: 'var(--status-failed)' }}>
                  Could not probe link
                </span>
                <span style={{ fontSize: 12, color: 'var(--status-failed)', overflowWrap: 'anywhere' }}>
                  {probe.error || 'Server unreachable'}
                </span>
              </>
            ) : (
              <>
                <span style={{ fontWeight: 600 }}>Paste a link to inspect</span>
                <span style={{ fontSize: 12, color: 'var(--text-muted)' }}>
                  Direct files, archives, installers, or video URLs
                </span>
              </>
            )}
          </div>
        </div>

        {/* Media quality picker when a streaming video page is probed */}
        {probe?.isMediaPage && probe.mediaFormats.length > 0 && (
          <label style={{ display: 'flex', flexDirection: 'column', gap: 6, fontWeight: 500 }}>
            Quality
            <select
              value={selectedFormatId}
              onChange={(e) => handleMediaFormatChange(e.target.value)}
              style={{
                height: 42,
                width: '100%',
                padding: '0 10px',
                border: '1px solid var(--border-strong)',
                borderRadius: 7,
                background: 'var(--bg-input)',
                fontWeight: 400,
              }}
            >
              {probe.mediaFormats.map((f) => (
                <option key={f.formatId} value={f.formatId}>
                  {f.label}
                  {f.fileSizeBytes ? ` · ${formatBytes(f.fileSizeBytes)}` : ''}
                </option>
              ))}
            </select>
          </label>
        )}

        <label style={{ display: 'flex', flexDirection: 'column', gap: 6, fontWeight: 500 }}>
          File name
          <input
            type="text"
            placeholder="Auto-detected from server"
            value={fileName}
            onChange={(e) => {
              userEditedNameRef.current = true;
              setFileName(e.target.value);
            }}
            style={{
              height: 42,
              width: '100%',
              padding: '0 12px',
              border: '1px solid var(--border-strong)',
              borderRadius: 7,
              fontWeight: 400,
            }}
          />
        </label>

        <label style={{ display: 'flex', flexDirection: 'column', gap: 6, fontWeight: 500 }}>
          Save to
          <select
            value={customDir ? '__picked__' : category}
            onChange={(e) => handleSaveToChange(e.target.value)}
            style={{
              height: 42,
              width: '100%',
              padding: '0 10px',
              border: '1px solid var(--border-strong)',
              borderRadius: 7,
              background: 'var(--bg-input)',
              fontWeight: 400,
            }}
          >
            {customDir && <option value="__picked__">{customDir}</option>}
            {CATEGORIES.map((c) => (
              <option key={c} value={c}>
                Downloads / {c}
              </option>
            ))}
            <option value="__custom__">Choose another folder…</option>
          </select>
        </label>

        {submitError && (
          <div
            style={{
              padding: '10px 14px',
              borderRadius: 8,
              background: 'var(--bg-danger-soft)',
              color: 'var(--status-failed)',
              fontSize: 13,
            }}
          >
            {submitError}
          </div>
        )}

        <div style={{ marginTop: 4, display: 'flex', justifyContent: 'flex-end', gap: 8 }}>
          <button
            type="button"
            className="btn-secondary"
            onClick={onClose}
            style={{ height: 44, padding: '0 18px' }}
          >
            Cancel
          </button>
          <button
            type="submit"
            className="btn-primary"
            disabled={submitting || !url.trim()}
            style={{ height: 44, minWidth: 190, padding: '0 18px' }}
          >
            {submitting ? 'Starting…' : 'Start download'}
          </button>
        </div>
      </form>
    </div>
  );
};
