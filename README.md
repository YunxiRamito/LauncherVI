<div align="center">

# Launcher VI

**A native WinUI 3 desktop launcher for Windows — unifying community PC port builds, Star Scout telemetry, Workshop mods & themes, save management, Jingjing AI diagnostics, and multi-source signed updates.**

**English** | [**简体中文**](./README.zh-CN.md)

[![Release](https://img.shields.io/github/v/release/YunxiRamito/LauncherVI?sort=date&label=Release)](https://github.com/YunxiRamito/LauncherVI/releases/latest)
[![WinUI 3](https://img.shields.io/badge/UI-WinUI%203-0f6cbd)](https://learn.microsoft.com/windows/apps/winui/)
[![Windows 10](https://img.shields.io/badge/Windows-10-0078d4)](https://www.microsoft.com/windows/windows-10-specifications)
[![Windows 11](https://img.shields.io/badge/Windows-11-5b5fc7)](https://www.microsoft.com/windows/windows-11)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512bd4)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![License](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0.0-6b5cff)](./LICENSE.md)
[![BSC](https://img.shields.io/badge/BSC-0x2620...7777-f0b90b)](https://bscscan.com/address/0x262051be83a2f8faa363476b846214de01be7777)

<br>

<img src="assets/readme/launcher-intro.gif" alt="Launcher VI 2.0 startup animation transitioning into the Cyber City Bay Bridge scene (24 FPS seamless loop)" width="100%">

*Launcher VI 2.0 wordmark startup animation revealing the built-in **Cyber City** theme (24 FPS seamless loop).*

</div>

---

[Development Guide](docs/development/README.md) · [Contributing](CONTRIBUTING.md) · [Documentation](docs/README.md) · [Changelog](CHANGELOG.md) · [Archive](docs/archive/README.md) · [中文文档 (简体中文)](./README.zh-CN.md)

> **Upgrading to 2.0:** [Launcher VI 2.0](https://github.com/YunxiRamito/LauncherVI/releases/latest) supports direct in-app updates from `1.2.1`. Earlier `0.x` / `1.x` versions should update to `1.2.1` first, then check for updates once more. Standalone `Launcher VI Preview` builds use a separate directory and data store — use the official stable installer for a clean install. See [Settings Upgrade Recovery](docs/settings-upgrade-recovery.md) if you ever need to restore pre-2.0 settings, and read the [full changelog](CHANGELOG.md) for details.

## Overview

**Launcher VI** is a native Windows desktop client built with **WinUI 3** and **.NET 8**. It brings community PC port discovery, build deployment, shader/pipeline precompilation, slot-based save management, Star Scout hardware benchmarks, Workshop mods & themes, AI-assisted troubleshooting, and signed self-updates together in a single, cohesive Fluent experience.

The release badge above tracks the latest GitHub release tag automatically.

## Key Features

- **Four-Page Shell & Global Search (`Ctrl+K`)** — Navigate cleanly across **Home**, **Database**, **Workshop**, and **Settings** with `Alt+Left` / mouse-back history. Press `Ctrl+K` to jump directly to any repository, Workshop item, setting, or quick action, and press `Ctrl+J` for the **Task Center** with resumable downloads and per-session bandwidth throttling.
- **Cyber City Visual System & Theme Engine 2.0** — Ships with the built-in **Cyber City** scene suite across every page: **Bay Bridge** (Sunset in Dark mode, Sunrise in Light mode) on Home, **Nautical Chart** on Database, **Shipyard** on Workshop, and **Lighthouse** on Settings. Also supports Mica / Acrylic / Solid materials, Wallpaper Engine, custom images & videos, independent animation & UI sound presets, and `.vitheme` v2 skins (up to 128 MiB) with XML layout overrides, glass refraction, live layout editing (`Ctrl+Shift+E`), and instant safe reset (`Ctrl+Shift+F12` or `--safe-appearance`).
  - Animated web/video themes use [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (`89.0.774.44` minimum). When unavailable, standard appearance, installed packs, and UI key sounds remain intact.
- **Port Deployment, Launch Profiles & Recovery** — Browse community port builds, variants, hardware notes, and release metadata; deploy verified artifacts or adopt existing local port folders by EXE SHA-256; run pre-launch environment, disk-space, and GPU checks; configure per-port INI/CLI/keybind profiles (`launch-profiles.json`, hot-synced from cloud with offline fallback) with five-tier quick graphics previews; and reference **Last Known Good** configurations after unexpected exits.
- **Database — Star Scout Benchmarks & FPS Estimator** — Inspect community Star Scout samples, repository performance, GPU benchmarks, hardware distributions, run stability, server telemetry, and personal local run history. Compare two port versions side by side, estimate FPS via **What's my FPS?**, and track top builds via the Home **PortWatch** playability leaderboard.
- **Workshop — Mods, Mod Packs, Plugins & Themes** — Discover, filter, sort, favorite, and batch-install Workshop content with offline catalog caching:
  - **Mod Packs** with stacked cards, mandatory/optional component toggling, per-component update/lock/skip, checksum-verified repair, and native `.vi-menu.json` configuration dialogs ([Mod Menu Guide](docs/mod-menu.md)).
  - **Declarative & Code Plugins** powered by `LauncherVI.PluginApi` with per-plugin capability grants and drag-and-drop hot discovery ([Plugin Guide](plugins/README.md)), plus the built-in live **Danmaku** widget.
  - **Themes 2.0** managed in **Workshop → Manage themes** with static gallery previews and local `.vitheme` import ([Theme Authoring Guide](docs/theme-v2.md)).
- **Slot-Based Save Management** — Manage autosave and manual slots `01–15` independently, add local notes, reserve empty slots, start from the built-in prologue save, batch-import folders / ZIPs / SARC containers with conflict backups, switch save profiles ([Save Profiles Guide](docs/save-profiles.md)), and export or restore full backups.
  - Export one slot as a ZIP or import one into a manual slot without signing in. Use a full backup to include the player profile.
- **Cloud Saves** — Sign in and opt in before the first launch or from Game Saves. Each online launch compares the SHA-256 of your latest local progress with your most recent backup. You can review both saves before replacing anything. Keeping local progress is the default, and offline play remains available.
  - A normal exit backs up the latest changed slot. You can also back up a slot manually, download it from the [account dashboard](https://console.ramirinko.top/admin/#/launcher/cloud-saves), or restore it to a manual slot. Existing progress is backed up before replacement. Each account can store 20 backups of up to 32 MiB each. Disabling cloud saves keeps existing backups.
- **Jingjing AI Diagnostics & Built-In MCP** — Built-in assistant (**Jingjing**) supporting official and custom OpenAI-compatible APIs for evidence-first crash investigation (including targeted guidance for exit codes `1`, `2`, `78`, and `0x887A0004`), redacted issue drafting and public issue follow-ups, plus a zero-port stdio JSON-RPC 2.0 MCP server (`LauncherVI.exe --mcp`, see [AI & Local Files](docs/ai-local-files.md)).
- **Multi-Source Routing, Connection Health & Signed Updates** — Select independent origins for website access, repository downloads (Cloudflare R2 & CC with automatic R2 fallback), and 8-source auto-probed launcher updates verified with RSA-PSS signatures and out-of-process `UpdateHelper` rollback protection. Degraded and offline states surface beside the account badge with automatic 60-second recovery probes and a one-click stay-offline mode for the current session.
- **Configuration Transfer** — Export, import, share via readable transfer codes, or synchronize launcher preferences, general graphics settings, and per-port profiles across devices without ever carrying credentials, local paths, or game saves.

## Screenshots

### Home — Cyber City (Sunset / Dark)

<img src="assets/readme/launcher-home.webp" alt="Launcher VI 2.0 Home screen with Cyber City Bay Bridge Sunset theme" width="100%">

### Cyber City Sunrise & Core Views

| Cyber City — Sunrise (Light) | Database — Star Scout Overview |
| :---: | :---: |
| <img src="assets/readme/launcher-home-light.webp" alt="Launcher VI 2.0 Home screen with Cyber City Bay Bridge Sunrise light theme" width="100%"> | <img src="assets/readme/launcher-database.webp" alt="Launcher VI 2.0 Database view with Star Scout benchmarks and nautical chart artwork" width="100%"> |
| **Workshop — Mods, Mod Packs & Themes** | **Settings — 14-Category Overview & Search** |
| <img src="assets/readme/launcher-workshop.webp" alt="Launcher VI 2.0 Workshop view with shipyard banner and mod cards" width="100%"> | <img src="assets/readme/launcher-settings.webp" alt="Launcher VI 2.0 Settings overview with 14 categories and lighthouse artwork" width="100%"> |

## Quick Start

### Install (Recommended)

Download the latest self-contained Windows installer (bundles .NET 8 and Windows App Runtime 1.8 — no manual runtime setup required):

- **GitHub Releases (Latest):** [LauncherVI Releases](https://github.com/YunxiRamito/LauncherVI/releases/latest)
- **Direct Installer Link:** [`LauncherVI-Setup-latest.exe`](https://dl.ramirinko.top/launcher/setup/LauncherVI-Setup-latest.exe)

### Build Requirements

- Windows 10 version 1809 (build 17763) or later / Windows 11 (`x64`)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (release builds pin SDK `8.0.425` / runtime `8.0.31` to preserve the hot-update runtime fingerprint)
- Windows App SDK `1.8` Runtime (for framework-dependent runs)
- PowerShell 7 (`pwsh`) and Node.js 20+ (for resource compression and server/theme-player checks)

### Build from Source

```powershell
$env:DOTNET_CLI_HOME = Join-Path $PWD '.build-state/dotnet-home'
$env:NUGET_PACKAGES  = Join-Path $PWD '.build-state/nuget-packages'

# Regenerate embedded .gz payloads whenever you edit source JSON files
pwsh -NoProfile -File .\tools\Compress-Resources.ps1 -Root .

# Build with warnings as errors (matches GitHub Actions CI)
dotnet build .\LauncherVI.csproj -c Debug -r win-x64 -warnaserror
```

The default `Debug` build uses the framework-dependent WinUI configuration and keeps build caches inside the repository directory.

### Run Targeted Checks

```powershell
dotnet run --project .\tests\module-isolation\ModuleIsolationChecks.csproj -c Debug
dotnet run --project .\tests\repository-builds\RepositoryBuildChecks.csproj -c Debug
dotnet run --project .\tests\workshop-store\WorkshopStoreChecks.csproj -c Debug
dotnet run --project .\tests\adapter-contract\AdapterContractChecks.csproj -c Debug
dotnet run --project .\tests\precompile-progress\PrecompileProgressChecks.csproj -c Debug
dotnet run --project .\tests\plugin-manifest\PluginManifestChecks.csproj -c Debug

node --test .\server\test\server.test.js .\server\test\vi-console.test.js
node --test .\server\updates\test\update-feed.test.js
```

All checks run locally with isolated test fixtures and never modify production accounts or live services. See [Verification Guide](docs/development/verification.md) for the complete module-to-test matrix.

## Architecture & Project Layout

Launcher VI 2.0 organizes its desktop runtime around a WinUI-free **`Core`** backbone and **12 independent business modules** ([Core & 12 Business Modules](docs/development/module-architecture.md)):

| Path | Responsibility |
| --- | --- |
| `src/Core/` | Module manager, window-scoped lifecycle, typed event bus, fault isolation, and health snapshots. |
| `src/MainWindow/`, `src/Shell/` | Top 4-page shell, Cyber City horizon & wordmark intro, global search (`Ctrl+K`), Task Center (`Ctrl+J`), and tray host. |
| `src/Account/` | Sign-in, token renewal, session isolation, and profile preferences. |
| `src/Launch/`, `src/Engine/` | Pre-launch checks, port launch contracts, shader precompilation, process tracking, exit diagnosis, and port INI/controls engines. |
| `src/Repository/` | Community port catalog, version picker, staged deployment, and local port adoption. |
| `src/Save/` | Save profiles, slot `01–15` operations, notes, backups, and conflict-safe import/export. |
| `src/Workshop/`, `src/Mod/` | Workshop discovery, Mod Packs, dependency resolution, component repair, and `.vi-menu.json` configuration sessions. |
| `src/Theme/` | Cyber City scenes, `.vitheme` v2 skins, XML layout engine, live layout editor, WebView2 wallpaper/media playback, and UI sound engine. |
| `src/Plugins/`, `LauncherVI.PluginApi/` | Plugin hosting, capability authorization, declarative `UiNode` rendering, and public plugin contract assembly. |
| `src/Ai/`, `src/Mcp/` | Jingjing AI chat drawer, evidence-first diagnostics, issue drafting/follow-up, and stdio JSON-RPC 2.0 MCP server. |
| `src/Connection/` | Multi-origin routing (R2 / CC / domains / IP fallback), proxy configuration, and degraded/offline state detection. |
| `src/Widgets/` | Home widget canvas, PortWatch & FPS cards, hold-to-drag gesture (`WidgetHoldGesture`), and built-in Danmaku widget. |
| `src/Settings/` | 14-category overview, deep settings search, personalization dialogs, configuration transfer, and upgrade recovery. |
| `Updates/` | 8-source auto-probed update client, RSA-PSS signature & runtime fingerprint verifier, and out-of-process `UpdateHelper`. |
| `InfoHost/` | Separate WinUI process for non-intrusive desktop toast notifications. |
| `launch-profiles.json` | Built-in per-port launch profiles (compressed into `Resources/compiled/launch-profiles.json.gz`). |
| `server/`, `tests/`, `docs/` | Companion management console, 50+ targeted headless/UI regression suites, and developer/authoring documentation. |

## Scope & Security Boundaries

- This repository contains **no game executables, game assets, or unverified third-party media**. Community port artifacts remain governed by their respective upstream licenses and distribution terms.
- The updater only installs packages whose RSA-PSS signature, SHA-256 checksum, length, channel, and runtime fingerprint pass verification against embedded trusted keys.
- Signing keys, API credentials, production host configurations, and raw user crash receipts are never stored in this repository.

## License

Source code is licensed under the [PolyForm Noncommercial License 1.0.0](./LICENSE.md). Third-party dependencies and assets remain under their [respective licenses](./licenses/).

## Links

- [Launcher VI Official Page](https://vi.ramirinko.top/launcher/) · [Online Changelog](https://vi.ramirinko.top/changelog/)
- [Workshop Authoring Docs](https://vi.ramirinko.top/workshop/docs/) (Plugins, Mods, Mod Menus & Themes 2.0)
- [GitHub Releases](https://github.com/YunxiRamito/LauncherVI/releases) · [GTAHub Mirror](https://git.gtahub.st/KitamaruRamito/LauncherVI)
- BSC Community Token Contract *(not investment advice)*: `0x262051be83a2f8faa363476b846214de01be7777` ([BscScan](https://bscscan.com/address/0x262051be83a2f8faa363476b846214de01be7777))
