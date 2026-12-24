export type DownloadStatus =
  | 'Active'
  | 'Paused'
  | 'Failed'
  | 'Queued'
  | 'NightQueued'
  | 'Done';

export type StartMode = 'Now' | 'Queue' | 'Tonight';

export type DownloadPriority = 'Low' | 'Normal' | 'High';

export type SegmentStatus = 'Pending' | 'Active' | 'Done' | 'Error';

export interface SegmentState {
  index: number;
  startByte: number;
  endByte: number;
  downloadedBytes: number;
  status: SegmentStatus;
  speedBytesPerSec: number;
  percent: number;
}

export interface DownloadItemView {
  id: string;
  url: string;
  finalUrl: string;
  fileName: string;
  extension: string;
  host: string;
  category: string;
  saveDirectory: string;
  fullPath: string;
  totalBytes: number;
  downloadedBytes: number;
  percent: number;
  supportsResume: boolean;
  requestedConnections: number;
  status: DownloadStatus;
  priority: DownloadPriority;
  startMode: StartMode;
  errorMessage?: string | null;
  isLinkExpired: boolean;
  speedBytesPerSec: number;
  etaSeconds?: number | null;
  createdAtUtc: string;
  completedAtUtc?: string | null;
  isMediaStream: boolean;
  segments: SegmentState[];
}

export interface MediaFormatOption {
  formatId: string;
  label: string;
  extension: string;
  fileSizeBytes?: number | null;
  directUrl?: string | null;
}

export interface ProbeResult {
  ok: boolean;
  url: string;
  finalUrl: string;
  fileName: string;
  extension: string;
  host: string;
  category: string;
  categoryDescription: string;
  totalBytes: number;
  supportsResume: boolean;
  mimeType?: string | null;
  eTag?: string | null;
  lastModified?: string | null;
  isMediaPage: boolean;
  mediaTitle?: string | null;
  mediaFormats: MediaFormatOption[];
  error?: string | null;
}

export interface AppSettings {
  baseDownloadDirectory: string;
  dailyDataBudgetBytes: number;
  speedLimitEnabled: boolean;
  speedLimitBytesPerSec: number;
  nightWindowStartHour: number;
  nightWindowEndHour: number;
  maxConcurrentDownloads: number;
  defaultConnections: number;
  theme?: 'light' | 'dark';
  clipboardMonitorEnabled: boolean;
  bridgePort: number;
  bridgeToken: string;
}

export interface DailyUsage {
  date: string;
  bytesDownloaded: number;
}

export interface EngineSnapshot {
  downloads: DownloadItemView[];
  settings: AppSettings;
  dailyUsage: DailyUsage;
  totalSpeedBytesPerSec: number;
  isNightWindowActive: boolean;
  ytDlpAvailable: boolean;
  ffmpegAvailable: boolean;
}

export interface BrowserCapturePayload {
  url: string;
  fileName?: string | null;
  referer?: string | null;
  userAgent?: string | null;
  cookies?: string | null;
  pageTitle?: string | null;
  autoStart?: boolean;
}

export interface BridgeInfo {
  port: number;
  token: string;
  running: boolean;
  extensionPath: string;
}
