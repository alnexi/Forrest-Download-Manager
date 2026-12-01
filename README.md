# Forrest Download Manager (ForrestDM)

**A native Windows download manager combining full Internet Download Manager (IDM) capabilities with an Apple-inspired Liquid Glass interface.**

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D4.svg)](#planned-tech-stack--decoupled-architecture)
[![Runtime: .NET 10](https://img.shields.io/badge/Runtime-.NET%2010-512BD4.svg)](#planned-tech-stack--decoupled-architecture)
[![UI: WinUI 3](https://img.shields.io/badge/UI-WinUI%203%20%2F%20Windows%20App%20SDK-0078D4.svg)](#planned-tech-stack--decoupled-architecture)

> **Project Status:** Phase 3 Complete (`Forrest.App` Pitch-Black Liquid Glass `StreamDownloadDialog`, full `AddDownload`/`AddBatchDownloads`/`MediaStreamDetected`/`ShowMainWindow` Named Pipe IPC handlers, Settings **Browser Integration** panel, `Forrest.NativeHost`, `Forrest.Extension` MV3 extension, and 56/56 passing tests). Phase 4 (`Forrest.Installer` offline .NET 10 WPF setup wizard) is next.

---

## Core Philosophy

Forrest Download Manager is engineered from the ground up as a fast, private, and tactile native desktop utility:

- **100% Local-First:** All download state, segment metadata, queues, schedules, and browser captures stay strictly on your machine under `%LocalAppData%\ForrestDM`.
- **Zero Cloud Accounts:** No sign-ins, no sync servers, no license activation walls, and no artificial feature gating.
- **Zero Telemetry:** No analytics SDKs, background tracking, crash-upload beacons, or phone-home requests.
- **Native Windows Performance:** Built on .NET 10 and WinUI 3 / Windows App SDK for low memory overhead, hardware-accelerated glass composition, and responsive high-throughput I/O.

---

## Planned Tech Stack & Decoupled Architecture

ForrestDM separates core networking and persistence from the desktop UI, browser integration, and installer layers so every subsystem remains cleanly testable and maintainable:

```text
+-----------------------------------------------------------------------------+
|                    Forrest.Extension (Chrome / Edge / Firefox)              |
|            Manifest V3 interception, link grabber & media capture           |
+--------------------------------------+--------------------------------------+
                                       | Native Messaging (stdio)
                                       v
+-----------------------------------------------------------------------------+
|                             Forrest.NativeHost                              |
|                 Lightweight IPC bridge to the core engine                   |
+--------------------------------------+--------------------------------------+
                                       |
                                       v
+--------------------------------------+--------------------------------------+
|                                 Forrest.App                                 |
|    WinUI 3 / Windows App SDK • CommunityToolkit.Mvvm • Liquid Glass UI      |
+--------------------------------------+--------------------------------------+
                                       |
                                       v
+-----------------------------------------------------------------------------+
|                                Forrest.Core                                 |
|   .NET 10 Engine • Multi-Segment HTTP/HTTPS/FTP • SQLite WAL • Scheduler    |
|     Batch Parser • Site Grabber • Speed Limiter • Proxy & Auth Manager      |
+-----------------------------------------------------------------------------+
      ^                                                                 ^
      |                                                                 |
+-----+---------------+                                 +---------------+-----+
|  Forrest.Installer  |                                 |    Forrest.Tests    |
| Offline .NET 10 WPF |                                 |  Unit & Integration |
|    Setup Wizard     |                                 |     Test Suite      |
+---------------------+                                 +---------------------+
```

### Planned Modules

| Module | Stack & Responsibility |
| :--- | :--- |
| **`Forrest.Core`** | .NET 10 platform-agnostic engine: dynamic multi-segment HTTP/HTTPS/FTP downloader, SQLite WAL database at `%LocalAppData%\ForrestDM`, queue & scheduler engine, batch parser, site grabber, and proxy/authentication manager. |
| **`Forrest.App`** | WinUI 3 / Windows App SDK desktop UI layer powered by `CommunityToolkit.Mvvm` and the Apple-inspired Liquid Glass Design System. |
| **`Forrest.NativeHost` & `Forrest.Extension`** | Manifest V3 browser extension (Chrome, Edge, Firefox), native messaging bridge, download interception, and media stream capture. |
| **`Forrest.Installer`** | Standalone offline .NET 10 WPF setup wizard for clean installation, browser host registration, and uninstallation. |
| **`Forrest.Tests`** | Automated unit and integration test suite covering engine segmentation, SQLite WAL durability, queuing, parsing, and protocol behavior. |

---

## Implemented Core Architecture (`Forrest.Core`)

### Engine Capabilities (`Forrest.Core/Engine` & `Forrest.Core/Services`)
- **Direct-Offset Multi-Segment Downloader (`DownloadManager`, `SegmentCoordinator`):** Uses `SocketsHttpHandler` (`AutomaticDecompression = None`) and `System.IO.RandomAccess` to pre-allocate `.fdm` temporary files and write 1–32 concurrent segments directly to their byte offsets with zero 99% merge lag.
- **IDM Dynamic Work-Stealing:** Splits payloads using a `256 KB` minimum segment floor; whenever a worker finishes, it bisects the active segment with the largest remaining byte range (`> 512 KB`) to sustain maximum throughput until 100%.
- **Resilience & URL Refresh:** Automatic retry with capped exponential backoff on transient network/HTTP `429`/`5xx` errors, `UrlProber` `HEAD` → `Range: bytes=0-0` fallback, `RefreshDownloadAddressAsync` for expired links without losing downloaded bytes, and SHA-256 verification on completion.
- **Rate Limiting & Telemetry:** Thread-safe async token bucket (`BandwidthLimiter`) supporting live-updatable global and per-download caps, plus throttled `DownloadProgressSnapshot` telemetry (rolling 3-second speed, ETA, and per-segment progress).
- **Filename & Category Routing:** `FileNameResolver` (RFC 5987 `filename*`, Windows reserved device name & illegal character sanitization, `file (n).ext` collision handling) and `CategoryMatcher` for IDM-style auto-routing.
- **Queue Orchestrator & Scheduler (`Forrest.Core/Scheduling`):** `QueueSchedulerService` powered by `TimeProvider` supporting per-queue concurrency limits, `SortOrder` reordering, recurring/one-time start/stop schedules with `DaysOfWeekMask`, Synchronization Queue metadata checks (`ETag` / `Last-Modified` / `Content-Length`), and `ISystemPowerActionExecutor` (`WindowsSystemPowerActionExecutor`) post-completion actions.
- **Batch Parser & Import/Export (`Forrest.Core/Batch`, `Forrest.Core/Transfer`):** `BatchUrlExpander` (inline ranges `[001-020:step]`, `[a-f]` and `*` wildcard rules), `UrlListExtractor` (clipboard deduplication & extension filtering), and `DownloadListTransferService` supporting IDM `.ef2`, `.txt`, and structured JSON export/import.
- **Site Grabber (`Forrest.Core/Grabber`):** Concurrent BFS crawler (`SiteGrabberService`) with depth/page limits, cycle detection, domain/path scoping, extension presets, file size filters, and `IAsyncEnumerable<GrabbedAsset>` streaming.
- **Security & Site Logins (`Forrest.Core/Security`):** DPAPI-backed `ISecretProtector` (`DpapiSecretProtector` on Windows, `AesSecretProtector` fallback) for `SiteLogins` auto-authentication in `DownloadManager` and `UrlProber`, plus non-blocking post-download `IAntivirusScanner` (`CommandLineAntivirusScanner` defaulting to Windows Defender).
- **Streaming Media Engine (`Forrest.Core/Streaming`):** `HlsManifestParser` (Master & Media `.m3u8`), `DashManifestParser` (`.mpd` XML `SegmentTemplate` / `SegmentList`), concurrent `StreamDownloadService`, and optional `FFmpegMediaMuxer` (`IMediaMuxer`) hook.
- **Named Pipe IPC & Browser Native Messaging (`Forrest.Core/Ipc`, `Forrest.NativeHost`):** Length-prefixed UTF-8 JSON `NamedPipeIpcServer`/`NamedPipeIpcClient` (`Ping`, `ShowMainWindow`, `AddDownload`, `AddBatchDownloads`, `MediaStreamDetected`), 4 MB capped browser stdio framing (`NativeMessagingProtocol`), `Forrest.NativeHost` (`NativeHostBridge` handling `ping`, `interceptDownload`, `addBatchDownloads`, and `downloadMediaStream` with desktop auto-launch fallback), and per-user HKCU Chrome/Edge/Brave/Firefox manifest registration (`BrowserHostRegistrationService` & `scripts/register-browser-host.ps1`).

### Local SQLite WAL Schema v2 (`Forrest.Core/Persistence`)
- **`ForrestDatabase`:** Local-first SQLite database at `%LocalAppData%\ForrestDM\forrest.db` (or injected path for tests) with `WAL` journal mode, `synchronous=NORMAL`, `foreign_keys=ON`, `busy_timeout=5000`, and versioned `SchemaMigrations` (v1 -> v2).
- **Tables:** `Categories` (IDM defaults: `Compressed`, `Documents`, `Music`, `Programs`, `Video`, `General`), `Queues` (`Main Download Queue`, `Synchronization Queue`), `Downloads` (including `Description` and `AntivirusScanStatus`), `DownloadSegments` (cascade-deleted), `SiteLogins` (encrypted host/path credentials), and `AppSettings`.

### UI & Visual Identity (`Forrest.App` — Liquid Glass + Forest Celestial Theme)
- **Apple Music + Liquid Glass Shell:** Frameless WinUI 3 desktop application (`ExtendsContentIntoTitleBar = true`) with `DesktopAcrylicBackdrop`, subtle chromatic ambient radial auras, a `248px` translucent sidebar (`Library`, `Categories`, `Queues`, live Global Speed Limiter pill, official Forrest pine tree logo), floating `CornerRadius=18` capsule command bar with `1px` specular rims, dual workspace views (**Liquid Glass Cards** and **Compact Sortable Table**), and a `360px` slide-in **Inspector Drawer**.
- **Brand Identity, System Tray, Clipboard Monitor & Drop Target:** Official pine tree line-art brand mark (`Forrest.ico` multi-resolution `16–256px` + `ForrestLogo.png`), native Win32 `TrayIconService` system tray icon with minimize-to-tray/exit lifecycle, always-on-top `DropTargetWindow` supporting single and multi-URL drops, Win32 `ClipboardMonitorService` (`WM_CLIPBOARDUPDATE` extension-matched auto-capture), and `scripts/create-desktop-shortcut.ps1`.
- **Interactive Forest Celestial Theme Manager (`ForestThemePaletteEngine`, `ThemeStudioView`, `ForestCelestialCanvas`):** Continuous `0%`–`100%` theme engine transitioning smoothly from **Sunlit Day** (`0.0`, warm sunlight shafts & soaring bird) through **Twilight** (`0.5`, amber/indigo dusk) to **Pitch Black Night** (`1.0`, default true OLED `#000000` canvas, `#090A0C`–`#121417` obsidian glass surfaces, crisp `#FFFFFF` text, silvery moonlight beams, twinkling stars, & gliding bat) with mouse-reactive multi-layer canopy parallax, automatic `Light`/`Dark` threshold (`0.45`), WCAG-verified contrast ratios, and persisted `ThemeCelestialPosition` (with one-time `PitchBlackDefaultApplied` migration).
- **Full IDM Feature Screens, Browser Integration & Live Telemetry:** `StreamDownloadDialog` (live HLS `.m3u8` / MPEG-DASH `.mpd` variant probing, quality selector, auto-switch from `AddDownloadDialog`, SQLite `Video`-category persistence with Pause/Resume/Cancel), `SchedulerView` (Queue CRUD, queue item reordering, UTC start/stop schedule & weekday mask, post-completion actions, `Synchronization Queue` sync), `BatchDownloadDialog` (inline/wildcard patterns & clipboard URL extraction with extension filters), `SiteGrabberView` (streaming BFS site crawler UI), native `.ef2`/`.txt`/JSON list import/export flyout, `SettingsView` (General & Windows startup Registry integration, Connections & Speed, Categories CRUD, Proxy & DPAPI-encrypted Site Logins CRUD, Antivirus settings, and **Browser Integration** with live Chrome/Edge/Brave/Firefox HKCU host status pills, 1-click Register/Unregister, Extension folder opener, and unpacked quick guide), `SpeedGraphControl` (60-second vector sparkline), `SegmentVisualizerControl` (`#1..#32` live segment lanes), `AddDownloadDialog`, `RefreshAddressDialog`, and single-instance `Mutex` + full Named Pipe IPC (`ShowMainWindow`, `AddDownload`, `AddBatchDownloads`, `MediaStreamDetected`).

### Build, Run & Test (`x64`)

```powershell
dotnet build Forrest.sln -p:Platform=x64 --configuration Release
dotnet test tests\Forrest.Tests\Forrest.Tests.csproj -p:Platform=x64 --configuration Release --verbosity normal
dotnet run --project src\Forrest.App\Forrest.App.csproj -p:Platform=x64
```

Automated suite (`tests/Forrest.Tests`): **56 tests passing** (self-contained in-process `TestHttpServer` on `127.0.0.1:0`, Named Pipe IPC, Native Messaging Host bridge, MV3 extension manifest/JS syntax checks, and `ForestThemePaletteTests`, zero external network dependency).

### Browser Extension Setup (`src/Forrest.Extension`)

1. Build `Forrest.NativeHost` and register the per-user Native Messaging host manifests (`HKCU`):
   ```powershell
   dotnet build Forrest.sln -p:Platform=x64 --configuration Release
   powershell -ExecutionPolicy Bypass -File .\scripts\register-browser-host.ps1
   ```
2. **Chrome / Microsoft Edge / Brave (Chromium MV3):**
   - Open `chrome://extensions`, `edge://extensions`, or `brave://extensions` and enable **Developer mode**.
   - Click **Load unpacked** and select `src\Forrest.Extension`.
   - The deterministic `"key"` in [manifest.json](src/Forrest.Extension/manifest.json) assigns extension ID `ggjgjlpnjdggafbeefdjphbmnojoachi` automatically, matching `com.alnexi.forrest_dm.chromium.json`.
3. **Mozilla Firefox (`manifest.firefox.json`):**
   - Open `about:debugging#/runtime/this-firefox`, click **Load Temporary Add-on...**, and select `manifest.firefox.json` (copies can load cleanly from a staged copy named `manifest.json` using Gecko ID `forrest-dm@alnexi.dev`).

---

## Development Roadmap

Every development milestone updates this checklist and accompanying documentation:

- [x] **Phase 0 — Repository Initialization & Documentation Scaffolding:** Initialize Git (`main`), configure `.gitignore`, add MIT `LICENSE`, scaffold `README.md`, and publish the repository.
- [x] **Phase 1A — Core Engine & SQLite WAL Persistence (`Forrest.Core`, `Forrest.Tests`):** Implement `.NET 10` solution, SQLite WAL repositories & migrations, `UrlProber`, `FileNameResolver`, `CategoryMatcher`, `BandwidthLimiter`, `SegmentCoordinator` (dynamic work-stealing + `RandomAccess`), `DownloadManager`, and 25 automated unit/integration tests.
- [x] **Phase 1B — Full IDM Core Parity (Queues, Scheduler, Batch, `.ef2`, Site Grabber, Site Logins, Antivirus Hook, HLS/DASH Engine, IPC):** Schema v2 with encrypted `SiteLogins`, `QueueSchedulerService`, `BatchUrlExpander` & `UrlListExtractor`, `DownloadListTransferService`, `SiteGrabberService`, `CommandLineAntivirusScanner`, HLS/DASH `StreamDownloadService`, `NamedPipeIpcServer`/`Client`, and 39/39 passing tests.
- [x] **Phase 2A — Native Windows WinUI 3 Liquid Glass Shell & Forest Celestial Theme (`Forrest.App`):** Unpackaged `.NET 10` WinUI 3 `x64` app, Liquid Glass design system, Interactive Forest Celestial Theme Manager (`ForestThemePaletteEngine` + `ForestCelestialCanvas` + `ThemeStudioView`), Live Inspector (`SpeedGraphControl` + `SegmentVisualizerControl`), `AddDownloadDialog`, `RefreshAddressDialog`, single-instance IPC, and 46/46 passing tests.
- [x] **Phase 2B — Pitch-Black Liquid Glass Default & Full IDM Feature UI (`Forrest.App`):** True `#000000` OLED Pitch-Black default theme, Queue & Scheduler Manager (`SchedulerView`), Batch Download Dialog (`BatchDownloadDialog` + multi-URL Drop Target), Streaming Site Grabber (`SiteGrabberView`), `.ef2`/`.txt`/JSON import/export UI, Full Settings (`SettingsView` incl. Windows Startup Registry, Categories CRUD, Proxy, DPAPI Site Logins CRUD, Antivirus), `ClipboardMonitorService`, tray minimize/exit lifecycle, and 46/46 passing tests.
- [x] **Phase 3A — Native Messaging Host & HKCU Browser Registration (`Forrest.NativeHost`, `Forrest.Core/Ipc`):** Implement stdio `NativeMessagingProtocol`, HKCU `BrowserHostRegistrationService` & `scripts/register-browser-host.ps1` (Chrome, Edge, Brave, Firefox), `NativeHostBridge` with desktop auto-launch fallback, and 53/53 passing tests.
- [x] **Phase 3B — Manifest V3 Browser Extension (`Forrest.Extension`):** Zero-build-step MV3 extension for Chrome/Edge/Brave/Firefox featuring IDM download interception with `Alt`-key bypass, context menus (`Download with Forrest` / `Download all links with Forrest`), passive HLS/DASH/MP4/audio sniffer, closed Shadow DOM Pitch-Black Liquid Glass floating media pill & popup, deterministic Extension ID `ggjgjlpnjdggafbeefdjphbmnojoachi`, and 56/56 passing tests.
- [x] **Phase 3C — Desktop Media & Batch IPC Integration (`Forrest.App`):** Implemented `StreamDownloadDialog` (`StreamDownloadViewModel` + `MainViewModel` live segment progress, SQLite persistence, Pause/Resume/Cancel, `.m3u8`/`.mpd` auto-detect), complete Named Pipe IPC handlers (`ShowMainWindow`, `AddDownload`, `AddBatchDownloads`, `MediaStreamDetected`), and Section 7 **Browser Integration** in `SettingsView`.
- [ ] **Phase 4 — Offline Setup Wizard (`Forrest.Installer`):** Create the standalone offline .NET 10 WPF installer with browser native host registration, startup integration, and clean uninstall support.
- [ ] **Phase 5 — Hardening, Verification & Release Readiness:** Expand end-to-end integration tests, benchmark throughput and memory footprint, complete accessibility and UI polish, and prepare release artifacts.

---

## Credits & Author

- **Author:** Ali Nematollahi
- **GitHub:** [@alnexi](https://github.com/alnexi)
- **Email:** `ali_nematollahi@icloud.com`
- **Repository:** [https://github.com/alnexi/Forrest-Download-Manager](https://github.com/alnexi/Forrest-Download-Manager)
- **License:** [MIT](LICENSE)
