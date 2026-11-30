# Development guide

## Architecture

```
            ZTE H188A (192.168.1.1)
     web console | UPnP IGD | SNMP (if enabled)
                 |  read-only requests
   +-------------v------------------------------+
   | ZteTrafficMonitor.Service (Windows service) |
   |  CollectorWorker -> CollectionEngine        |----> SQLite (WAL)
   |  MaintenanceWorker (backups, retention,     |      %ProgramData%\ZteTrafficMonitor\data
   |    billing cycles, alerts)                  |
   |  IpcServerWorker  (named pipe, local only)  |
   +-------------^------------------------------+
                 | JSON over \\.\pipe\ZteTrafficMonitor.Ipc.v1
   +-------------+------------------------------+
   | ZteTrafficMonitor.Desktop (WPF)             |  reads history directly from SQLite,
   |  14 pages, tray icon, alerts, reports       |  live status / commands via the pipe
   +---------------------------------------------+
```

- **Collection is independent of the UI.** The service keeps collecting with no window open.
  Without the service, the desktop can run the same `CollectionEngine` in portable mode; the
  database lease guarantees that only one of them accounts traffic.
- **Data sources** implement `IDataSource` (`Core/Sources`) and add what they can to a
  `RouterSnapshot`: `ZteWebSource`, `UpnpSource`, `SnmpSource`, `LocalAdapterSource`,
  `SimulatedRouterSource`. `DataSourceFactory` builds them from settings and the saved profile.
- **CollectionEngine** (one transaction per cycle): reboot detection from router uptime, device
  observations (MAC identity, IP history, sessions), choice of the accounting source,
  `CounterDeltaCalculator` per counter, intervals/gaps/aggregates, optional labelled estimates.
- **Accounting**: `BillingCycleCalculator`, `UsageService` (cycle usage, closing cycles into
  immutable summaries), `PredictionEngine` (no AI: averages, least-squares trend, robust outliers),
  `AlertEvaluator` (de-duplicated alerts).
- **Reporting**: `ReportBuilder` -> `XlsxReportExporter` (dependency-free Open XML writer),
  `CsvReportExporter` (UTF-8 with BOM, formula-injection safe), `PdfReportExporter` (QuestPDF).

## IPC commands

`Ping`, `GetStatus`, `GetLive`, `GetNotifications`, `SetCredentials`, `ClearCredentials`,
`ReloadSettings`, `CollectNow`, `PauseCollection`, `ResumeCollection`, `BackupNow`,
`RestoreBackup` (see `Core/Ipc/IpcProtocol.cs`). The pipe allows interactive local users, SYSTEM
and Administrators and denies network logons.

## ZTE web integration

- `ZteSession`: HTTP session, console detection (classic / Vue), login (SHA-256 token), logout,
  session-timeout detection, protective login pause.
- `ZteDiscovery`: reads the menu pages the console advertises, extracts data tags
  (`*_lua.lua`, `vue_*`), requests each once, and classifies the result by field names
  (`FieldSemantics`). The `UnsafeName` pattern blocks every action-like endpoint.
- `ZteProfile`: the verified list of endpoints (view, tag, object, fields, direction, counter
  width) stored in the `settings` table under `router.zte.profile`. The collector requests only
  these endpoints.

### Adding a firmware layout

1. Ask for the `structure-dump-*.json` from `Diagnose.bat` (contains no private data).
2. If field names are new, add them to `FieldSemantics` (e.g. `RouterRxBytes`, `MacFields`).
3. If the data tags are not advertised by the menu pages, add them to `ZteDiscovery.KnownClassicData`
   or `KnownVueTags`.
4. Add a parser/classification test with the anonymised response shape in
   `tests/ZteTrafficMonitor.Tests/RouterIntegrationTests.cs`.

## Conventions

- `net10.0` libraries (testable anywhere), `net10.0-windows` for the service, desktop and ZteDiag.
- Nullable reference types on; no `async void` except UI event handlers.
- Bytes are `long`; times are UTC milliseconds; display units only at the edges.
- Never log secrets: use `Redactor.RedactSecrets` for anything that may contain router responses.
- UI strings live in `Desktop/Localization/Strings.en.xaml` and `Strings.ar.xaml`; every key must
  exist in both (enforced by `LocalizationTests`). Format strings use `{0}`, `{1}` placeholders.
- Data grid column headers use `{StaticResource ...}`; the window rebuilds its pages after a
  language change.

## Why these technology choices

| Choice | Reason |
|---|---|
| .NET 10 LTS | current long-term support release (.NET 8 and 9 support ended in November 2026) |
| WPF | mature Windows desktop UI with full right-to-left support |
| Microsoft.Data.Sqlite + SQL | precise control of the per-cycle transaction, UPSERT aggregates and indexes |
| Custom chart controls | no third-party chart dependency to break; simple bar/line/gauge charts are enough |
| QuestPDF | reliable PDF generation with Arabic text |
