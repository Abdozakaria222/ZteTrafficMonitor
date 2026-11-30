# Counter accuracy and accounting rules

The package total is built from **one cumulative WAN byte counter** of the router. Every polling
cycle (default 60 s, configurable 10-300 s) stores the raw counter values, then converts the
difference to the previous sample into a traffic interval. This document describes exactly how.

## 1. One accounting source - no double counting

All counters are stored (router WAN via web / UPnP / SNMP, LAN ports, Wi-Fi networks, devices,
this PC), but only one WAN counter - the *accounting source* - feeds the logical source
`wan:total`, which is what the package, the dashboard, predictions and alerts use.

- Preference: router web WAN counter, then SNMP, then UPnP (the simulator only in simulation mode).
- The choice is sticky; a switch is logged as an event, and the interval that straddles the
  switch is recorded as *Missing* instead of being taken from two sources.
- LAN / Wi-Fi / device / this-PC counters include local traffic (e.g. file copies between PCs),
  so they are never added to the package total.
- Only one collector may write at a time (service **or** the desktop's portable mode). A lease in
  the database with a heartbeat enforces this; a second collector waits instead of counting again.
- Each interval is unique per source and start time (`UNIQUE(source_id, start_ms)`), so a repeated
  write can never add traffic twice.

## 2. From two samples to an interval

| Situation | Detection | Result | Quality |
|---|---|---|---|
| Normal poll | counter increased, gap <= 2.5 x interval | difference | Measured |
| Monitoring gap (PC off, service stopped, router unreachable) | samples further apart | exact difference, spread over the gap by time | Recovered (the gap is recorded) |
| Router restart | uptime went down, counter decreased | the new value counts from the restart time; time between the last sample and the restart | Measured/Recovered + **Missing** |
| Device reconnect / WAN reconnect | session or connection time restarted, counter decreased | same as restart, dated by the session start | as above |
| Counter decreased, no evidence | - | the new value counts from zero; the interval is flagged as partly unmeasured | Measured/Recovered + **Missing** |
| 32-bit wrap-around (UPnP, SNMP v1 counters) | decrease near 2^32 that matches the recent line speed | `new + 2^32 - old` | Measured |
| 32-bit counter stuck at 4294967295 | saturation | rejected; source marked unusable | Missing |
| Long gap on a 32-bit counter | more than 4 GB could have passed | recovered value stored **and** the gap flagged as possibly incomplete | Recovered + Missing |
| Implausible jump | faster than *Maximum plausible speed* (Settings, default 1000 Mbps) | rejected, new baseline | Missing |
| PC clock moved backwards | timestamp did not advance | nothing counted, new baseline | - |
| Router reboot but counter did not decrease | uptime evidence only | counted as continuous, with a note | Measured |

Rules that hold in every case:

- Traffic is never negative and never estimated into the package. Unmeasurable time stays *Missing*.
- A decrease is the only proof of a reset. Uptime / session times only tell **when** it happened.
- A 32-bit decrease is accepted as a wrap-around only if the implied traffic is consistent with
  3x the fastest rate seen in the last hour (at least 20 Mbps). Reading a reset as a wrap would
  invent up to 4 GB; reading a rare wrap as a reset loses at most one interval and is flagged.
- A counter that has once exceeded 2^32 is treated as 64-bit forever.
- Raw samples, intervals, gaps, hourly/daily aggregates and events are written in one SQLite
  transaction per cycle: a crash leaves either the whole cycle or nothing.

## 3. Time

Intervals are split at hour boundaries and booked to the local day and hour of each slice,
proportionally to time; integer remainders go to the last slice so daily totals are exact.
Billing cycles use local calendar days (Windows time zone, including Egypt's daylight-saving
changes). A start day that a month does not have (29-31) is moved to that month's last day.

## 4. Billing cycles never reset data

A new cycle is only a new date range over the same history. When a cycle ends, its totals are
written once into `monthly_summaries` (download, upload, measured, recovered, estimated, missing
time) and the row is never recalculated; the detailed history stays in place.
*Download only* or *download + upload* accounting can be chosen in Settings and applies to the
package figures; both directions are always stored.

## 5. Known differences to the ISP meter

Even a perfect router counter can differ slightly from WE's own usage meter:

- The ISP may count at a different layer (IP packets at the BRAS vs. interface bytes including
  PPPoE / Ethernet framing on the router). Expect a small, stable percentage difference.
- Traffic during *Missing* periods (shown on the dashboard) is not in the total.
- Traffic used by the router itself (firmware checks, TR-069) is on the WAN counter and is counted.

To calibrate, compare a complete billing cycle with the usage shown by WE; if the difference is
stable, it comes from the counting layer, not from lost data. The diagnostic's *active test*
(downloads about 25 MB) checks that the chosen WAN counter sees at least the downloaded bytes.

## 6. Units

`1 MB = 1,000,000 B`, `1 GB = 1,000,000,000 B` (ISP convention), `1 GiB = 1,073,741,824 B`.
Values are stored in bytes as 64-bit integers; units are applied only for display and reports.
