# Router compatibility report - ZTE ZXHN H188A V6.0 (WE)

This document separates three things clearly:

1. **What is publicly known** about the router (with sources).
2. **How the application decides** what your router supports (the diagnostic).
3. **What could not be verified yet** and the exact technical limitations, with alternatives.

> Status of this report: written during development **without access to a real H188A**.
> Nothing below is marked "supported" because of documentation alone. The authoritative result
> for *your* router is produced by the built-in **Router Compatibility Diagnostic**
> (*Router Configuration -> Run diagnostic*, or `Diagnose.bat`). Its report replaces the
> "expected" column below with tested facts.

## 1. Known facts about the device

| Item | Fact | Source |
|---|---|---|
| Model | ZXHN H188A, sold by WE / Telecom Egypt as the "PREMIUM Router" | [te.eg product page](https://te.eg/en/w/premium-router) |
| WAN | VDSL2 with vectoring (profiles up to 35b) / ADSL2+ on RJ-11, plus one 10/100/1000 RJ-45 WAN/LAN port | [te.eg product page](https://te.eg/en/w/premium-router) |
| Firmware versions seen in the field | `V6.0.10P2_TE`, `V6.0.10P3N3_TE` (hardware V6.0) | [NVD CVE-2026-34472](https://nvd.nist.gov/vuln/detail/CVE-2026-34472) |
| Web interface style | URL scheme with `_type` and `_tag` parameters handled by Lua scripts at the root path | [VulDB submission 834231](https://vuldb.com/submit/834231), [Exploit-DB 52593](https://www.exploit-db.com/raw/52593) |
| Platform | Linux, SquashFS + JFFS2, dual firmware banks, 128 MB RAM, proprietary DSL driver and **proprietary hardware NAT** (separate `qdma_lan` / `qdma_wan` paths) | [OpenWrt forum: "ZTE H188A documentation"](https://forum.openwrt.org/t/zte-h188a-documention/251522) |
| Security | CVE-2026-34472: unauthenticated disclosure of Wi-Fi keys and PPPoE user names through the pre-login wizard on the two firmwares above. **Never used by this application.** See [SECURITY.md](../SECURITY.md). | [NVD](https://nvd.nist.gov/vuln/detail/CVE-2026-34472), [researcher's write-up](https://gist.github.com/minanagehsalalma/7a8516b9b00d0008f2f25750320560c9) |

The `_type` / `_tag` scheme is the one used by ZTE's *classic* web console
(`?_type=menuView&_tag=...` loads a page, `?_type=menuData&_tag=..._lua.lua` returns its data as
`<ajax_response_xml_root>` XML with `ParaName` / `ParaValue` pairs). Newer ZTE models use a
*Vue* console with tags such as `vue_client_data` and `vue_home_device_data_no_update_sess`.
Which one a given H188A firmware uses is detected at run time; both are implemented.

## 2. How support is decided

The diagnostic performs only read-only requests, in this order:

1. Reachability of the management web server (HTTP, optionally HTTPS), console generation.
2. Login with the router's own mechanism: SHA-256(password + one-time login token) with the
   session token from the login page. Wrong password or router lock -> no retries.
3. Endpoint discovery: reads the menu pages the console itself advertises, extracts the data
   tags they load, and requests each one once. A safety list skips anything that sounds like an
   action (reboot, reset, restore, upgrade, backup, apply, save, password, wizard, ping, ...).
4. Classification by the field names actually returned: WAN counters, LAN/Wi-Fi counters,
   device tables, firmware information, uptime, WAN status.
5. Counter behaviour: several samples over time (do they increase? 32- or 64-bit? plain integers
   or rounded "1.2 GB" text? separate upload and download?), optionally an **active test** that
   downloads about 25 MB and checks that the WAN counter increased by at least that amount.
6. UPnP IGD (`GetTotalBytesReceived/Sent`), SNMP v2c (IF-MIB) and an SNMP v3 discovery probe.
7. This PC's adapter counters (always available; used for validation and for this PC's own usage).
8. Logout, to confirm the admin session can be released.

Each feature gets one of: **Fully Supported**, **Partially Supported**, **Not Supported**,
**Requires Alternative Method** - always with the evidence (endpoint, fields, sample values).

## 3. Feature matrix

"Expected" is an engineering estimate from the facts above; it is **not** a test result.

| Feature (diagnostic id) | Methods tried | Expected on H188A V6.0 | Why |
|---|---|---|---|
| Authentication (`router.auth`) | classic token login, Vue token login | Supported | Standard ZTE login; same request as the browser. |
| Firmware information (`router.firmware`) | device-info status page | Supported | Model / hardware / software version are on the status page. |
| Reboot detection (`router.uptime`) | uptime field | Likely supported | Needed to date counter resets; without it resets are still detected (counter decrease) but the lost minutes are dated less precisely. |
| WAN byte counters (`wan.counters.web`) | WAN / DSL / Ethernet-WAN statistics pages | **To be verified** | Classic consoles usually show cumulative bytes per WAN connection. Must be plain integers, increasing, with separate directions. Hardware NAT may make software counters miss offloaded traffic - the active test catches that. |
| WAN counters via UPnP (`wan.counters.upnp`) | UPnP IGD SOAP | Works only if UPnP is enabled on the router | 32-bit counters; wrap-around handled; saturation detected and rejected. |
| WAN counters via SNMP (`wan.counters.snmp`, `snmp.v2c`, `snmp.v3`) | SNMP v2c get/walk, v3 engine-ID probe | Probably not supported | ISP firmwares rarely run an SNMP agent on the LAN. Never enabled by this application. |
| Internet status (`wan.status`) | WAN connection status fields | Likely supported | Falls back to a TCP handshake to 1.1.1.1 (optional). |
| Device detection (`devices.*`) | LAN device / DHCP / Wi-Fi client tables, ARP | Supported | Device lists are part of the status pages. |
| Per-device counters (`devices.counters`) | byte counters in device tables, `vue_client_data`, `vue_home_device_data_no_update_sess` | **Probably not supported** | Classic consoles list devices without byte counters. Some Vue firmwares on other ZTE models expose per-client byte counters with online time; whether the H188A firmware has them is exactly what the diagnostic checks. |
| Per-device live rates (`devices.rates`) | rate fields in client tables | Unknown | If present, they can drive *optional* estimates (always labelled, never accounted). |
| LAN / Wi-Fi counters (`lan.*`, `wlan.*`) | interface statistics pages | Possibly | Informational only: they include local traffic, so they are never added to the package. |
| Logout (`session.logout`) | logout request + verification | To be verified | If logout is verified, the collector can release the session after every poll so your browser can log in at any time. |

## 4. Exact limitation for per-device consumption, and alternatives

If the diagnostic reports **Per-device traffic counters: Not Supported**, the technical reason is:
the router firmware does not publish per-client byte counters, and the traffic of other devices
never passes through this PC. A router-side accounting would also have to see hardware-NAT
offloaded flows, which software counters on this platform may not. **No method running only on a
Windows PC can measure other devices' traffic exactly** under these conditions. The application
therefore shows device lists and sessions, measures this PC exactly, and leaves the other devices'
consumption empty instead of guessing.

Reliable alternatives, best first:

| Option | Accuracy | Effort | Notes |
|---|---|---|---|
| A router with per-client traffic statistics behind the ZTE (OpenWrt with `nlbwmon`, or a consumer router that shows per-device statistics) | Exact per device (behind that router) | Medium | Put the ZTE in its normal mode and connect all clients to the second router (Wi-Fi off on the ZTE). The ZTE WAN counter remains the package total. |
| Managed switch with per-port counters | Exact per port | Medium | Works for wired devices only; one device per port. |
| This PC as gateway / proxy for other devices | Exact | High | Not recommended for a home network (single point of failure). |
| Install this application on each Windows PC | Exact per PC | Low | Each PC measures its own adapter; phones and TVs are not covered. |
| Optional *estimates* from router live rates (if the router has them) | Approximate | None | Disabled by default, always labelled "Estimated", never added to the package total. |

## 5. What to send when your firmware is not recognised

Run `Diagnose.bat`. In the output folder (`%ProgramData%\ZteTrafficMonitor\diagnostics`) there is
a `structure-dump-*.json` file: it lists endpoint names, field names and value *shapes* only - no
MAC addresses, IP addresses, names, passwords or Wi-Fi keys. That file is enough to add support for
a new firmware layout. Do not share the full report publicly.

## 6. Sources reviewed

- WE / Telecom Egypt, PREMIUM Router (ZXHN H188A) product page: https://te.eg/en/w/premium-router
- NVD, CVE-2026-34472: https://nvd.nist.gov/vuln/detail/CVE-2026-34472
- M. N. Salama, ZTE ZXHN router vulnerabilities (CVE-2026-34472/34473/34474): https://gist.github.com/minanagehsalalma/7a8516b9b00d0008f2f25750320560c9
- VulDB submission 834231: https://vuldb.com/submit/834231
- Exploit-DB 52593 (used only to understand the URL scheme; the technique is not used): https://www.exploit-db.com/raw/52593
- OpenWrt forum, "ZTE H188A documentation": https://forum.openwrt.org/t/zte-h188a-documention/251522
- Not reviewed (the page could not be loaded during development): https://github.com/Live2000/ZTE-Home-Router
