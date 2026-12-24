# Swift — Windows Download Manager

A fast, modern native Windows download manager built with **.NET 10 + WPF + Edge WebView2**, a **React + TypeScript** UI, and an optional **Chrome/Edge Manifest V3 Browser Extension**.

## Highlights
- **High-Speed Multi-Segment Engine**: Splits HTTP/HTTPS downloads across **32 parallel connections** by default (configurable in Settings: `4`, `8`, `16`, `32`) with dynamic segment splitting and lock-free `RandomAccess` positioned writes directly to `.swiftdm.part` (no end-of-download merge delay).
- **Graceful Rate-Limit Backoff**: Automatically backs off extra workers if a strict host responds with `429` or `503` so downloads stay fast and reliable.
- **Crash-Safe Pause, Resume & Refresh Link**: Atomic state persistence (`%LocalAppData%\SwiftDM\state.json`), `ETag`/`If-Range` guards, exponential backoff retries, and **Refresh link** recovery for expired (`401`/`403`/`410`) URLs without losing downloaded bytes.
- **Download Priority (`Low` / `Normal` / `High`)**: Reorders queued downloads and yields lower-priority transfers so high-priority downloads get the majority of your bandwidth.
- **Instant Clipboard Auto-Paste**: Clicking **+ New download** automatically pastes any `http://` or `https://` URL from your clipboard and probes file size, name, and resume support immediately.
- **Multi-Select & Complete File Cleanup**: Checkbox selection (including Shift-click range select and Select All) with a **Delete** button that stops active transfers and removes all associated files (completed file, `.swiftdm.part`, `.part`, `.ytdl`, media fragments) cleanly from disk.
- **Live Global Speed Limiter**: Smooth starvation-free token-bucket throttling toggleable directly from the toolbar.
- **Light & Dark Mode**: One-click theme toggle synced with the native Windows 10/11 dark title bar (`DWMWA_USE_IMMERSIVE_DARK_MODE`).
- **System Tray Background Downloading**: Closing the window while downloads are active keeps them running in the tray; single-clicking the tray icon (or relaunching `SwiftDM.exe`) restores the window immediately.
- **Streaming Media Support**: Optional `yt-dlp` (and `ffmpeg`) integration for video pages and HLS/DASH streams.

## Download
Grab the standalone self-contained **`SwiftDM.exe`** from the [Releases](../../releases) page — no installer or extra runtime required on Windows x64.

## Build from Source

### Prerequisites
- Windows 10/11 (x64) with Microsoft Edge WebView2 Runtime (built into Windows 11)
- [.NET 10 SDK](https://dotnet.microsoft.com/)
- [Node.js 20+](https://nodejs.org/)

### Steps
```powershell
# 1. Build the React UI bundle into src/SwiftDM.App/wwwroot
cd src\SwiftDM.UI
npm install
npm run build

# 2. Run all unit & integration tests
cd ..\..
dotnet test -c Release

# 3. Publish a standalone single-file SwiftDM.exe
dotnet publish src\SwiftDM.App\SwiftDM.App.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o dist
```

## Project Structure
```text
swiftdm/
├── SwiftDM.slnx               # .NET 10 solution
├── src/
│   ├── SwiftDM.Core/          # Segmented HTTP engine, dynamic splitter, rate limiter, state store, local bridge
│   ├── SwiftDM.App/           # Native WPF + WebView2 host, system tray, single-file asset embedder
│   └── SwiftDM.UI/            # Vite + React + TypeScript UI (Light & Dark themes)
├── extension/                 # Chrome / Edge Manifest V3 browser capture extension
└── tests/
    └── SwiftDM.Core.Tests/    # xUnit integration tests with local HTTP range test server
```
