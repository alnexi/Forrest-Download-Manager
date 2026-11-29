# Forrest Download Manager (ForrestDM)

**A native Windows download manager combining full Internet Download Manager (IDM) capabilities with an Apple-inspired Liquid Glass interface.**

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D4.svg)](#planned-tech-stack--decoupled-architecture)
[![Runtime: .NET 10](https://img.shields.io/badge/Runtime-.NET%2010-512BD4.svg)](#planned-tech-stack--decoupled-architecture)
[![UI: WinUI 3](https://img.shields.io/badge/UI-WinUI%203%20%2F%20Windows%20App%20SDK-0078D4.svg)](#planned-tech-stack--decoupled-architecture)

> **Project Status:** Phase 0 (Repository & Documentation Scaffolding) complete. Application modules are scheduled to be built sequentially across Phases 1–5.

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

## Development Roadmap

Every development milestone updates this checklist and accompanying documentation:

- [x] **Phase 0 — Repository Initialization & Documentation Scaffolding:** Initialize Git (`main`), configure `.gitignore`, add MIT `LICENSE`, scaffold `README.md`, and publish the repository.
- [ ] **Phase 1 — Core Engine & Persistence (`Forrest.Core`, `Forrest.Tests`):** Implement the .NET 10 solution structure, dynamic multi-segment HTTP/HTTPS/FTP downloader, SQLite WAL storage at `%LocalAppData%\ForrestDM`, queue/scheduler engine, batch parser, site grabber, proxy/auth manager, and automated core tests.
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
