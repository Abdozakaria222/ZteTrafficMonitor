# ZTE Traffic Monitor

[![build](https://github.com/Abdozakaria222/ZteTrafficMonitor/actions/workflows/build.yml/badge.svg)](https://github.com/Abdozakaria222/ZteTrafficMonitor/actions/workflows/build.yml)

Internet usage monitoring and monthly traffic accounting for the **ZTE ZXHN H188A V6.0** router
(WE / Telecom Egypt, default address `192.168.1.1`) on Windows 10/11.

A background Windows service reads the router's own traffic counters, turns them into exact
per-minute usage and keeps a permanent history in a local SQLite database. A desktop dashboard
(English / Arabic, light / dark) shows the package usage, live speed, devices, daily and monthly
statistics, predictions and alerts, and exports reports to Excel, CSV and PDF.

> **Read-only by design.** The application logs in with the router's normal web login, reads
> status pages and counters, and never changes router settings. It never uses vulnerabilities,
> default-credential tricks or hidden pages. See [SECURITY.md](SECURITY.md).

## What is measured, and how honestly

| Data | Source | Notes |
|---|---|---|
| Internet (WAN) download / upload | Router WAN byte counters (web interface), with UPnP IGD and SNMP as alternatives | The package total is computed **only** from one WAN counter, so nothing is counted twice. |
| Live speed | Difference between two counter samples | Resolution = sampling interval (10-300 s, default 60 s). |
| Connected devices | Router device / DHCP tables | Identified by MAC address; IP changes never create duplicates. |
| Per-device consumption | Only if the router firmware provides real per-device byte counters | Otherwise the columns stay empty - nothing is estimated and shown as usage. This PC is always measured exactly from its own network adapter. |

Every stored amount carries a quality label:

- **Measured** - difference of the router's cumulative counter between two normal samples.
- **Recovered** - exact total recovered from the cumulative counter after a monitoring gap (PC off, service stopped).
- **Estimated** - optional per-device estimate from live rates; shown separately and never added to the package total.
- **Missing** - time that could not be measured (for example just before a router restart). No traffic is invented for it.

Router restarts, counter resets, 32-bit wrap-around, PC shutdowns, clock changes and duplicate
collectors are handled explicitly - see [docs/ACCURACY.md](docs/ACCURACY.md).

## Router compatibility - decided by testing, not assumed

ZTE firmwares differ a lot, even for the same model. The project therefore ships a
**Router Compatibility Diagnostic** (in the app under *Router Configuration*, or `Diagnose.bat`)
that tests the real router and classifies every feature as *Fully Supported*, *Partially
Supported*, *Not Supported* or *Requires Alternative Method*. A feature is shown as supported
only after it was tested successfully on your router. The result becomes the collection profile.

What is known in advance about the H188A V6.0, and the realistic options for per-device
accounting, is in [docs/ROUTER_COMPATIBILITY.md](docs/ROUTER_COMPATIBILITY.md).

## Quick start (release zip)

1. Extract `ZteTrafficMonitor-<version>-win-x64.zip` (no .NET installation needed).
2. Right-click **Install.bat** -> *Run as administrator*. This installs the program, the
   background service and a Start-menu shortcut. Your history is kept across upgrades.
3. Open **ZTE Traffic Monitor**, go to *Router Configuration*, enter the router password
   (stored encrypted with Windows DPAPI) and press *Save*.
4. Press *Run diagnostic*. When it finishes, the service collects automatically.
5. Set your package size and billing-cycle start day in *Application Settings*.

To look around first without a router: `Run.bat --simulation` (clearly labelled simulated data
in a separate database; it never mixes with real statistics).

Details: [docs/INSTALLATION.md](docs/INSTALLATION.md) - دليل الاستخدام بالعربي: [docs/GUIDE.ar.md](docs/GUIDE.ar.md).

## Build from source

Requirements: Windows 10/11, [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (LTS).

| Script | Purpose |
|---|---|
| `Build.bat` | restore, build (Release) and run the automated tests |
| `Publish.bat` | create the self-contained release folder and zip in `release\` |
| `Install.bat` / `Uninstall.bat` | install or remove the service and program (administrator) |
| `Run.bat` | start the dashboard (installed, published or from source) |
| `Diagnose.bat` | run the command-line router diagnostic (`ZteDiag`) |
| `UploadToGitHub.bat` | commit and push the source; refuses to upload databases or credentials |

The GitHub Actions workflow in `.github/workflows/build.yml` builds, tests and publishes on every push.

## Solution layout

| Project | Responsibility |
|---|---|
| `ZteTrafficMonitor.Core` | units, models, settings, DPAPI credential vault, log redaction, IPC contracts |
| `ZteTrafficMonitor.Data` | SQLite schema, migrations, storage, backups and restore |
| `ZteTrafficMonitor.RouterIntegration` | ZTE web login and endpoint discovery, UPnP IGD, SNMP, this-PC adapter, compatibility tester, simulator |
| `ZteTrafficMonitor.Collection` | collection cycle, counter delta engine, single-collector lease |
| `ZteTrafficMonitor.Accounting` | billing cycles, usage, predictions, alert rules |
| `ZteTrafficMonitor.Reporting` | XLSX / CSV / PDF reports |
| `ZteTrafficMonitor.Service` | Windows service host, named-pipe IPC server, maintenance (backups, retention) |
| `ZteTrafficMonitor.Desktop` | WPF dashboard (14 pages), tray icon, Arabic RTL / English, light / dark |
| `ZteTrafficMonitor.Diagnostics` | `ZteDiag` command-line compatibility diagnostic |
| `tests/ZteTrafficMonitor.Tests` | unit and end-to-end tests in a clearly labelled simulated environment |

More: [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md), [docs/DATABASE.md](docs/DATABASE.md),
[docs/TESTING.md](docs/TESTING.md), [docs/RELEASE.md](docs/RELEASE.md).

## Units

`1 GB = 1,000,000,000 bytes` (the ISP convention) and `1 GiB = 1,073,741,824 bytes`.
Both, plus MB, are available everywhere in the UI and reports. Speeds are shown in bits per second.

## License

MIT - see [LICENSE](LICENSE). The PDF export uses [QuestPDF](https://www.questpdf.com/) under its
Community license (free for individuals and small organisations; check its terms for commercial use).
