export function formatBytes(bytes: number, decimals = 2): string {
  if (bytes < 0 || !Number.isFinite(bytes)) return '—';
  if (bytes === 0) return '0 B';
  const k = 1024;
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  const i = Math.min(units.length - 1, Math.floor(Math.log(bytes) / Math.log(k)));
  const val = bytes / Math.pow(k, i);
  if (i === 0) return `${Math.round(val)} B`;
  const fixed = val >= 100 ? val.toFixed(0) : val.toFixed(decimals);
  return `${fixed.replace(/\.00$/, '').replace(/(\.\d)0$/, '$1')} ${units[i]}`;
}

export function formatAddedAt(isoUtc: string): string {
  const d = new Date(isoUtc);
  if (Number.isNaN(d.getTime())) return '—';
  const months = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
  const mon = months[d.getMonth()];
  const day = d.getDate();
  const year = d.getFullYear();
  let hours = d.getHours();
  const mins = String(d.getMinutes()).padStart(2, '0');
  const ampm = hours >= 12 ? 'PM' : 'AM';
  hours = hours % 12 || 12;
  return `${mon} ${day} ${year}, ${hours}:${mins} ${ampm}`;
}

export function formatSpeed(bytesPerSec: number): string {
  if (!Number.isFinite(bytesPerSec) || bytesPerSec <= 0) return '—';
  const mb = bytesPerSec / (1024 * 1024);
  if (mb >= 0.1) return `${mb.toFixed(1)} MB/s`;
  const kb = bytesPerSec / 1024;
  return `${Math.max(1, Math.round(kb))} KB/s`;
}

export function formatTotalSpeed(bytesPerSec: number): string {
  if (!Number.isFinite(bytesPerSec) || bytesPerSec <= 0) return '0.0 MB/s';
  const mb = bytesPerSec / (1024 * 1024);
  if (mb >= 0.05) return `${mb.toFixed(1)} MB/s`;
  return `${Math.round(bytesPerSec / 1024)} KB/s`;
}

export function formatEta(seconds?: number | null): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds) || seconds <= 0) {
    return '—';
  }
  if (seconds < 60) return `${Math.ceil(seconds)} s`;
  if (seconds < 3600) return `${Math.ceil(seconds / 60)} min`;
  return `${(seconds / 3600).toFixed(1)} h`;
}

export function formatHour(hour24: number): string {
  const h = ((hour24 % 24) + 24) % 24;
  const suffix = h >= 12 ? 'PM' : 'AM';
  const h12 = h % 12 === 0 ? 12 : h % 12;
  return `${h12}:00 ${suffix}`;
}

export function formatNightWindow(startHour: number, endHour: number): string {
  const start = ((startHour % 24) + 24) % 24;
  const end = ((endHour % 24) + 24) % 24;
  const startNum = start % 12 === 0 ? 12 : start % 12;
  const startSuffix = start >= 12 ? 'PM' : 'AM';
  const endSuffix = end >= 12 ? 'PM' : 'AM';
  if (startSuffix === endSuffix) {
    return `${startNum}:00 to ${formatHour(end)}`;
  }
  return `${formatHour(start)} to ${formatHour(end)}`;
}

export function formatCompactSavePath(saveDir: string, baseDir: string, category: string): string {
  const normSave = saveDir.replace(/\\/g, '/').replace(/\/+$/, '');
  const normBase = baseDir.replace(/\\/g, '/').replace(/\/+$/, '');
  if (normSave.toLowerCase().startsWith(normBase.toLowerCase() + '/')) {
    const rel = normSave.slice(normBase.length + 1);
    const baseName = normBase.split('/').pop() || 'Downloads';
    return `${baseName} / ${rel}`;
  }
  if (normSave.toLowerCase() === normBase.toLowerCase()) {
    return `Downloads / ${category}`;
  }
  return saveDir;
}
