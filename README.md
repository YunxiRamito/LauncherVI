<div align="center">

# Launcher VI

**A Windows desktop launcher for organizing compatible community builds, deployment tasks, themes, and updates.**

[![Version](https://img.shields.io/github/v/tag/YunxiRamito/LauncherVI?sort=semver&label=version)](https://github.com/YunxiRamito/LauncherVI/tags)
[![WinUI 3](https://img.shields.io/badge/UI-WinUI%203-0f6cbd)](https://learn.microsoft.com/windows/apps/winui/)
[![Windows 10](https://img.shields.io/badge/Windows-10-0078d4)](https://www.microsoft.com/windows/windows-10-specifications)
[![Windows 11](https://img.shields.io/badge/Windows-11-5b5fc7)](https://www.microsoft.com/windows/windows-11)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512bd4)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![License](https://img.shields.io/badge/license-PolyForm%20Noncommercial%201.0.0-6b5cff)](./LICENSE.md)

<img src="assets/readme/launcher-home.webp" alt="Launcher VI home screen with a selected community build and deployment action" width="100%">

</div>

---

## What it is

Launcher VI is a WinUI 3 desktop client for bringing a community build catalog, account-linked personalization, deployment tools, theme packs, connection settings, and update information into one Windows application.

It is designed for people who want one calm place to choose a build, prepare its local installation, manage launcher settings, and keep the client up to date.

The version badge above reads the newest semver-sorted Git tag from GitHub. It is intentionally not hard-coded in this README.

## What you can do

- **Browse build sources** — view repository metadata, build variants, hardware notes, and release information.
- **Deploy compatible builds** — select a build, download its published artifacts, verify them, and register the local deployment.
- **Personalize the client** — use account-linked accent colors, window sizing, appearance settings, theme packs, keyboard sounds, and animated launch scenes.
- **Stay connected** — configure connection sources, proxy settings, account authorization, notifications, and signed updates.
- **Keep local data under your control** — game paths, saves, caches, and deployment roots are selected from the client settings and remain on the local machine.

## Screenshots

### Home

<img src="assets/readme/launcher-home.webp" alt="Launcher VI home screen showing a selected TrustNo1/Darner build and a one-click deployment button" width="100%">

### Deployment state

<img src="assets/readme/launcher-loading.webp" alt="Launcher VI showing a build deployment in progress with a stop control" width="100%">

## Quick start

### Requirements

- Windows 10 version 1809 or later
- Windows 11
- .NET 8 Desktop Runtime
- Windows App SDK runtime required by the selected build

### Build from source

~~~powershell
$env:DOTNET_CLI_HOME = Join-Path $PWD '.build-state/dotnet-home'
$env:NUGET_PACKAGES = Join-Path $PWD '.build-state/nuget-packages'

dotnet build .\LauncherVI.csproj -c Debug
~~~

The build uses the framework-dependent WinUI configuration by default. Build output and package caches stay inside the project directory.

### Run targeted checks

~~~powershell
node --test .\server\test\server.test.js .\server\test\vi-console.test.js
node --test .\server\updates\test\update-feed.test.js
pwsh -File .\server\updates\test\deploy-plan.test.ps1

dotnet run --project .\tests\repository-builds\RepositoryBuildChecks.csproj -c Debug
dotnet run --project .\tests\adapter-contract\AdapterContractChecks.csproj -c Debug
dotnet run --project .\tests\precompile-progress\PrecompileProgressChecks.csproj -c Debug
~~~

The checks run locally and do not deploy services or modify production accounts.

## Project layout

- <code>src/MainWindow/</code> — home screen, account area, notifications, settings entry points, themes, and updates.
- <code>src/Repository/</code> — build catalog, repository picker, deployment actions, saves, and local deployment management.
- <code>src/Engine/</code> — catalog parsing, build selection, downloads, archive handling, adapters, and deployment logic.
- <code>src/Connection/</code> — connection sources, proxy settings, and routing.
- <code>src/Theme/</code> — theme packs, playback, keyboard sounds, and theme assets.
- <code>src/Shared/</code> — account client, protocol activation, window geometry, and shared services.
- <code>server/</code> — companion console, public landing page, and read-only update service.
- <code>Updates/</code> — signed update manifest verification and update helper.
- <code>tests/</code> — focused checks for the client contracts and repository pipeline.

## Boundaries

Launcher VI does not include game executables, game assets, or proprietary media. Published build artifacts remain subject to their own upstream licenses and distribution terms.

The update service accepts packages signed by a trusted publisher. Signing keys, production credentials, host configuration, and release artifacts are kept outside this source repository.

## License

The source code is licensed under the [PolyForm Noncommercial License 1.0.0](./LICENSE.md). Third-party components retain their own licenses. See [InfoHost/THIRD-PARTY-NOTICES.txt](./InfoHost/THIRD-PARTY-NOTICES.txt) for the notification host notices.

## Links

- [Launcher VI website](https://vi.ramirinko.top/launcher/)
- [Theme Center](https://1813561458.share.123pan.cn/123pan/posSVv-tp9Z)
- [Releases and tags](https://github.com/YunxiRamito/LauncherVI/tags)
