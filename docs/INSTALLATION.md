# Installation

## Requirements

- Windows 10 or 11, 64-bit.
- The PC is connected to the ZTE router's network (Wi-Fi or cable).
- The router's admin password (printed on the router label or set by you).
- The release zip is self-contained: no .NET installation is needed. Building from source needs
  the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

## Install

1. Extract the release zip to any folder.
2. Right-click `Install.bat` -> **Run as administrator**. It:
   - copies the program to `C:\Program Files\ZteTrafficMonitor`;
   - creates `C:\ProgramData\ZteTrafficMonitor` (data, backups, logs, reports, diagnostics,
     secrets) and sets permissions (the `secrets` folder is readable only by SYSTEM,
     Administrators and the service);
   - registers the Windows service **ZteTrafficMonitor** (LocalService account, delayed automatic
     start, automatic restart on failure) and starts it;
   - adds a Start-menu shortcut and opens the dashboard.
3. In the dashboard: **Router Configuration** -> enter the password -> **Save** -> **Run diagnostic**.
4. **Application Settings**: package size (any value, e.g. 140 GB), cycle start day,
   download-only or download + upload accounting.

The service now collects every 60 seconds whether or not the dashboard is open. Closing the
window keeps a small tray icon for notifications (optional, see Settings).

## Upgrade

Run the new `Install.bat` as administrator. The service is stopped, a `pre-upgrade-*.db` copy of
the history is saved in `backups`, program files are replaced and the service is started again.
History and settings are kept.

## Uninstall

Run `Uninstall.bat` as administrator (also available in the program folder). The service, program
files and shortcut are removed. You are asked whether to delete the history as well - the default
is to keep it. `Uninstall.bat --purge` deletes everything without asking.

## Without installing (portable)

Run `Run.bat` (or `app\ZteTrafficMonitor.exe`). Without the service, choose
*Collect while the app is open* on the banner: collection runs only while the window or tray icon
is open, and the password is stored for the current Windows user only. The service and portable
mode never collect at the same time.

## Simulation

`Run.bat --simulation` opens the dashboard with simulated data in `simulation.db` (red banner on
every page). *Application Settings -> Generate 45 days of simulated history* fills it. Real data is
never touched.

## Troubleshooting

| Symptom | What to do |
|---|---|
| "Router not reachable" | Check that the PC is on the router's network and the address (default 192.168.1.1). |
| "Login refused" | Re-enter the password. After a refused login the service waits 10 minutes before trying again, to avoid a router lockout; saving a new password retries immediately. |
| You cannot log in to the router's web page | ZTE routers allow few admin sessions. Use *Pause monitoring* (tray or *Monitoring Service* page) for 15 minutes, or enable *Log out after every poll* once the diagnostic verified logout. |
| "No internet (WAN) counter found" | Run the diagnostic and read its report; enable UPnP on the router as an alternative source, see [ROUTER_COMPATIBILITY.md](ROUTER_COMPATIBILITY.md). |
| Service not running | `sc query ZteTrafficMonitor`; logs are in `C:\ProgramData\ZteTrafficMonitor\logs`. |
| Numbers differ from WE's usage page | See [ACCURACY.md](ACCURACY.md#5-known-differences-to-the-isp-meter). |
