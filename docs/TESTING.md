# Testing

## Automated tests (simulated environment)

```
dotnet test tests\ZteTrafficMonitor.Tests\ZteTrafficMonitor.Tests.csproj
```

or `Build.bat`. The tests need no router and no network. Everything they create is **simulated
data** in temporary databases named `simulation-*.db`; they never touch real statistics.

| Area | What is verified |
|---|---|
| Counter math (`CounterDeltaCalculatorTests`) | normal deltas, recovered gaps, router reboot with dated reset, reset without evidence, 32-bit wrap, reset vs. wrap on an idle line, wrap during heavy use, saturation, implausible jumps, device reconnects, clock going backwards, never negative, long 32-bit gaps flagged |
| End to end (`CollectionEngineTests`) | real collection engine + SQLite against a simulated router with known ground truth: exact totals, per-device counters not added to the package, recovered gaps, router restart (only the unmeasurable part lost), 32-bit wrap, WAN reconnect not mistaken for a wrap, idempotent cycles, single-collector lease, billing-cycle change keeps history, download-only mode, de-duplicated alerts, simulation labelling, and a 400-step randomised run proving the total never exceeds the truth |
| Units, MAC, time | GB vs GiB, human sizes, MAC normalisation and randomised MACs, hour/day splitting across midnight |
| Billing | automatic cycles, clamped start days (29-31), contiguous cycles, custom ranges |
| ZTE parsing | ParaName/ParaValue XML, malformed XML fallback, JSON flattening, session timeout, login hash, endpoint classification, direction mapping, rounded values rejected, unsafe endpoints blocked |
| Storage | schema, backup/restore round trip, rotation, negative traffic rejected, sticky counter width, MAC identity with IP history and sessions |
| Reports | valid XLSX package, CSV with BOM and simulation label, Arabic labels |
| Predictions | projection and exhaustion date, unusual-day detection, no invented numbers without data |
| Localization | English and Arabic have the same keys and placeholders; every key used by the UI exists |

## Manual test on the real router

1. *Router Configuration -> Run diagnostic* (optionally with the active test). Keep the report.
2. Leave the service running for a day. Compare *Total Network Consumption* with the router's own
   statistics page and with WE's usage page.
3. Restart the router once: the dashboard must show a short *Missing* period and continue counting.
4. Shut the PC down for a few hours: after start-up the period must appear as *Recovered*.
5. Open the router's web page while monitoring runs; if it refuses the login, use *Pause monitoring*.
6. Switch language and theme on every page; export XLSX, CSV and PDF for the current cycle.

Record the results in the diagnostic report folder; they are the accuracy evidence for your
router and firmware.
