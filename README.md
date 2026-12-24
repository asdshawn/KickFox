<p align="center">
  <img src="src/Shared/icon.ico" width="128" height="128" alt="KickFox logo">
</p>

<h1 align="center">KickFox</h1>
<p align="center">
  An autonomous Windows background service that senses Wi-Fi, gateway, DNS, and ISP health — self-healing stuck wireless links and presenting a clean, read-only status &amp; telemetry dashboard.<br>
  <a href="https://github.com/asdshawn/KickFox/actions/workflows/ci.yml"><img src="https://github.com/asdshawn/KickFox/actions/workflows/ci.yml/badge.svg" alt="CI &amp; Release"></a>
</p>

## Features
- **Privilege-separated architecture** – `KickFoxService.exe` runs as a Windows service (`LocalSystem`) to monitor connectivity, record telemetry, and perform self-healing, while `KickFox.exe` runs as a regular, non-elevated tray app and dashboard (no UAC prompt needed).
- **Multi-dimensional passive sensing (zero active-scan jitter)** – tracks Wi-Fi link attributes via cached `wlanapi.dll` beacon tables (`SSID`, `BSSID`, `Band`, `Channel`, `RSSI dBm`, `PHY`, `Rx/Tx Mbps`), gateway reachability & RTT (ICMP + ARP fallback), external latency / jitter / packet loss (with parallel TCP port 443 fallback), system DNS health (raw UDP/53 + OS resolver fallback), and HTTP NCSI captive portal detection.
- **3-stage escalating native self-healing (zero `powershell.exe`)** –
  - **Level 1 (0 s disruption):** flushes the Windows DNS resolver cache via `dnsapi.dll` when system DNS stalls while IP connectivity is healthy.
  - **Level 2 (~2 s reconnect):** uses native `WlanDisconnect` / `WlanConnect` for fast recovery on first outage, severe zombie packet loss, or sticky weak-signal roaming.
  - **Level 3 (~20 s reset):** falls back to in-process WMI (`MSFT_NetAdapter`, with `netsh` backup) to restart only user-enabled physical Wi-Fi adapters when L2 fails.
