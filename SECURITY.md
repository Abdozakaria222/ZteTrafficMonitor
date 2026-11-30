# Security

## How the router password is handled

- Login uses the router's own web login (the same request the browser sends: SHA-256 of the
  password combined with the one-time login token). No vulnerability, default-password guessing,
  hidden "wizard" page or other bypass is ever used.
- After a refused login (wrong password, or the router reports a lock) the application stops
  trying for at least 10 minutes (or as long as the router's lock lasts) and resumes as soon as
  you save a new password, so it can never drive the admin account into a lockout loop. It also
  never takes over (pre-empts) an admin session that you have open in a browser; use *Pause
  monitoring* in the tray or on the *Monitoring Service* page while you use the router's web page.
- The password is stored only with **Windows DPAPI**:
  - installed service: `%ProgramData%\ZteTrafficMonitor\secrets\router.cred`, machine-scope
    DPAPI, folder readable only by SYSTEM, Administrators and the service's own account
    (`NT SERVICE\ZteTrafficMonitor`);
  - portable mode / `ZteDiag --save-credentials`: `%LOCALAPPDATA%\ZteTrafficMonitor\router.user.cred`,
    current-user DPAPI. With the service installed, the dashboard keeps this current-user copy
    as well, because *Test connection* and the diagnostic run in the dashboard;
    *Remove saved password* deletes both copies.
- The desktop app hands a new password to the service over a local named pipe that rejects
  network clients; the password is never written to settings, the database, logs, reports or
  diagnostic files. Logs pass through a redactor that removes password, token and Wi-Fi key fields.
- `.gitignore` and `UploadToGitHub.bat` prevent databases, credential files, keys and router
  diagnostic output from being uploaded. The *shareable* diagnostic file removes MAC and IP
  addresses as well.

## Read-only operation

The collector requests status pages only. A built-in safety list blocks any endpoint whose name
suggests an action (reboot, reset, restore, upgrade, backup, apply, save, password, wizard,
ping/trace, account management, TR-069 and similar) - such pages are never requested, not even
during discovery.

## Known router vulnerability (important for your own safety)

**CVE-2026-34472** (CVSS 3.1: 7.1 High) affects the ZXHN H188A firmwares **V6.0.10P2_TE** and
**V6.0.10P3N3_TE**: a device on the local network can read Wi-Fi keys and PPPoE user names from
the pre-login wizard pages without logging in. The published research also reports that the
default administrator password is derived from the Wi-Fi key. This application never uses that
weakness. To protect yourself:

1. Change the router's administrator password to one that is **different** from the Wi-Fi key.
2. Do not give Wi-Fi access to people you do not trust (the attack needs local network access).
3. Ask WE (Telecom Egypt) whether a fixed firmware is available for your router.

References: [NVD CVE-2026-34472](https://nvd.nist.gov/vuln/detail/CVE-2026-34472),
[researcher's write-up](https://gist.github.com/minanagehsalalma/7a8516b9b00d0008f2f25750320560c9).

## Local permissions

The data folder `%ProgramData%\ZteTrafficMonitor` is writable by local users so that the
dashboard can read the history and save settings; the `secrets` sub-folder is not. On a shared
PC, anyone who can log in locally can therefore read the traffic history (not the password).

## Reporting a problem

Open a GitHub issue **without** attaching databases, credential files or unredacted diagnostic
reports. For security-sensitive reports use GitHub's private vulnerability reporting.
