# AGENTS.md — StoreCrate Quick Start for AI Agents

Read this file first to orient yourself in one turn and minimize token usage.

## What this repo is
**StoreCrate** is a free, unofficial Microsoft Store desktop client + CLI for Windows (`win-x64`), built with **.NET 11**, **Avalonia 12**, and **FluentAvaloniaUI 3.1**. It installs free Store apps directly from Microsoft's public catalog + FE3 delivery endpoints without the Store app or `winget`.

## Stack & versions (current)
- **SDK / TFM**: `.NET 11` (`global.json`: `11.0.100`, `rollForward: latestFeature`).
  - Core & Tests: `net11.0` (keep free of Windows-only APIs).
  - App, Windows, Cli: `net11.0-windows10.0.19041.0`.
- **UI**: `Avalonia 12.2.2`, `FluentAvaloniaUI 3.1.0`, `AvaloniaUI.DiagnosticsSupport 2.2.3` (Debug only; replaces removed `Avalonia.Diagnostics`), `CommunityToolkit.Mvvm 8.4.2`.
  - In Avalonia 12, use `TextBox.PlaceholderText` (not obsolete `Watermark`).
- **Libs**: `Microsoft.Extensions.* 11.0.1`, `Newtonsoft.Json 13.0.4`, `StoreLib 1.2.1` (MPL-2.0 — unmodified NuGet dependency).
  - Do **not** re-add `Microsoft.Extensions.Logging.Abstractions` to `StoreCrate.Core.csproj` (built into `net11.0`; triggers `NU1510`).
- **Tests**: `xunit 2.9.3`, `xunit.runner.visualstudio 4.0.2`, `Microsoft.NET.Test.Sdk 18.13.0`, `coverlet.collector 10.1.1`.
- **CI/Release**: GitHub Actions (`checkout@v7`, `setup-dotnet@v6`, `cache@v6`, `upload-artifact@v7`) + Inno Setup (`installer/StoreCrate.iss`).

## Build & test workflow
Full releases are built by **GitHub Actions** on `v*` tags (`.github/workflows/release.yml`).

On a machine with only the .NET 11 runtime installed (no global SDK), use a **portable .NET 11 SDK in `%TEMP%`** for local builds/tests:
```powershell
$installDir = Join-Path $env:TEMP "dotnet11"
if (-not (Test-Path "$installDir\dotnet.exe")) {
  $script = Join-Path $env:TEMP "dotnet-install.ps1"
  Invoke-WebRequest -Uri "https://dot.net/v1/dotnet-install.ps1" -OutFile $script
  & $script -Channel 11.0 -InstallDir $installDir -NoPath
}
$env:DOTNET_ROOT = $installDir
& "$installDir\dotnet.exe" restore StoreCrate.sln
& "$installDir\dotnet.exe" build StoreCrate.sln -c Release --no-restore
& "$installDir\dotnet.exe" test tests/StoreCrate.Core.Tests/StoreCrate.Core.Tests.csproj -c Release --no-build
```
Keep `bin/`, `obj/`, `publish/`, and `dist/` out of git.

## Solution map
```text
src/
  StoreCrate.Core/       Platform-agnostic models, API clients, parsers, resolver, settings, logging
    Services/
      StoreCatalogClient.cs     Display Catalog / Storefront HTTP client (retry + cached headers)
      StoreJsonParser.cs        Pure JSON parsing (no HTTP)
      Fe3Client.cs              FE3 SOAP wrapper (StoreLib) + bounded-parallel GetFileUrlsAsync (4)
      Fe3ResponseParser.cs      Safe XML parser (XmlResolver = null)
      PackageResolver.cs        Selects main + framework packages (strict identity matching!)
      DownloadService.cs        Resumable CDN downloader (ArrayPool, TickCount64, path/scheme guards)
      AppUpdateService.cs       Checks installed Store-signed apps against catalog (SemaphoreSlim(4), platform/arch filter, MSIX bundle offset normalization)
      GitHubUpdateChecker.cs    Checks latest GitHub release + SHA256SUMS.txt asset (HTTPS allowlist)
      SettingsService.cs        JSON settings persistence (%LOCALAPPDATA%\StoreCrate\settings.json)
    Logging/AppLog.cs           Always-on daily file logger (flush-on-write, 7-day retention)
  StoreCrate.Windows/    Windows-only deployment & discovery
    PackageInstaller.cs         PackageManager primary + Add-AppxPackage fallback (forceShutdown=false default; maps thrown COMExceptions via MapError)
    InstalledAppService.cs      Enumerate, FindInstalledAsync, LaunchAsync, UninstallAsync
    PowerShellRunner.cs         -EncodedCommand helper with timeout + tree kill
  StoreCrate.App/        Avalonia desktop UI (MVVM)
    Services/
      AppServices.cs            DI composition root & HttpClient registration
      DownloadManager.cs        Download -> ReadyToInstall -> Install pipeline, staged package reuse
      SelfUpdateService.cs      SHA-256 verified zip extraction + hardened cmd.exe swap script
      ImageCache.cs             Disk+memory cache, SemaphoreSlim(6), evicts failed tasks for retry
      DialogService.cs          Folder picker, Explorer launcher, http/https-only OpenUrl
      UninstallRunner.cs        Races UninstallAsync against package-removal polling
    ViewModels/                 MainWindow, Discover, Search, Details, Installed, Downloads, Settings
    ViewModels/DownloadItem.cs  Owns per-row commands (Install, Dismiss, Open, Cancel, Retry)
    ViewModels/InstalledAppRow.cs Owns per-row commands (same pattern!)
  StoreCrate.Cli/        Scriptable CLI (search, info, packages, download, install, installed, uninstall, update; sanitized ResolveStagingDirectory)
tests/
  StoreCrate.Core.Tests/ Pure unit tests (no live Microsoft endpoints)
installer/
  StoreCrate.iss         Inno Setup script (self-contained & framework-dependent; checks HKLM32/WOW6432Node, HKLM64, and shared folder for .NET 11)
.github/workflows/
  ci.yml                 Build + test on push/PR to main
  release.yml            Publishes 4 x64 artifacts + SHA256SUMS.txt on v* tags
docs/
  AUDIT-2026-12.md       Summary of Dec 2026 graceful-update fix, security/perf audit, and .NET 11 upgrade
```

