<p align="center">
  <img src="src/Shared/icon.ico" width="128" height="128" alt="KickFox logo">
</p>

<h1 align="center">KickFox</h1>
<p align="center">
  A lightweight Windows utility that detects a stuck Wi-Fi link and automatically restarts your wireless adapter.<br>
  <a href="https://github.com/asdshawn/KickFox/actions/workflows/ci.yml"><img src="https://github.com/asdshawn/KickFox/actions/workflows/ci.yml/badge.svg" alt="CI &amp; Release"></a>
</p>

## Features
- **Privilege-separated architecture** – `KickFoxService.exe` runs as a Windows service (`LocalSystem`) to monitor connectivity and restart adapters, while `KickFox.exe` runs as a regular, non-elevated tray app (no UAC prompt when opening Settings) and talks to the service over a restricted named pipe.
- **Event-driven + periodic checks, with TCP fallback** – reacts immediately to `NetworkChange` events as well as a configurable poll interval (default 60 s). Pings an ordered list of targets (`8.8.8.8`, `1.1.1.1`, `168.95.1.1`) and falls back to parallel TCP port 443 probes on networks that block ICMP. An outage is only confirmed after 3 failed rounds (5 s apart), ignoring brief packet loss.
- **Smart diagnosis** – before kicking, KickFox checks whether your router is still reachable (ICMP, then ARP):
  - Router reachable → the problem is your modem/ISP, so Wi-Fi is **not** restarted.
  - On a wired connection → Wi-Fi is **not** restarted.
  - Wi-Fi disconnected or router unreachable → the Wi-Fi adapter is kicked.
- **Respectful kicking** – only enabled Wi-Fi adapters are restarted; an adapter you disabled manually stays disabled.
- **Sleep aware** – checks pause for 60 s after the PC resumes from sleep while Wi-Fi reconnects naturally.
- **Retry limit** – after the configured number of failed kicks it pauses for 30 minutes instead of looping forever.
- **Crisp, localized tray UI** – DPI-aware settings window, animated tray icon (normal / kicking / failed / greyed-out paused states with live ping in the tooltip), and automatic Traditional Chinese (`zh-*`) / English UI.
- **Signed auto-update with rollback** – checks GitHub Releases, verifies RSA-3072 + SHA-256 signatures twice (before elevation and inside `Updater.exe`), backs up existing binaries, rolls back on failure, and keeps the background service running.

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
│   ├── Shared/               Shared config, pipe client, localization, log rotation, RSA verifier, manifests & icons
│   ├── KickFox/              KickFox.exe            – Non-elevated system tray & DPI-aware Settings UI
│   ├── KickFoxService/       KickFoxService.exe     – Windows service (LocalSystem) & --console debug runner
│   ├── KickFoxUpdater/       Updater.exe            – Elevated signed-package updater with backup & rollback
│   ├── KickFoxInstaller/     KickFoxInstaller.exe   – Self-contained single-file installer
│   └── KickFoxUninstaller/   KickFoxUninstaller.exe – Uninstaller
├── tests/
│   └── KickFox.Tests/        xUnit automated test suite
└── .github/workflows/ci.yml  GitHub Actions CI & tag-triggered Release pipeline
```

Logs automatically rotate at 1 MB (keeping one `.old` file):
- Service & updater logs: `C:\ProgramData\KickFox\monitor_log.txt` and `updater_log.txt`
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
