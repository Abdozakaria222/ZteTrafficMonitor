using System.Globalization;
using System.Net.Sockets;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Sources;
using ZteTrafficMonitor.RouterIntegration.Local;
using ZteTrafficMonitor.RouterIntegration.Snmp;
using ZteTrafficMonitor.RouterIntegration.Upnp;
using ZteTrafficMonitor.RouterIntegration.Zte;

namespace ZteTrafficMonitor.RouterIntegration.Compatibility;

/// <summary>
/// Router Compatibility Diagnostic (Phase 2). Tests every data source on the real router and
/// classifies each capability. Nothing is reported as supported unless it was observed working.
/// The diagnostic is read-only: it never changes router settings.
/// </summary>
public sealed class CompatibilityTester
{
    private sealed record Point(long Ms, long? Down, long? Up, long? Session);

    private sealed class Series
    {
        public Series(CounterReading meta)
        {
            Meta = meta;
        }

        public CounterReading Meta { get; set; }

        public List<Point> Points { get; } = new();

        public bool HasBoth => Points.Any(p => p.Down is not null && p.Up is not null);

        public bool Monotonic
        {
            get
            {
                for (var i = 1; i < Points.Count; i++)
                {
                    if (Dec(Points[i - 1].Down, Points[i].Down) || Dec(Points[i - 1].Up, Points[i].Up))
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        private static bool Dec(long? a, long? b) => a is not null && b is not null && b < a;

        public long DeltaDown => Points.Count < 2 ? 0 : Math.Max(0, (Points[^1].Down ?? 0) - (Points[0].Down ?? 0));

        public long DeltaUp => Points.Count < 2 ? 0 : Math.Max(0, (Points[^1].Up ?? 0) - (Points[0].Up ?? 0));

        public long MaxValue => Points.Select(p => Math.Max(p.Down ?? 0, p.Up ?? 0)).DefaultIfEmpty(0).Max();

        public bool Saturated32 => Points.Count > 0 && Points.All(p => p.Down == uint.MaxValue || p.Up == uint.MaxValue);

        public bool IdenticalDirections =>
            Points.Count >= 2 && DeltaDown > 0 && DeltaDown == DeltaUp;
    }

    public async Task<CompatibilityReport> RunAsync(CompatibilityOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var report = new CompatibilityReport { StartedUtc = DateTimeOffset.UtcNow, Host = options.Host };

        void Log(string message)
        {
            report.Log.Add(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + message);
            progress?.Report(message);
        }

        void Add(string feature, string title, CapabilityStatus status, string method, string evidence) =>
            report.Results.Add(new CapabilityResult(feature, title, status, method, evidence));

        // ------------------------------------------------------------ 1. reachability
        Log("Checking that the router answers on the network...");
        var http80 = await TcpProbeAsync(options.Host, 80, ct).ConfigureAwait(false);
        var https443 = await TcpProbeAsync(options.Host, 443, ct).ConfigureAwait(false);
        Add("router.reachable", "Router reachable (management web server)",
            http80 || https443 ? CapabilityStatus.FullySupported : CapabilityStatus.NotSupported,
            "TCP connect to ports 80/443",
            $"Port 80: {(http80 ? "open" : "closed")}, port 443: {(https443 ? "open" : "closed")}.");

        var httpsDetail = "Port 443 closed.";
        var httpsStatus = CapabilityStatus.NotSupported;
        if (https443)
        {
            using var tls = new ZteSession(new ZteSessionOptions { Host = options.Host, UseHttps = true, Timeout = options.Timeout });
            try
            {
                var (status, _, _) = await tls.GetAsync("/", ct).ConfigureAwait(false);
                httpsStatus = status < 500 ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported;
                httpsDetail = $"HTTPS answered HTTP {status}; self-signed certificate SHA-256 {Short(tls.ObservedCertificateSha256)} (pinned on first use).";
            }
            catch (HttpRequestException ex)
            {
                httpsStatus = CapabilityStatus.PartiallySupported;
                httpsDetail = "Port 443 is open but the TLS handshake failed (" + ex.GetBaseException().Message + "). Older ZTE firmwares only offer legacy TLS; use HTTP on the home LAN.";
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                httpsStatus = CapabilityStatus.PartiallySupported;
                httpsDetail = "Port 443 is open but HTTPS timed out.";
            }
        }

        Add("router.https", "HTTPS management access", httpsStatus, "HTTPS GET /", httpsDetail);

        using var session = new ZteSession(new ZteSessionOptions { Host = options.Host, UseHttps = options.UseHttps, Timeout = options.Timeout });
        var loggedIn = false;
        DiscoveryResult? discovery = null;
        try
        {
            if (http80 || https443)
            {
                Log("Reading the router landing page...");
                report.UiFamily = await session.DetectFamilyAsync(ct).ConfigureAwait(false);
                Add("router.ui_family", "Web interface generation",
                    report.UiFamily == "unknown" ? CapabilityStatus.PartiallySupported : CapabilityStatus.FullySupported,
                    "Landing page markers",
                    report.UiFamily switch
                    {
                        "classic" => "Classic ZTE console (menuView/menuData Lua pages, ParaName/ParaValue XML).",
                        "vue" => "Vue-based ZTE console (vueData/vuejsonData endpoints).",
                        _ => "Could not identify the console type from the landing page.",
                    });

                Log("Reading how the router's login page logs in (read-only)...");
                report.LoginPageAnalysis = await LoginPageAnalyzer.AnalyzeAsync(session, ct).ConfigureAwait(false);
            }

            // ------------------------------------------------------------ 2. authentication
            if (options.Credentials is null)
            {
                Add("router.auth", "Authentication (router's own login)", CapabilityStatus.NotTested, "SHA-256 token login", "No credentials were provided to the diagnostic.");
            }
            else if (http80 || https443)
            {
                Log("Logging in with the router's own login procedure...");
                var outcome = await session.LoginAsync(options.Credentials.Username, options.Credentials.Password, ct).ConfigureAwait(false);
                loggedIn = outcome.Success;
                report.LoginTrace = session.LoginTrace.ToList();
                foreach (var step in report.LoginTrace)
                {
                    Log("  login: " + step);
                }

                Add("router.auth", "Authentication (router's own login)",
                    outcome.Success ? CapabilityStatus.FullySupported : CapabilityStatus.NotSupported,
                    outcome.Family == "vue" ? "loginsceneData token + SHA-256(password+token)" : "login_token + SHA-256(password+token)",
                    outcome.Message);
            }

            // ------------------------------------------------------------ 3. endpoint discovery
            if (loggedIn)
            {
                Log("Discovering the data pages this firmware exposes (read-only)...");
                discovery = await new ZteDiscovery().DiscoverAsync(session, progress, ct).ConfigureAwait(false);
                report.Inventory = discovery.Inventory;
                report.SkippedForSafety = discovery.SkippedForSafety;
                report.Profile = discovery.Profile;
                var existing = discovery.Inventory.Count(i => i.Exists);
                Add("api.inventory", "Discoverable data endpoints",
                    existing > 0 ? CapabilityStatus.FullySupported : CapabilityStatus.NotSupported,
                    "menuView/menuData + vueData probing (GET only)",
                    $"{existing} data endpoints returned structured data; {discovery.Inventory.Count} requests in total; {discovery.SkippedForSafety.Count} names skipped for safety.");
            }
            else
            {
                Add("api.inventory", "Discoverable data endpoints", CapabilityStatus.NotTested, "Requires login", "Login did not succeed, so the authenticated pages could not be read.");
            }

            foreach (var name in new[] { "vue_home_device_data_no_update_sess", "vue_client_data" })
            {
                var item = discovery?.Inventory.FirstOrDefault(i => i.Type == "vueData" && i.Tag == name);
                if (item is null)
                {
                    Add("api." + name, name, CapabilityStatus.NotTested, "GET /?_type=vueData&_tag=" + name, "Not probed (login required).");
                }
                else
                {
                    Add("api." + name, name,
                        item.Exists && item.Instances > 0 ? CapabilityStatus.FullySupported : CapabilityStatus.NotSupported,
                        "GET /?_type=vueData&_tag=" + name,
                        item.Exists
                            ? $"Exists: {item.Instances} records, objects: {string.Join(", ", item.ObjectFields.Keys)}; purposes: {(item.Purposes.Count == 0 ? "none" : string.Join(", ", item.Purposes))}."
                            : $"Not available on this firmware (HTTP {item.HttpStatus}, format {item.Format}{(item.RouterError is null ? string.Empty : ", " + item.RouterError)}).");
                }
            }

            // ------------------------------------------------------------ 4. firmware info
            RouterIdentity? identity = null;
            var webSnapshot = new RouterSnapshot { TimestampUtc = DateTimeOffset.UtcNow };
            ZteWebSource? web = null;
            if (loggedIn && discovery is not null && discovery.Profile.Endpoints.Count > 0)
            {
                web = new ZteWebSource(session, options.Credentials!, discovery.Profile);
                await web.CollectAsync(webSnapshot, ct).ConfigureAwait(false);
                identity = webSnapshot.Identity;
            }

            if (identity is not null)
            {
                report.Identity = identity with { SerialNumber = identity.SerialNumber is null ? null : "****" + Tail(identity.SerialNumber) };
                Add("router.firmware", "Firmware information", CapabilityStatus.FullySupported, "Device information page",
                    $"Model: {identity.Model ?? "?"}; hardware: {identity.HardwareVersion ?? "?"}; software: {identity.SoftwareVersion ?? "?"}; boot: {identity.BootVersion ?? "?"}.");
            }
            else
            {
                Add("router.firmware", "Firmware information", loggedIn ? CapabilityStatus.NotSupported : CapabilityStatus.NotTested,
                    "Device information page", loggedIn ? "No page with model/software version fields was found." : "Requires login.");
            }

            // ------------------------------------------------------------ 5. other sources
            UpnpSource? upnp = null;
            if (options.TestUpnp)
            {
                Log("Looking for UPnP Internet Gateway Device service...");
                string? location = null;
                upnp = new UpnpSource(options.Host, options.Timeout, () => null, l => location = l);
                var gw = await upnp.LocateAsync(ct).ConfigureAwait(false);
                report.UpnpLocation = location ?? gw?.Location.ToString();
                if (gw?.CommonInterfaceConfig is null)
                {
                    upnp = null;
                }
            }

            SnmpSource? snmp = null;
            if (options.TestSnmp)
            {
                Log("Testing SNMP (read-only)...");
                var client = new SnmpClient(options.Host, options.SnmpPort, options.SnmpCommunity, TimeSpan.FromSeconds(3));
                var sys = await client.GetAsync(new[] { SnmpSource.SysDescr, SnmpSource.SysUpTime }, ct).ConfigureAwait(false);
                var v3 = await SnmpClient.ProbeV3Async(options.Host, options.SnmpPort, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                if (sys is { Count: > 0 } && !sys[0].IsMissing)
                {
                    snmp = new SnmpSource(options.Host, options.SnmpPort, options.SnmpCommunity, TimeSpan.FromSeconds(3));
                    var ifaces = await snmp.ListInterfacesAsync(ct).ConfigureAwait(false);
                    var wan = SnmpSource.ChooseWan(ifaces);
                    Add("snmp.v2c", "SNMP v2c agent", CapabilityStatus.FullySupported, "GET sysDescr/sysUpTime",
                        $"Agent answered ({sys[0].Text}); {ifaces.Count} interfaces; WAN-like interface: {(wan is null ? "none" : wan.Value.Name)}.");
                }
                else
                {
                    Add("snmp.v2c", "SNMP v2c agent", CapabilityStatus.NotSupported, "GET sysDescr with the configured community",
                        "No SNMP v2c answer. Consumer ZTE firmwares normally do not run an SNMP agent on the LAN; enabling one would be a router configuration change and is not done by this application.");
                }

                Add("snmp.v3", "SNMP v3 agent", v3.Present ? CapabilityStatus.PartiallySupported : CapabilityStatus.NotSupported, "SNMPv3 engine-ID discovery (no credentials sent)",
                    v3.Present ? $"A v3 agent answered (engine {Short(v3.EngineId)}). Collecting over v3 requires an SNMPv3 user configured on the router; not used." : "No SNMPv3 agent answered.");
            }

            // ------------------------------------------------------------ 6. sampling
            var sources = new List<IDataSource>();
            if (web is not null)
            {
                sources.Add(web);
            }

            if (upnp is not null)
            {
                sources.Add(upnp);
            }

            if (snmp is not null)
            {
                sources.Add(snmp);
            }

            var local = new LocalAdapterSource(options.Host);
            sources.Add(local);
            var localMacs = LocalAdapterSource.GetLocalMacs();

            var snapshots = new List<RouterSnapshot>();
            var sampleCount = Math.Max(2, options.Samples);
            long activeBytes = 0;
            for (var s = 0; s < sampleCount; s++)
            {
                if (s > 0)
                {
                    if (s == 1 && options.ActiveDownloadTest)
                    {
                        Log("Active test: downloading a test file to validate counters (uses package data)...");
                        activeBytes = await DownloadAsync(options.ActiveDownloadUrl, ct).ConfigureAwait(false);
                        Log($"Downloaded {ByteUnits.FormatSmart(activeBytes, DisplayUnit.MB)}.");
                    }
                    else
                    {
                        Log($"Waiting {options.SampleIntervalSeconds} s before the next counter sample...");
                        await Task.Delay(TimeSpan.FromSeconds(options.SampleIntervalSeconds), ct).ConfigureAwait(false);
                    }
                }

                var snap = new RouterSnapshot { TimestampUtc = DateTimeOffset.UtcNow };
                foreach (var src in sources)
                {
                    await src.CollectAsync(snap, ct).ConfigureAwait(false);
                }

                snapshots.Add(snap);
                Log($"Sample {s + 1}/{sampleCount}: {snap.Counters.Count} counters, {snap.Devices.Count} devices.");
            }

            var series = BuildSeries(snapshots);
            var last = snapshots[^1];

            // ------------------------------------------------------------ 7. WAN analysis
            var webWan = series.Values.Where(x => x.Meta.Kind == CounterKind.Wan && x.Meta.SourceKey.StartsWith("wan:web:", StringComparison.Ordinal)).ToList();
            var upnpWan = series.Values.FirstOrDefault(x => x.Meta.SourceKey == UpnpSource.SourceKey);
            var snmpWan = series.Values.FirstOrDefault(x => x.Meta.SourceKey.StartsWith("wan:snmp:", StringComparison.Ordinal));
            var localSeries = series.Values.Where(x => x.Meta.Kind == CounterKind.LocalAdapter).ToList();

            if (webWan.Count > 0)
            {
                var best = webWan.OrderByDescending(x => x.MaxValue).First();
                var rounded = discovery?.Profile.Endpoints.Any(e => e.Purpose == EndpointPurpose.WanCounters && e.CountersAreRounded) == true;
                Add("wan.counters.web", "WAN traffic counters (router web interface)",
                    !best.Monotonic || rounded ? CapabilityStatus.PartiallySupported : CapabilityStatus.FullySupported,
                    "Interface status page byte counters",
                    $"{webWan.Count} WAN counter set(s); largest '{best.Meta.DisplayName}' = {ByteUnits.FormatSmart(best.MaxValue, DisplayUnit.GB)}; "
                    + $"change during test: down {ByteUnits.FormatSmart(best.DeltaDown, DisplayUnit.MB)}, up {ByteUnits.FormatSmart(best.DeltaUp, DisplayUnit.MB)}"
                    + (best.Monotonic ? "; increased monotonically." : "; DECREASED during the test (reset or wrap)."));
            }
            else
            {
                var idlePorts = snapshots.SelectMany(x => x.Notes).Where(n => n.StartsWith("WAN interface", StringComparison.Ordinal)).Distinct().ToList();
                var uplinkText = snapshots.Select(x => x.Wan).LastOrDefault(w => w?.Connected == true)?.Uplink;
                var evidence = !loggedIn
                    ? "Requires login."
                    : uplinkText == "DSL"
                        ? "The internet comes over the DSL line. On this firmware the DSL pages show line rates, noise margins and error counters, and the WAN connection page shows addresses and uptime - none of them has byte counters."
                          + (idlePorts.Count > 0 ? " The Ethernet WAN port does have byte counters, but nothing is connected to it, so it carries no internet traffic." : string.Empty)
                        : idlePorts.Count > 0
                            ? "The only WAN byte counters belong to a WAN port without link: " + string.Join(" ", idlePorts)
                            : "None of the discovered pages returned WAN byte counters.";
                Add("wan.counters.web", "WAN traffic counters (router web interface)",
                    loggedIn ? CapabilityStatus.NotSupported : CapabilityStatus.NotTested,
                    "Interface status page byte counters", evidence);
            }

            if (upnpWan is not null)
            {
                var saturated = upnpWan.Saturated32;
                Add("wan.counters.upnp", "WAN traffic counters (UPnP IGD)",
                    saturated ? CapabilityStatus.NotSupported : upnpWan.Monotonic ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported,
                    "WANCommonInterfaceConfig GetTotalBytesReceived/Sent",
                    saturated
                        ? "Counters are frozen at 4294967295 (firmware saturates instead of wrapping) - unusable."
                        : $"32-bit counters: past about 4 GB they either wrap around (handled) or, on some firmwares, stop at 4294967295 until the internet connection restarts (that period is recorded as Missing). Change during test: down {ByteUnits.FormatSmart(upnpWan.DeltaDown, DisplayUnit.MB)}, up {ByteUnits.FormatSmart(upnpWan.DeltaUp, DisplayUnit.MB)}.");
            }
            else
            {
                Add("wan.counters.upnp", "WAN traffic counters (UPnP IGD)", options.TestUpnp ? CapabilityStatus.NotSupported : CapabilityStatus.NotTested,
                    "SSDP discovery + SOAP", options.TestUpnp
                        ? "No UPnP Internet Gateway Device answered. UPnP may be disabled on the router or the Windows firewall may block the discovery reply (Install.bat adds a LocalSubnet rule)."
                        : "Skipped.");
            }

            if (snmpWan is not null)
            {
                Add("wan.counters.snmp", "WAN traffic counters (SNMP IF-MIB)", snmpWan.Monotonic ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported,
                    "ifHCInOctets/ifHCOutOctets (or 32-bit ifIn/OutOctets)", $"{snmpWan.Meta.DisplayName}: change down {ByteUnits.FormatSmart(snmpWan.DeltaDown, DisplayUnit.MB)}, up {ByteUnits.FormatSmart(snmpWan.DeltaUp, DisplayUnit.MB)}.");
            }

            var chosenWan = webWan.Where(x => x.Monotonic).OrderByDescending(x => x.MaxValue).FirstOrDefault()
                            ?? (snmpWan is { Monotonic: true } ? snmpWan : null)
                            ?? (upnpWan is { Monotonic: true, Saturated32: false } ? upnpWan : null);

            if (chosenWan is not null)
            {
                Add("wan.updown_separate", "Separate upload and download counters",
                    chosenWan.HasBoth && !chosenWan.IdenticalDirections ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported,
                    chosenWan.Meta.Origin ?? chosenWan.Meta.SourceKey,
                    chosenWan.HasBoth ? (chosenWan.IdenticalDirections ? "Both fields exist but changed by exactly the same amount - they may be the same counter." : "Download and upload are reported by separate counters that changed independently.") : "Only one direction is reported.");

                var width = chosenWan.Meta.CounterBits >= 64 || chosenWan.MaxValue > uint.MaxValue ? "64-bit" : "32-bit or not yet above 4 GiB (wrap-aware)";
                Add("wan.counter_type", "Counter type (cumulative vs session)", chosenWan.Monotonic ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported,
                    chosenWan.Meta.Origin ?? chosenWan.Meta.SourceKey,
                    $"Cumulative counters (they only increased during the test); width: {width}. "
                    + (last.RouterUptimeSeconds is { } up ? $"Router uptime {TimeUtil.FormatDuration(up * 1000)}; " : string.Empty)
                    + (last.Wan?.ConnectionUptimeSeconds is { } wu ? $"WAN session uptime {TimeUtil.FormatDuration(wu * 1000)}. " : string.Empty)
                    + "Whether they restart at router boot or at PPPoE reconnect is detected automatically during monitoring.");
            }
            else
            {
                Add("wan.updown_separate", "Separate upload and download counters", CapabilityStatus.NotSupported, "-", "No usable WAN counter source.");
                Add("wan.counter_type", "Counter type (cumulative vs session)", CapabilityStatus.NotSupported, "-", "No usable WAN counter source.");
            }

            Add("wan.reboot_survival", "Counters across router reboots", CapabilityStatus.NotTested, "Observed during monitoring",
                "Cannot be tested without rebooting the router (this tool never reboots it). The collector watches the router uptime and counters: if a reboot resets the counters, "
                + "the traffic after the reboot is counted from zero and only the short period between the last sample and the reboot is recorded as Missing.");

            Add("router.uptime", "Reboot detection (router uptime)",
                last.RouterUptimeSeconds is not null ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported,
                last.RouterUptimeOrigin ?? "Counter decrease heuristics",
                last.RouterUptimeSeconds is { } u2 ? $"Router uptime available: {TimeUtil.FormatDuration(u2 * 1000)}." : "No uptime field; reboots are detected only from counters decreasing.");

            Add("wan.status", "Internet connection status",
                last.Wan is not null ? CapabilityStatus.FullySupported : CapabilityStatus.RequiresAlternativeMethod,
                last.Wan is not null ? "Router WAN status" : "TCP probe from this PC",
                last.Wan is not null
                    ? $"WAN '{last.Wan.ConnectionName}'" + (last.Wan.Uplink is null ? string.Empty : $" over {last.Wan.Uplink}") + $": {last.Wan.Detail}."
                    : "The router did not expose WAN status; internet reachability will be probed from this PC (TCP handshake to 1.1.1.1:443).");

            // ------------------------------------------------------------ 8. LAN/WLAN interface counters
            var lanSeries = series.Values.Where(x => x.Meta.Kind == CounterKind.LanPort).ToList();
            var wlanSeries = series.Values.Where(x => x.Meta.Kind == CounterKind.WlanSsid).ToList();
            Add("lan.interface_counters", "LAN port counters", lanSeries.Count > 0 ? CapabilityStatus.FullySupported : loggedIn ? CapabilityStatus.NotSupported : CapabilityStatus.NotTested,
                "LAN status page", lanSeries.Count > 0 ? $"{lanSeries.Count} LAN port counter set(s) (local-side traffic, includes LAN-to-LAN transfers)." : "No LAN port byte counters found.");
            Add("wlan.interface_counters", "Wi-Fi (SSID) counters", wlanSeries.Count > 0 ? CapabilityStatus.FullySupported : loggedIn ? CapabilityStatus.NotSupported : CapabilityStatus.NotTested,
                "WLAN status page", wlanSeries.Count > 0 ? $"{wlanSeries.Count} SSID counter set(s)." : "No SSID byte counters found.");

            // ------------------------------------------------------------ 9. devices
            var devices = last.Devices;
            var deviceEndpoints = discovery?.Profile.Endpoints.Where(e => e.Purpose == EndpointPurpose.Devices).ToList() ?? new List<ZteEndpointUse>();
            Add("devices.detect", "Connected device detection", devices.Count > 0 ? CapabilityStatus.FullySupported : loggedIn ? CapabilityStatus.NotSupported : CapabilityStatus.NotTested,
                deviceEndpoints.Count > 0 ? string.Join(", ", deviceEndpoints.Select(e => e.Tag).Distinct()) : "Device list pages",
                $"{devices.Count} devices listed ({devices.Count(d => d.Online)} online).");
            Add("devices.mac_ip", "MAC and IPv4 addresses", devices.Any(d => d.IPv4 is not null) ? CapabilityStatus.FullySupported : devices.Count > 0 ? CapabilityStatus.PartiallySupported : CapabilityStatus.NotSupported,
                "Device list pages", $"{devices.Count} MAC addresses; {devices.Count(d => d.IPv4 is not null)} with IPv4.");
            Add("devices.ipv6", "IPv6 addresses", devices.Any(d => d.IPv6.Count > 0) ? CapabilityStatus.FullySupported : CapabilityStatus.NotSupported,
                "Device list pages", $"{devices.Count(d => d.IPv6.Count > 0)} devices with IPv6 addresses.");
            var wifi = devices.Count(d => d.Connection is ConnectionType.Wifi or ConnectionType.Wifi24 or ConnectionType.Wifi5);
            var eth = devices.Count(d => d.Connection == ConnectionType.Ethernet);
            Add("devices.wifi", "Wi-Fi client list", wifi > 0 ? CapabilityStatus.FullySupported : devices.Count > 0 ? CapabilityStatus.PartiallySupported : CapabilityStatus.NotSupported,
                "Device list pages", $"{wifi} Wi-Fi devices identified.");
            Add("devices.ethernet", "Ethernet client list", eth > 0 ? CapabilityStatus.FullySupported : devices.Count > 0 ? CapabilityStatus.PartiallySupported : CapabilityStatus.NotSupported,
                "Device list pages", $"{eth} Ethernet devices identified (0 can simply mean nothing is cabled right now).");
            var dhcp = report.Inventory.Any(i => i.Exists && i.Tag.Contains("dhcp", StringComparison.OrdinalIgnoreCase));
            Add("devices.dhcp", "DHCP client information", dhcp ? CapabilityStatus.FullySupported : devices.Any(d => d.IPv4 is not null) ? CapabilityStatus.PartiallySupported : CapabilityStatus.NotSupported,
                "DHCP pages", dhcp ? "A DHCP page was found." : "No dedicated DHCP page; IP addresses come from the device list.");
            var arp = report.Inventory.Any(i => i.Exists && i.Tag.Contains("arp", StringComparison.OrdinalIgnoreCase));
            Add("devices.arp", "ARP table", arp ? CapabilityStatus.FullySupported : CapabilityStatus.NotSupported, "ARP pages", arp ? "An ARP page was found." : "No ARP page exposed by this firmware.");

            var deviceSeries = series.Values.Where(x => x.Meta.Kind == CounterKind.Device).ToList();
            var thisPcDevice = deviceSeries.FirstOrDefault(x => x.Meta.DeviceMac is not null && localMacs.Contains(x.Meta.DeviceMac));
            var localPc = localSeries.FirstOrDefault();
            var directionStatus = CapabilityStatus.NotTested;
            var directionEvidence = "Not possible: this PC does not appear in a device table with byte counters.";
            if (thisPcDevice is not null && localPc is not null)
            {
                var localTotal = localPc.DeltaDown + localPc.DeltaUp;
                if (localTotal < 2_000_000)
                {
                    directionEvidence = "Too little traffic during the test to validate (run again with the active download test).";
                }
                else
                {
                    var direct = Math.Abs(thisPcDevice.DeltaDown - localPc.DeltaDown) + Math.Abs(thisPcDevice.DeltaUp - localPc.DeltaUp);
                    var swapped = Math.Abs(thisPcDevice.DeltaDown - localPc.DeltaUp) + Math.Abs(thisPcDevice.DeltaUp - localPc.DeltaDown);
                    var invert = swapped < direct * 0.5;
                    var ratio = localPc.DeltaDown > 0 ? (double)(invert ? thisPcDevice.DeltaUp : thisPcDevice.DeltaDown) / localPc.DeltaDown : 0;
                    foreach (var e in deviceEndpoints)
                    {
                        e.InvertDirection = invert ? !e.InvertDirection : e.InvertDirection;
                        e.DirectionVerified = true;
                    }

                    directionStatus = ratio is > 0.7 and < 1.3 ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported;
                    directionEvidence = $"Compared with this PC's own adapter: router download/adapter download = {ratio.ToString("P0", CultureInfo.InvariantCulture)}"
                                        + (invert ? "; firmware labels were reversed and have been corrected." : "; labels match.");
                }
            }

            var deviceCountersMonotonic = deviceSeries.Count > 0 && deviceSeries.All(x => x.Monotonic);
            Add("devices.counters", "Per-device traffic counters",
                deviceSeries.Count == 0 ? (loggedIn ? CapabilityStatus.NotSupported : CapabilityStatus.NotTested)
                : deviceCountersMonotonic ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported,
                deviceEndpoints.Count > 0 ? string.Join(", ", deviceEndpoints.Where(e => e.RxField is not null || e.TxField is not null).Select(e => e.Tag + " [" + e.RxField + "/" + e.TxField + "]").Distinct()) : "Device list pages",
                deviceSeries.Count == 0
                    ? "The device tables list devices but contain NO per-device byte counters."
                    : $"{deviceSeries.Count} online devices expose byte counters"
                      + (deviceSeries.Any(x => x.Meta.SessionSeconds is not null) ? " together with their online time (counters restart when a device reconnects; handled as a new session)." : "."));
            Add("devices.counter_direction", "Per-device counter direction validated", deviceSeries.Count == 0 ? CapabilityStatus.NotSupported : directionStatus,
                "This PC's adapter counters as reference", deviceSeries.Count == 0 ? "No per-device counters." : directionEvidence);

            var rateEndpoint = deviceEndpoints.FirstOrDefault(e => e.DownRateField is not null || e.UpRateField is not null);
            Add("devices.rates", "Per-device live rates",
                rateEndpoint is null ? (loggedIn ? CapabilityStatus.NotSupported : CapabilityStatus.NotTested) : CapabilityStatus.PartiallySupported,
                rateEndpoint is null ? "Device list pages" : rateEndpoint.Tag + " [" + rateEndpoint.DownRateField + "/" + rateEndpoint.UpRateField + "]",
                rateEndpoint is null ? "No live per-device rate fields." : "Live rate fields exist, but their unit is not validated, so they are NOT used for accounting (rates are never converted into measured consumption).");

            Add("local.adapter", "This PC's own adapter counters", localSeries.Count > 0 ? CapabilityStatus.FullySupported : CapabilityStatus.NotSupported,
                "Windows network adapter statistics",
                localSeries.Count > 0 ? $"{localSeries.Count} adapter(s) on the router's network. Exact for this PC only (includes LAN traffic)." : "No adapter of this PC uses the router as its gateway.");

            if (options.ActiveDownloadTest && chosenWan is not null && localPc is not null && activeBytes > 0)
            {
                var wanGain = chosenWan.DeltaDown;
                Add("wan.validation", "WAN counter validated against a known download",
                    wanGain >= activeBytes * 0.9 ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported,
                    "Active download test",
                    $"Downloaded {ByteUnits.FormatSmart(activeBytes, DisplayUnit.MB)}; WAN download counter grew {ByteUnits.FormatSmart(wanGain, DisplayUnit.MB)} (includes other devices' traffic and protocol overhead).");
            }

            // ------------------------------------------------------------ 10. session release
            if (loggedIn)
            {
                Log("Checking that logout releases the admin session...");
                await session.LogoutAsync(ct).ConfigureAwait(false);
                var stillIn = await session.VerifyLoggedInAsync(ct).ConfigureAwait(false);
                if (report.Profile is not null)
                {
                    report.Profile.LogoutVerified = !stillIn;
                }

                Add("session.logout", "Admin session release (logout)", stillIn ? CapabilityStatus.PartiallySupported : CapabilityStatus.FullySupported,
                    "logout_entry form post",
                    stillIn ? "The session was still valid after logout; the collector keeps ONE session open instead of logging in every minute." : "Logout verified; the collector may release the session after each poll if you enable that option.");
            }

            // ------------------------------------------------------------ 11. summaries
            SummarizeAccounting(report, chosenWan, lanSeries.Count + wlanSeries.Count, deviceSeries.Count, deviceCountersMonotonic, directionStatus, localSeries.Count > 0);
            AddRecommendations(report, identity, httpsStatus, chosenWan is not null, deviceSeries.Count > 0);
        }
        finally
        {
            report.FinishedUtc = DateTimeOffset.UtcNow;
        }

        Log("Diagnostic finished.");
        return report;
    }

    private static void SummarizeAccounting(CompatibilityReport report, Series? chosenWan, int interfaceSets, int deviceCounters, bool deviceMonotonic, CapabilityStatus direction, bool localAdapter)
    {
        if (chosenWan is not null)
        {
            report.Results.Add(new CapabilityResult("accounting.total_source", "Total internet consumption source",
                CapabilityStatus.FullySupported, chosenWan.Meta.Origin ?? chosenWan.Meta.SourceKey,
                $"Total internet usage will be accounted from '{chosenWan.Meta.DisplayName}' (real router WAN counters; LAN-to-LAN traffic is excluded, so nothing is double counted)."));
        }
        else if (interfaceSets > 0)
        {
            report.Results.Add(new CapabilityResult("accounting.total_source", "Total internet consumption source",
                CapabilityStatus.RequiresAlternativeMethod, "LAN/Wi-Fi interface counters",
                "No WAN counter exists. LAN + Wi-Fi interface counters can be shown, but they also contain LAN-to-LAN traffic (casting, file copies) and are NOT used as internet consumption. "
                + "A reliable total needs a WAN counter: enable UPnP on the router yourself, or use a gateway device that exposes WAN statistics."));
        }
        else
        {
            report.Results.Add(new CapabilityResult("accounting.total_source", "Total internet consumption source",
                CapabilityStatus.NotSupported, "-",
                "No traffic counter of any kind was found. Monthly accounting cannot be measured from this router with the current settings."));
        }

        if (deviceCounters > 0)
        {
            report.Results.Add(new CapabilityResult("accounting.per_device", "Per-device consumption accounting",
                deviceMonotonic && direction == CapabilityStatus.FullySupported ? CapabilityStatus.FullySupported : CapabilityStatus.PartiallySupported,
                "Per-device byte counters",
                direction == CapabilityStatus.FullySupported
                    ? "Per-device usage is measured from the router's own per-device counters (validated against this PC)."
                    : "Per-device counters exist; their direction/accuracy could not be fully validated yet, so per-device figures are labelled accordingly."));
        }
        else
        {
            report.Results.Add(new CapabilityResult("accounting.per_device", "Per-device consumption accounting",
                localAdapter ? CapabilityStatus.RequiresAlternativeMethod : CapabilityStatus.NotSupported,
                localAdapter ? "This PC only (Windows adapter counters)" : "-",
                "The router does not provide per-device byte counters, and this PC is not the gateway, so traffic of other devices never passes through it. "
                + "Exact per-device accounting for ALL devices therefore needs a device in the traffic path that counts per device, for example: an OpenWrt/compatible router placed behind the ZTE as the main Wi-Fi/LAN router (per-device accounting such as nlbwmon), "
                + "a router whose firmware has per-IP traffic statistics, or a managed switch with port mirroring for wired devices. Until then the application lists devices, tracks their sessions, "
                + "measures THIS PC exactly, and never invents per-device numbers."));
        }
    }

    private static void AddRecommendations(CompatibilityReport report, RouterIdentity? identity, CapabilityStatus https, bool hasWan, bool hasDeviceCounters)
    {
        if (https != CapabilityStatus.FullySupported)
        {
            report.Recommendations.Add("Use HTTP (not HTTPS) for the router connection on your home LAN - the router's HTTPS is unavailable or uses legacy TLS.");
        }

        if (!hasWan)
        {
            report.Recommendations.Add("No WAN counter was found. The router's UPnP service (on ZTE consoles of this generation usually under Local Network > UPnP) normally reports the "
                                       + "internet byte counters. UPnP also lets devices on your network open ports automatically; if you are comfortable with that, enable it yourself and run "
                                       + "this diagnostic again (this application never changes router settings).");
        }

        if (!hasDeviceCounters)
        {
            report.Recommendations.Add("Per-device usage cannot be measured from this router. See docs/ROUTER_COMPATIBILITY.md section 'Per-device accounting options'.");
        }

        report.Recommendations.Add("While the monitoring service is running it keeps one admin session; use 'Pause monitoring' in the app before opening the router's web page if the router refuses your browser login.");

        var sw = identity?.SoftwareVersion ?? string.Empty;
        if (sw.Contains("V6.0.10P2", StringComparison.OrdinalIgnoreCase) || sw.Contains("V6.0.10P3N3", StringComparison.OrdinalIgnoreCase))
        {
            report.Recommendations.Add("SECURITY: firmware " + sw + " is listed as affected by CVE-2026-34472 (unauthenticated disclosure of Wi-Fi/admin credentials on the LAN). "
                                       + "Make sure the admin password is different from the Wi-Fi password, keep untrusted devices off your network, and ask WE for a firmware update. This application does not use that weakness.");
        }
    }

    private static Dictionary<string, Series> BuildSeries(List<RouterSnapshot> snapshots)
    {
        var map = new Dictionary<string, Series>(StringComparer.Ordinal);
        foreach (var snap in snapshots)
        {
            var ms = snap.TimestampUtc.ToUnixTimeMilliseconds();
            foreach (var c in snap.Counters)
            {
                if (!map.TryGetValue(c.SourceKey, out var s))
                {
                    s = new Series(c);
                    map[c.SourceKey] = s;
                }

                s.Meta = c;
                s.Points.Add(new Point(ms, c.DownloadBytes, c.UploadBytes, c.SessionSeconds));
            }
        }

        return map;
    }

    private static async Task<bool> TcpProbeAsync(string host, int port, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task<long> DownloadAsync(string url, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[81920];
            long total = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += n;
            }

            return total;
        }
        catch (HttpRequestException)
        {
            return 0;
        }
    }

    private static string Short(string? value) =>
        string.IsNullOrEmpty(value) ? "?" : value.Length <= 16 ? value : value.Substring(0, 16) + "...";

    private static string Tail(string value) => value.Length <= 4 ? string.Empty : value.Substring(value.Length - 4);
}