## Critical invariants — do NOT break
1. **Never auto-restart running apps**:
   - `MainWindowViewModel.AutoUpdateAppsAsync()` MUST call `_downloads.Enqueue(plan, autoInstall: false)`.
   - Background updates stop at `DownloadState.ReadyToInstall` until the user clicks **Install** / **Install all**.
   - `IAppInstaller.InstallAsync(..., forceShutdown: false)` defaults to `false`. On `0x80073D02` (app running — including thrown `COMException`, mapped via `MapError`), `PackageInstaller` skips the PowerShell fallback and `DownloadManager` keeps staged packages so the user can close the app and click **Install** without re-downloading.
2. **Row-scoped commands in lists**:
   - Bind item buttons in `ItemsControl` directly to item commands (`DownloadItem`, `InstalledAppRow`), **not** `$parent[UserControl].DataContext.*AsyncCommand`, or `IsRunning` will disable/highlight every sibling row's button.
3. **FE3 plain-HTTP URLs**:
   - Do **not** upgrade FE3 CDN URLs to HTTPS; bare `tlu.dl.delivery.mp.microsoft.com` fails TLS (`SEC_E_WRONG_PRINCIPAL`). Windows verifies package signatures during install.
4. **FE3 UpdateID-to-URL pairing**:
   - Do **not** replace individual `GetFileUrlsAsync([id], [rev])` calls with StoreLib's batched helper — it mis-pairs monikers and URLs. Bounded concurrency in `Fe3Client` preserves exact 1:1 mapping.
5. **Identity matching in `PackageResolver`**:
   - Never fall back to picking a framework package as the main package when the product's identity has no compatible package.
6. **Self-update security**:
   - Every release MUST keep the self-contained portable zip named `StoreCrate-<version>-win-x64-portable.zip` (matches `GitHubUpdateChecker`: `.zip`, contains `win-x64`, excludes `framework-dependent`) and include `SHA256SUMS.txt`. `SelfUpdateService` requires HTTPS GitHub URLs and verifies SHA-256 via `CryptographicOperations.FixedTimeEquals` before extracting.
7. **Path & URL safety**:
   - Sanitize external file/dir names with `DownloadService.SanitizeFileName` and verify `Path.GetFullPath(...)` containment before creating/deleting files.
   - `DialogService.OpenUrl` allows only `http`/`https`.
8. **File log flushing**:
   - Keep `AppLog` flushing on every write so crash diagnostics remain reliable.
9. **Update detection accuracy**:
   - `AppUpdateService` must filter `product.Packages` by `PackageResolver.IsPlatformCompatible` and host architecture so non-desktop packages (e.g. `Windows.Xbox` 1.1.5.70 on Bluetooth Audio Receiver) never trigger phantom updates.
   - `AppUpdateService.NormalizeBundleVersion` strips `+2000`/`+3000` MSIX bundle major-version offsets (`major % 1000`) when `installed.Major < 1000` (e.g. Windows Terminal bundle `3001.25.3551.0` vs installed `1.25.3551.0`).
   - `InstalledViewModel` subscribes to `DownloadManager.InstallCompleted` to clear stale `_availableUpdates` entries immediately.
10. **Installer .NET 11 detection**:
    - On 64-bit Windows, .NET registers x64 `sharedfx` keys under `WOW6432Node` (`HKLM32` in Inno Setup), not `HKLM64`. Keep `HKLM32`, `HKLM64`, and the `Program Files\dotnet\shared\Microsoft.WindowsDesktop.App\11.*` folder fallback in `installer/StoreCrate.iss`.
11. **AsyncImage & CLI staging**:
    - Clear `AsyncImage.Source = null` immediately on `SourceUrl` change so stale artwork never bleeds across reused controls.
    - Keep `CliApp.ResolveStagingDirectory` using `DownloadService.SanitizeFileName` + containment checks before creating or deleting folders.
12. **Testing**:
    - Tests in `StoreCrate.Core.Tests` must never hit live network endpoints.

## Release artifacts (`.github/workflows/release.yml`)
Triggered by pushing an annotated tag `v<major>.<minor>.<patch>` after bumping `VersionPrefix` in `Directory.Build.props`.
Publishes:
- `StoreCrate-<ver>-win-x64-portable.zip` (self-contained portable — **used by in-app self-update**)
- `StoreCrate-<ver>-win-x64-setup.exe` (self-contained installer)
- `StoreCrate-<ver>-win-x64-framework-dependent-portable.zip` (framework-dependent portable, requires .NET 11)
- `StoreCrate-<ver>-win-x64-framework-dependent-setup.exe` (framework-dependent installer, checks .NET 11 Desktop Runtime)
- `SHA256SUMS.txt` (SHA-256 hashes for all artifacts + `self-contained/StoreCrate.exe`)
