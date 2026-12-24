<p align="left">
  <img src="src/SwiftDM.UI/src/assets/swift-logo.svg" alt="Swift" height="44" />
</p>

**Swift** is a fast, clean, modern download manager for Windows 10 & 11.

## Download & Install (Windows)

### 👉 [Download Swift Installer (SwiftSetup.exe)](https://github.com/Basit-Daddah08/swiftdm/releases/latest/download/SwiftSetup.exe)

1. Click the link above to download **`SwiftSetup.exe`**.
2. Double-click **`SwiftSetup.exe`** and click **Install**.
3. Open **Swift** from your Start Menu or Desktop shortcut — done!

*(Windows may show a SmartScreen prompt on first run because the app is open-source and unsigned — click **More info → Run anyway**.)*

---

## Key Features
- **32-connection accelerated downloads** with dynamic segment splitting (adjustable in Settings).
- **Pause, resume, and Refresh link** — keep your progress even if a link expires or your PC restarts.
- **Instant clipboard paste** — copy any download link and click **+ New download**.
- **Download priority (`Low` / `Normal` / `High`)** — let important files grab more bandwidth.
- **Multi-select & clean Delete** — select downloads and delete all associated files in one click.
- **Light & Dark Mode** with native Windows dark title bar.
- **Background tray mode** — keeps downloading after closing the window; single-click the tray icon to reopen.

---

<details>
<summary><strong>For Developers: Build from source</strong></summary>

### Prerequisites
- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/)
- [Node.js 20+](https://nodejs.org/)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) (optional, only for building `SwiftSetup.exe`)

### Build commands
```powershell
# 1. Build the UI
cd src\SwiftDM.UI
npm install
npm run build

# 2. Run tests
cd ..\..
dotnet test -c Release

# 3. Publish standalone executable
dotnet publish src\SwiftDM.App\SwiftDM.App.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o dist

# 4. Build Windows installer (optional)
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\SwiftSetup.iss
```

</details>
