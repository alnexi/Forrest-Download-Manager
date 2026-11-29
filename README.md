# Forrest Download Manager (ForrestDM)

**A native Windows download manager combining full Internet Download Manager (IDM) capabilities with an Apple-inspired Liquid Glass interface.**

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D4.svg)](#planned-tech-stack--decoupled-architecture)
[![Runtime: .NET 10](https://img.shields.io/badge/Runtime-.NET%2010-512BD4.svg)](#planned-tech-stack--decoupled-architecture)
[![UI: WinUI 3](https://img.shields.io/badge/UI-WinUI%203%20%2F%20Windows%20App%20SDK-0078D4.svg)](#planned-tech-stack--decoupled-architecture)

> **Project Status:** Phase 1A (`Forrest.Core` engine, SQLite WAL persistence, and `Forrest.Tests` loopback suite — 25/25 passing) complete. Phase 1B (scheduler/batch/site-grabber) and Phase 2 (WinUI 3 Liquid Glass UI) are next.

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

### Local SQLite WAL Schema (`Forrest.Core/Persistence`)
- **`ForrestDatabase`:** Local-first SQLite database at `%LocalAppData%\ForrestDM\forrest.db` (or injected path for tests) with `WAL` journal mode, `synchronous=NORMAL`, `foreign_keys=ON`, `busy_timeout=5000`, and versioned `SchemaMigrations`.
- **Tables:** `Categories` (seeded with IDM defaults: `Compressed`, `Documents`, `Music`, `Programs`, `Video`, `General`), `Queues` (`Main Download Queue`, `Synchronization Queue`), `Downloads`, `DownloadSegments` (cascade-deleted on download removal), and `AppSettings`.

### Build & Test

```powershell
dotnet build Forrest.sln --configuration Release
dotnet test Forrest.sln --configuration Release --verbosity normal
```

Automated suite (`tests/Forrest.Tests`): **25 tests passing** (self-contained in-process `TestHttpServer` on `127.0.0.1:0`, zero external network dependency).

---

## Development Roadmap

Every development milestone updates this checklist and accompanying documentation:

- [x] **Phase 0 — Repository Initialization & Documentation Scaffolding:** Initialize Git (`main`), configure `.gitignore`, add MIT `LICENSE`, scaffold `README.md`, and publish the repository.
- [x] **Phase 1A — Core Engine & SQLite WAL Persistence (`Forrest.Core`, `Forrest.Tests`):** Implement `.NET 10` solution, SQLite WAL repositories & migrations, `UrlProber`, `FileNameResolver`, `CategoryMatcher`, `BandwidthLimiter`, `SegmentCoordinator` (dynamic work-stealing + `RandomAccess`), `DownloadManager`, and 25 automated unit/integration tests.
- [ ] **Phase 1B — Advanced Queue Scheduler, Batch Parser & Site Grabber:** Extend `Forrest.Core` with time-window queue scheduling, wildcard/range batch URL parsing, and recursive site grabber.
- [ ] **Phase 2 — Native Windows UI & Liquid Glass Design System (`Forrest.App`):** Build the WinUI 3 / Windows App SDK shell, `CommunityToolkit.Mvvm` view models, Liquid Glass materials and surfaces, real-time segment visualizers, queue controls, and system tray workflows.
- [ ] **Phase 3 — Browser Integration & Media Stream Capture (`Forrest.NativeHost`, `Forrest.Extension`):** Build the native messaging host bridge and Manifest V3 extension for Chrome, Edge, and Firefox with download interception and media stream capture.
- [ ] **Phase 4 — Offline Setup Wizard (`Forrest.Installer`):** Create the standalone offline .NET 10 WPF installer with browser native host registration, startup integration, and clean uninstall support.
- [ ] **Phase 5 — Hardening, Verification & Release Readiness:** Expand end-to-end integration tests, benchmark throughput and memory footprint, complete accessibility and UI polish, and prepare release artifacts.

---

## Credits & Author

- **Author:** Ali Nematollahi
- **GitHub:** [@alnexi](https://github.com/alnexi)
- **Email:** `ali_nematollahi@icloud.com`
- **Repository:** [https://github.com/alnexi/Forrest-Download-Manager](https://github.com/alnexi/Forrest-Download-Manager)
- **License:** [MIT](LICENSE)
