<p align="center">
  <img src="icon.ico" width="128" height="128" alt="KickFox logo">
</p>

<h1 align="center">KickFox</h1>
<p align="center">A lightweight Windows utility that detects a stuck Wi-Fi link and automatically restarts your wireless adapter.</p>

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

## Architecture & Logs

| Component | Privilege | Role |
|---|---|---|
| `KickFoxService.exe` | Windows Service (`LocalSystem`) | Connectivity checks, gateway diagnosis, adapter restarts, config storage (`--console` supported for local debugging) |
| `KickFox.exe` | Standard user (`asInvoker`) | System tray icon, DPI-aware Settings UI, GitHub update check & signature verification |
| `Updater.exe` | Administrator (`requireAdministrator`) | Verifies `Update.zip.sig`, stops service, backs up & swaps binaries, rolls back on error, restarts service |
| `KickFoxUninstaller.exe` | Administrator (`requireAdministrator`) | Stops & removes service, autostart entry, shortcuts, and program files |

Logs automatically rotate at 1 MB (keeping one `.old` file):
- Service & updater logs: `C:\ProgramData\KickFox\monitor_log.txt` and `updater_log.txt`
- Per-user tray log: `%LOCALAPPDATA%\KickFox\tray_log.txt`

## Building from source
Requirements: Windows with .NET Framework 4.x (uses the built-in `csc.exe`; no Visual Studio or external SDK needed).

```powershell
# One-time: create your own RSA-3072 signing key pair (only needed if you publish releases)
.\New-SigningKey.ps1

# Compile all executables and build signed release packages
.\Build.ps1
```

Output:

| Path | Purpose |
|---|---|
| `dist\release\KickFoxInstaller.exe` | Standalone installer (`KickFox.exe`, `KickFoxService.exe`, `KickFoxUninstaller.exe`, `Updater.exe` embedded) |
| `dist\release\Update.zip` + `Update.zip.sig` | Signed auto-update package |
| `dist\repo\` | Clean snapshot of all source files that belong in this repository |

## Publishing a release (maintainers)
1. Bump `Version` / `AssemblyVersion` / `AssemblyFileVersion` in `AppVersion.cs`.
2. Run `.\Build.ps1` (signs `Update.zip` if `%USERPROFILE%\.kickfox\signing_private.xml` is present).
3. Create a GitHub release with tag **`v<Version>`** and upload the three files from `dist\release\`:
   `KickFoxInstaller.exe`, `Update.zip`, and `Update.zip.sig` (keep exact filenames).

## License
[MIT](LICENSE)
