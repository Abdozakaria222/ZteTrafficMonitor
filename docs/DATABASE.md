# Database

SQLite 3 in WAL mode, accessed with `Microsoft.Data.Sqlite` and hand-written SQL (exact control of
transactions, UPSERTs and indexes). All byte values are 64-bit integers; all times are Unix
milliseconds (UTC); day / hour keys are local time (`yyyy-MM-dd`, `yyyy-MM-dd HH`).

| File | Purpose |
|---|---|
| `%ProgramData%\ZteTrafficMonitor\data\traffic.db` | real history |
| `%ProgramData%\ZteTrafficMonitor\data\simulation.db` | simulation mode only - never mixed with real data |
| `%ProgramData%\ZteTrafficMonitor\backups\*.db` | verified backups and pre-restore / pre-upgrade copies |

Set the environment variable `ZTM_DATA_DIR` to relocate the data folder (portable / development use).

## Tables

| Table | Contents | Requirement covered |
|---|---|---|
| `settings` | application settings (JSON), router profile, UPnP location, collector state | ApplicationSettings |
| `routers`, `firmware_history` | router identity and every firmware version seen | Routers |
| `capabilities` | latest diagnostic result per feature (status, method, evidence, time) | compatibility |
| `devices` | one row per MAC: names, vendor, connection type, known/unknown, quota, online state | Devices |
| `device_ip_history` | every IPv4/IPv6 address per device with first/last seen | DeviceIPHistory |
| `device_sessions` | online periods per device | DeviceSessions |
| `counter_sources` | every counter (WAN, LAN port, SSID, device, this PC, estimates, logical `wan:total`) and its width (32/64 bit) | - |
| `counter_samples` | raw cumulative values per poll (+ session time, router uptime, epoch) | RawRouterCounters |
| `traffic_intervals` | traffic per source and interval with quality (Measured/Recovered/Estimated) | TrafficSamples |
| `monitoring_gaps` | missing or recovered periods with reason | data quality |
| `usage_hourly`, `usage_daily` | aggregates per source, hour/day and quality | HourlyUsage, DailyUsage |
| `billing_cycles`, `monthly_summaries` | cycles (quota, accounting mode) and their frozen totals | BillingCycles, MonthlyUsage |
| `alerts` | alerts with a unique de-duplication key and read state | Alerts |
| `monitoring_events` | resets, reboots, source changes, errors, closed cycles | MonitoringEvents |
| `app_logs` | important application log lines (redacted) | Logs |
| `collector_lease` | single-writer lease (owner + heartbeat) | duplicate prevention |

Monthly usage is not stored twice: open cycles are computed from `usage_daily`; closed cycles also
have an immutable row in `monthly_summaries`.

## Integrity rules

- One transaction per collection cycle (samples, intervals, gaps, aggregates, devices, events).
- `UNIQUE(source_id, start_ms)` on intervals and `UNIQUE(source_id, ts_ms)` on samples make writes idempotent.
- `CHECK (down_bytes >= 0 AND up_bytes >= 0 AND end_ms >= start_ms)` on intervals.
- Foreign keys enabled; `busy_timeout` 15 s; `synchronous=NORMAL` with WAL.
- Schema migrations only add structures (`PRAGMA user_version`); an older application refuses a newer database instead of damaging it.

## Retention (Settings -> Database & Backup)

| Data | Default | Note |
|---|---|---|
| raw counter samples | 60 days | the latest sample per source is always kept (baseline) |
| detailed intervals | 400 days | hourly/daily aggregates remain |
| hourly, daily, monthly totals, billing history | forever | |
| logs and events | 400 days | |

## Backups and recovery

- Automatic backup every 24 h (configurable), keeping 14 (configurable), made with SQLite's online
  backup API (consistent while the service writes) and verified with `PRAGMA integrity_check`
  before it is kept.
- *Back up now*, *Restore selected*, *Integrity check* and *Consistency check* (daily totals vs.
  stored intervals) are on the *Database & Backup* page.
- Restore verifies the backup first and saves the current database as `pre-restore-*.db`.
- `Install.bat` saves `pre-upgrade-*.db` before replacing program files.