- **Smart outage diagnosis & safety guards** – distinguishes Wi-Fi failures from modem/ISP outages, wired connections, and hotel/campus captive portal login pages; suppresses disruptive restarts while a Windows Mobile Hotspot is active or during heavy real-time traffic; obeys sleep-resume grace periods (60 s) and retry limits (30 min pause).
- **Bounded 7-day local blackbox** – stores time-series telemetry samples and up to 500 structured diagnostic/self-healing events in `C:\ProgramData\KickFox\` (`telemetry_samples.tsv` / `telemetry_events.tsv`) with automatic pruning and compaction.
- **Pure status & data observability dashboard** – DPI-aware, bilingual (Traditional Chinese / English) tray dashboard featuring a live 3-segment topology bar (`PC → Router → Internet | DNS`), 7-day KPI summary cards, dual-axis interactive trend chart (`1h / 6h / 24h / 7d` with peak-preserving downsampling and hover crosshair tooltips), structured event timeline, temporary 1-hour pause, zero-UAC manual reconnect, and optional desktop balloon notifications.
- **Hardened signed auto-update with rollback** – verifies RSA-3072 + SHA-256 signatures twice (before elevation and from a protected staged copy to prevent TOCTOU swaps), blocks Zip-Slip path traversal, backs up existing binaries, rolls back on failure, and keeps the background service running.

## Installation
1. Open the [latest release](../../releases/latest).
2. Download **`KickFoxInstaller.exe`** (all program files are embedded inside this single executable).
3. Run it and click **Install**. KickFox installs to `C:\Program Files\KickFox`, starts the `KickFox` Windows service immediately, and registers the non-elevated tray icon to launch automatically at sign-in.

> **Windows SmartScreen:** KickFox binaries are not Authenticode-signed yet, so Windows may show *"Windows protected your PC"*. Click **More info → Run anyway**, or audit the source and build it yourself below.

> Administrator permission is only requested when installing, uninstalling, or applying an update. Daily use of the tray icon and Settings window requires no elevation.

Uninstall anytime from **Settings → Apps** (or *Programs and Features*), with an option to keep your settings for a future reinstall.

## Architecture & Repository Layout

```text
KickFox.sln
├── src/
│   ├── Shared/               Shared config, telemetry store, pipe client, localization, log rotation, RSA verifier, manifests & icons
│   ├── KickFox/              KickFox.exe            – Non-elevated system tray & DPI-aware Status/Data Dashboard
│   ├── KickFoxService/       KickFoxService.exe     – Windows service (LocalSystem), native Win32 sensing/healing & --console runner
│   ├── KickFoxUpdater/       Updater.exe            – Elevated signed-package updater with backup & rollback
│   ├── KickFoxInstaller/     KickFoxInstaller.exe   – Self-contained single-file installer
│   └── KickFoxUninstaller/   KickFoxUninstaller.exe – Uninstaller
├── tests/
│   └── KickFox.Tests/        xUnit automated test suite
└── .github/workflows/ci.yml  GitHub Actions CI & tag-triggered Release pipeline
```

Logs and telemetry automatically stay bounded:
- Service & updater logs (1 MB rotation, one `.old` file): `C:\ProgramData\KickFox\monitor_log.txt` and `updater_log.txt`
- 7-day telemetry blackbox: `C:\ProgramData\KickFox\telemetry_samples.tsv` and `telemetry_events.tsv`
- Per-user tray log: `%LOCALAPPDATA%\KickFox\tray_log.txt`

## Building & Testing from Source

KickFox targets **.NET Framework 4.8 (`net48`)** so every Windows 10/11 PC runs it out of the box with zero runtime downloads and a ~550 KB single-file installer.

### With the .NET SDK (recommended for development & tests)
```powershell
dotnet build KickFox.sln -c Release
dotnet test KickFox.sln -c Release

# Package KickFoxInstaller.exe + Update.zip (+ Update.zip.sig if signing key is present)
.\Build.ps1
```

### Without any SDK installed (zero-dependency fallback)
`Build.ps1` automatically falls back to the `.NET Framework 4.x` `csc.exe` compiler built into Windows if no `.NET SDK` is installed:
```powershell
.\Build.ps1
```

Output in `dist\release\`:

| File | Purpose |
|---|---|
| `KickFoxInstaller.exe` | Standalone installer (`KickFox.exe`, `KickFoxService.exe`, `KickFoxUninstaller.exe`, `Updater.exe` embedded) |
| `Update.zip` + `Update.zip.sig` | Signed auto-update package |

## Publishing a Release (Maintainers)

### Automated via GitHub Actions (recommended)
1. **One-time setup:** In GitHub **Settings → Secrets and variables → Actions**, create a repository secret named **`KICKFOX_SIGNING_PRIVATE_KEY`** containing the full XML contents of `%USERPROFILE%\.kickfox\signing_private.xml`.
2. Bump `Version`, `AssemblyVersion`, and `AssemblyFileVersion` in `src/Shared/AppVersion.cs` (e.g. `1.2.1` / `1.2.1.0`), commit, and push to `main`.
3. Create and push a matching git tag (e.g. `v1.2.1`), or create the tag from GitHub:
   - GitHub Actions automatically verifies the tag matches `AppVersion.cs`, runs all xUnit tests, builds and signs `Update.zip.sig`, verifies the signature against `UpdatePublicKey.xml`, and publishes the GitHub Release with `KickFoxInstaller.exe`, `Update.zip`, and `Update.zip.sig`.

### Manual local build
1. Bump `src/Shared/AppVersion.cs`.
2. Run `.\Build.ps1` (reads `%USERPROFILE%\.kickfox\signing_private.xml`).
3. Create a GitHub release with tag **`v<Version>`** and upload the three files from `dist\release\`.

## License
[MIT](LICENSE)
