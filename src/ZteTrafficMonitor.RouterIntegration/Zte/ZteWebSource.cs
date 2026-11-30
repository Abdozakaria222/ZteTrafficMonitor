using System.Text.RegularExpressions;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Security;
using ZteTrafficMonitor.Core.Sources;

namespace ZteTrafficMonitor.RouterIntegration.Zte;

/// <summary>
/// Dedicated ZTE ZXHN H188A V6.0 connector (also works with related ZTE consoles). It logs in
/// with the router's own mechanism and reads only the endpoints recorded in the verified profile.
/// </summary>
public sealed partial class ZteWebSource : IDataSource
{
    private readonly ZteSessionOptions _sessionOptions;
    private readonly Func<RouterCredentials?> _credentials;
    private readonly Func<string?>? _credentialProblem;
    private readonly Func<ZteProfile?> _loadProfile;
    private readonly Action<ZteProfile>? _saveProfile;
    private readonly bool _releaseAfterPoll;
    private readonly bool _ownsSession;
    private ZteSession _session;
    private int _consecutiveEmptyCycles;
    private DateTimeOffset _lastDiscoveryUtc = DateTimeOffset.MinValue;

    public ZteWebSource(
        ZteSessionOptions sessionOptions,
        Func<RouterCredentials?> credentials,
        Func<ZteProfile?> loadProfile,
        Action<ZteProfile>? saveProfile,
        bool releaseSessionAfterPoll,
        Func<string?>? credentialProblem = null)
    {
        _sessionOptions = sessionOptions;
        _credentials = credentials;
        _credentialProblem = credentialProblem;
        _loadProfile = loadProfile;
        _saveProfile = saveProfile;
        _releaseAfterPoll = releaseSessionAfterPoll;
        _session = new ZteSession(sessionOptions);
        _ownsSession = true;
    }

    /// <summary>Reads a fixed profile through an already logged-in session (used by the diagnostic).</summary>
    internal ZteWebSource(ZteSession sharedSession, RouterCredentials credentials, ZteProfile profile)
    {
        _sessionOptions = new ZteSessionOptions { Host = sharedSession.Host };
        _credentials = () => credentials;
        _loadProfile = () => profile;
        _saveProfile = null;
        _releaseAfterPoll = false;
        _session = sharedSession;
        _ownsSession = false;
        _lastDiscoveryUtc = DateTimeOffset.UtcNow;
    }

    public string Name => "ZTE web interface";

    public bool IsSimulation => false;

    public string? LastLoginMessage { get; private set; }

    public string? ObservedCertificateSha256 => _session.ObservedCertificateSha256;

    [GeneratedRegex(@"[^A-Za-z0-9_.:-]")]
    private static partial Regex KeyChars();

    public async Task CollectAsync(RouterSnapshot snapshot, CancellationToken ct)
    {
        var creds = _credentials();
        if (creds is null)
        {
            var problem = _credentialProblem?.Invoke();
            snapshot.Errors.Add(problem is null
                ? "ZTE web: router credentials are not configured (Router Configuration page)."
                : "ZTE web: the saved router password could not be read (" + problem + "). Enter it again on the Router Configuration page and press Save.");
            return;
        }

        try
        {
            if (!_session.IsLoggedIn)
            {
                var outcome = await _session.LoginAsync(creds.Username, creds.Password, ct).ConfigureAwait(false);
                LastLoginMessage = outcome.Message;
                snapshot.RouterReachable = true;
                if (!outcome.Success)
                {
                    snapshot.Errors.Add("ZTE web login: " + outcome.Message);
                    return;
                }
            }

            snapshot.RouterReachable = true;
            snapshot.Authenticated = true;

            var profile = _loadProfile();
            if (profile is null || profile.Endpoints.Count == 0 || profile.ClassifierVersion < ZteProfile.CurrentClassifierVersion || NeedsRediscovery())
            {
                profile = await DiscoverAsync(ct).ConfigureAwait(false);
                if (profile is null || profile.Endpoints.Count == 0)
                {
                    snapshot.Errors.Add("ZTE web: no usable data endpoints were found on this firmware. Run the compatibility diagnostic.");
                    return;
                }
            }

            var anyData = await ReadProfileAsync(profile, snapshot, creds, ct).ConfigureAwait(false);
            _consecutiveEmptyCycles = anyData ? 0 : _consecutiveEmptyCycles + 1;

            if (snapshot.Identity?.SoftwareVersion is { } sw && profile.FirmwareVersion is { } known
                && !string.Equals(sw, known, StringComparison.OrdinalIgnoreCase))
            {
                snapshot.Notes.Add($"Firmware changed from {known} to {sw}; endpoints will be re-discovered.");
                _consecutiveEmptyCycles = 99;
            }

            if (_releaseAfterPoll && profile.LogoutVerified)
            {
                await _session.LogoutAsync(ct).ConfigureAwait(false);
            }
        }
        catch (HttpRequestException ex)
        {
            snapshot.Errors.Add("ZTE web: router not reachable (" + ex.Message + ")");
            ResetSession();
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            snapshot.Errors.Add("ZTE web: request timed out.");
            ResetSession();
        }
    }

    private bool NeedsRediscovery() =>
        _consecutiveEmptyCycles >= 5 && DateTimeOffset.UtcNow - _lastDiscoveryUtc > TimeSpan.FromHours(6);

    private async Task<ZteProfile?> DiscoverAsync(CancellationToken ct)
    {
        _lastDiscoveryUtc = DateTimeOffset.UtcNow;
        var discovery = new ZteDiscovery { MaxViews = 30, MaxDataRequests = 70 };
        var result = await discovery.DiscoverAsync(_session, null, ct).ConfigureAwait(false);
        _consecutiveEmptyCycles = 0;
        if (result.Profile.Endpoints.Count > 0)
        {
            _saveProfile?.Invoke(result.Profile);
        }

        return result.Profile;
    }

    private void ResetSession()
    {
        if (!_ownsSession)
        {
            return;
        }

        _session.Dispose();
        _session = new ZteSession(_sessionOptions);
    }

    /// <summary>Clears the protective login pause after new credentials were saved.</summary>
    public void CredentialsChanged()
    {
        ResetSession();
    }

    private async Task<bool> ReadProfileAsync(ZteProfile profile, RouterSnapshot snapshot, RouterCredentials creds, CancellationToken ct)
    {
        var anyData = false;
        var deviceEndpoints = 0;
        var deviceEndpointsOk = 0;
        var relogged = false;

        // Group by view so that each menuView is requested once, right before its data tags.
        var groups = profile.Endpoints
            .GroupBy(e => (e.Type, e.Tag, e.View))
            .Select(g => g.ToList())
            .GroupBy(g => g[0].View ?? string.Empty)
            .ToList();

        foreach (var viewGroup in groups)
        {
            var view = viewGroup.Key;
            if (!string.IsNullOrEmpty(view))
            {
                await _session.GetViewAsync(view, ct).ConfigureAwait(false);
            }

            foreach (var uses in viewGroup)
            {
                var first = uses[0];
                if (uses.Any(u => u.Purpose == EndpointPurpose.Devices))
                {
                    deviceEndpoints++;
                }

                var (status, doc, _) = await _session.GetDataAsync(first.Type, first.Tag, ct).ConfigureAwait(false);
                if ((doc.IsSessionTimeout || status == 401 || status == 403) && !relogged)
                {
                    relogged = true;
                    var outcome = await _session.LoginAsync(creds.Username, creds.Password, ct).ConfigureAwait(false);
                    LastLoginMessage = outcome.Message;
                    if (!outcome.Success)
                    {
                        snapshot.Errors.Add("ZTE web re-login failed: " + outcome.Message);
                        snapshot.Authenticated = false;
                        return anyData;
                    }

                    if (!string.IsNullOrEmpty(view))
                    {
                        await _session.GetViewAsync(view, ct).ConfigureAwait(false);
                    }

                    (status, doc, _) = await _session.GetDataAsync(first.Type, first.Tag, ct).ConfigureAwait(false);
                }

                if (status >= 400 || doc.IsSessionTimeout || doc.IsError || doc.InstanceCount == 0)
                {
                    snapshot.Errors.Add($"ZTE web: {first.Type} {first.Tag} returned no data (HTTP {status}{(doc.ErrorString is null ? string.Empty : ", " + doc.ErrorString)}).");
                    continue;
                }

                anyData = true;
                foreach (var use in uses)
                {
                    if (doc.Objects.TryGetValue(use.ObjectName ?? string.Empty, out var instances) || TryAnyObject(doc, out instances))
                    {
                        Map(use, instances, snapshot);
                        if (use.Purpose == EndpointPurpose.Devices)
                        {
                            deviceEndpointsOk++;
                        }
                    }
                }
            }
        }

        snapshot.DeviceListComplete = deviceEndpoints > 0 && deviceEndpointsOk >= deviceEndpoints;
        return anyData;
    }

    private static bool TryAnyObject(ZteDocument doc, out List<ZteInstance> instances)
    {
        if (doc.Objects.Count == 1)
        {
            instances = doc.Objects.Values.First();
            return true;
        }

        instances = new List<ZteInstance>();
        return false;
    }

    private void Map(ZteEndpointUse use, List<ZteInstance> instances, RouterSnapshot snapshot)
    {
        switch (use.Purpose)
        {
            case EndpointPurpose.DeviceInfo:
                foreach (var inst in instances)
                {
                    var sw = inst.Get(FieldSemantics.SoftwareFields);
                    var model = inst.Get(FieldSemantics.ModelFields);
                    if (sw is null && model is null)
                    {
                        continue;
                    }

                    snapshot.Identity = new RouterIdentity(
                        model ?? snapshot.Identity?.Model,
                        inst.Get(FieldSemantics.HardwareFields) ?? snapshot.Identity?.HardwareVersion,
                        sw ?? snapshot.Identity?.SoftwareVersion,
                        inst.Get(FieldSemantics.BootFields) ?? snapshot.Identity?.BootVersion,
                        inst.Get(FieldSemantics.SerialFields) ?? snapshot.Identity?.SerialNumber,
                        _session.UiFamily);
                }

                break;

            case EndpointPurpose.RouterUptime:
                foreach (var inst in instances)
                {
                    var up = FieldSemantics.ParseDurationSeconds(inst.Get(FieldSemantics.RouterUptimeFields));
                    if (up is not null)
                    {
                        snapshot.RouterUptimeSeconds = up;
                        snapshot.RouterUptimeOrigin = "ZTE web (" + use.Tag + ")";
                        break;
                    }
                }

                break;

            case EndpointPurpose.WanStatus:
                MapWanStatus(instances, snapshot, UplinkOf(use.Tag, use.View));
                break;

            case EndpointPurpose.WanCounters:
            case EndpointPurpose.LanCounters:
            case EndpointPurpose.WlanCounters:
                MapInterfaceCounters(use, instances, snapshot);
                break;

            case EndpointPurpose.Devices:
                MapDevices(use, instances, snapshot);
                break;
        }
    }

    /// <summary>Which physical uplink a WAN status page describes (classic consoles name it in the tag or view).</summary>
    public static string? UplinkOf(string tag, string? view)
    {
        var text = tag + " " + view;
        if (text.Contains("TypeUplink=1", StringComparison.OrdinalIgnoreCase) || text.Contains("dsl", StringComparison.OrdinalIgnoreCase))
        {
            return "DSL";
        }

        if (text.Contains("TypeUplink=2", StringComparison.OrdinalIgnoreCase) || text.Contains("ethWan", StringComparison.OrdinalIgnoreCase))
        {
            return "Ethernet";
        }

        if (text.Contains("wan3g", StringComparison.OrdinalIgnoreCase) || text.Contains("wwan", StringComparison.OrdinalIgnoreCase))
        {
            return "Mobile";
        }

        if (text.Contains("pon", StringComparison.OrdinalIgnoreCase))
        {
            return "PON";
        }

        return null;
    }

    private static void MapWanStatus(List<ZteInstance> instances, RouterSnapshot snapshot, string? uplink)
    {
        WanStatus? best = null;
        foreach (var inst in instances)
        {
            var statusText = inst.Get(FieldSemantics.WanStatusFields);
            if (statusText is null)
            {
                continue;
            }

            var connected = statusText.Contains("connected", StringComparison.OrdinalIgnoreCase)
                            && !statusText.Contains("disconnected", StringComparison.OrdinalIgnoreCase)
                            || statusText.Equals("up", StringComparison.OrdinalIgnoreCase)
                            || statusText == "1";
            var candidate = new WanStatus(
                connected,
                inst.Get(FieldSemantics.WanNameFields),
                inst.Get(FieldSemantics.WanIpFields),
                FieldSemantics.ParseDurationSeconds(inst.Get(FieldSemantics.WanUptimeFields)),
                statusText,
                uplink);
            if (best is null || (connected && best.Connected != true))
            {
                best = candidate;
            }
        }

        // Several uplinks (DSL, Ethernet WAN, mobile) have their own status page; a connected
        // one is never replaced by an idle one that happens to be read later.
        if (best is not null && (snapshot.Wan is null || (best.Connected == true && snapshot.Wan.Connected != true)))
        {
            snapshot.Wan = best;
        }
    }

    private void MapInterfaceCounters(ZteEndpointUse use, List<ZteInstance> instances, RouterSnapshot snapshot)
    {
        var kind = use.Purpose switch
        {
            EndpointPurpose.WanCounters => CounterKind.Wan,
            EndpointPurpose.WlanCounters => CounterKind.WlanSsid,
            _ => CounterKind.LanPort,
        };

        for (var i = 0; i < instances.Count; i++)
        {
            var inst = instances[i];
            var (down, up) = ReadDirection(use, inst);
            if (down is null && up is null)
            {
                continue;
            }

            var label = (use.InstanceKeyField is null ? null : inst.Get(use.InstanceKeyField)) ?? ("#" + (i + 1));
            if (kind == CounterKind.Wan && FieldSemantics.ParseOnline(inst.Get(FieldSemantics.StatusFields)) == false)
            {
                // An unplugged WAN port (for example the Ethernet WAN port while the internet comes
                // over the DSL line) carries no internet traffic: its counters are not used.
                snapshot.Notes.Add("WAN interface " + label + " (" + use.Tag + ") has no link; its counters are not used as internet traffic.");
                continue;
            }
            var prefix = kind switch
            {
                CounterKind.Wan => "wan:web:",
                CounterKind.WlanSsid => "wlan:web:",
                _ => "lan:web:",
            };
            var key = prefix + Sanitize(use.Tag) + ":" + Sanitize(label);
            snapshot.Counters.Add(new CounterReading(
                key,
                kind,
                (kind == CounterKind.Wan ? "WAN " : kind == CounterKind.WlanSsid ? "Wi-Fi " : "LAN ") + label,
                down,
                up,
                Bits(use, down, up),
                Origin: "ZTE web " + use.Tag));
        }
    }

    /// <summary>
    /// Several pages list the same device (per-SSID list, home page list); one MAC is one device,
    /// so the observations are merged instead of being counted twice.
    /// </summary>
    public static void AddOrMerge(List<DeviceObservation> devices, DeviceObservation observation)
    {
        var index = devices.FindIndex(d => string.Equals(d.Mac, observation.Mac, StringComparison.Ordinal));
        if (index < 0)
        {
            devices.Add(observation);
            return;
        }

        var e = devices[index];
        var connection = e.Connection;
        if (connection == ConnectionType.Unknown
            || (connection == ConnectionType.Wifi && observation.Connection is ConnectionType.Wifi24 or ConnectionType.Wifi5))
        {
            connection = observation.Connection;
        }

        devices[index] = e with
        {
            IPv4 = e.IPv4 ?? observation.IPv4,
            IPv6 = e.IPv6.Concat(observation.IPv6).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            HostName = string.IsNullOrWhiteSpace(e.HostName) ? observation.HostName : e.HostName,
            Connection = connection,
            InterfaceName = e.InterfaceName ?? observation.InterfaceName,
            Online = e.Online || observation.Online,
            OnlineSeconds = e.OnlineSeconds ?? observation.OnlineSeconds,
            DownloadRateBytesPerSecond = e.DownloadRateBytesPerSecond ?? observation.DownloadRateBytesPerSecond,
            UploadRateBytesPerSecond = e.UploadRateBytesPerSecond ?? observation.UploadRateBytesPerSecond,
            RouterDeviceType = e.RouterDeviceType ?? observation.RouterDeviceType,
        };
    }

    private void MapDevices(ZteEndpointUse use, List<ZteInstance> instances, RouterSnapshot snapshot)
    {
        foreach (var inst in instances)
        {
            var mac = MacAddress.Normalize(inst.Get(FieldSemantics.MacFields));
            if (mac is null)
            {
                continue;
            }

            var onlineText = inst.Get(FieldSemantics.OnlineFields);
            var online = FieldSemantics.ParseOnline(onlineText) ?? true;
            var ipv6 = new List<string>();
            var ipv6Field = FieldSemantics.FindField(inst, FieldSemantics.IPv6Fields);
            if (ipv6Field is not null)
            {
                foreach (var part in (inst[ipv6Field] ?? string.Empty).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.Contains(':'))
                    {
                        ipv6.Add(part.Trim());
                    }
                }
            }

            var onlineSeconds = FieldSemantics.ParseDurationSeconds(inst.Get(FieldSemantics.OnlineSecondsFields));
            double? downRate = null;
            double? upRate = null;
            if (use.RateBytesPerUnit > 0)
            {
                downRate = ParseDouble(use.DownRateField is null ? null : inst.Get(use.DownRateField)) * use.RateBytesPerUnit;
                upRate = ParseDouble(use.UpRateField is null ? null : inst.Get(use.UpRateField)) * use.RateBytesPerUnit;
            }

            var ipv4 = inst.Get(FieldSemantics.IPv4Fields);
            if (ipv4 is not null && !System.Net.IPAddress.TryParse(ipv4, out _))
            {
                ipv4 = null;
            }

            var observation = new DeviceObservation(
                mac,
                ipv4,
                ipv6,
                inst.Get(FieldSemantics.HostNameFields),
                FieldSemantics.GuessConnection(use.ObjectName + " " + use.Tag, inst),
                inst.Get("AliasName", "Port", "Interface", "ESSID", "SSID"),
                online,
                onlineSeconds,
                downRate,
                upRate,
                inst.Get("IconType", "DevType", "DeviceType", "device_type"),
                "ZTE web " + use.Tag);
            AddOrMerge(snapshot.Devices, observation);

            var (down, up) = ReadDirection(use, inst);
            if (online && (down is not null || up is not null))
            {
                snapshot.Counters.Add(new CounterReading(
                    "dev:" + mac,
                    CounterKind.Device,
                    observation.HostName ?? mac,
                    down,
                    up,
                    Bits(use, down, up),
                    SessionSeconds: onlineSeconds,
                    DeviceMac: mac,
                    Origin: "ZTE web " + use.Tag));
            }
        }
    }

    private static double? ParseDouble(string? v) =>
        double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d >= 0 ? d : null;

    /// <summary>
    /// Converts router field values into (download, upload) from the user's side.
    /// WAN: bytes the router RECEIVED from the internet = download.
    /// LAN side (ports/SSIDs/devices): bytes the router SENT to the device = its download.
    /// </summary>
    internal static (long? Down, long? Up) ReadDirection(ZteEndpointUse use, ZteInstance inst)
    {
        if (use.CountersAreRounded)
        {
            // Human-formatted values ("1.2 GB") are not exact counters; they are not used for accounting.
            return (null, null);
        }

        var rx = use.RxField is null ? null : FieldSemantics.ParseLong(inst.Get(use.RxField));
        var tx = use.TxField is null ? null : FieldSemantics.ParseLong(inst.Get(use.TxField));
        long? down;
        long? up;
        if (use.UserPerspective)
        {
            down = rx;
            up = tx;
        }
        else if (use.LanSide)
        {
            down = tx;
            up = rx;
        }
        else
        {
            down = rx;
            up = tx;
        }

        return use.InvertDirection ? (up, down) : (down, up);
    }

    private static int Bits(ZteEndpointUse use, long? a, long? b) =>
        use.CounterBits >= 64 || a is > uint.MaxValue || b is > uint.MaxValue ? 64 : 32;

    private static string Sanitize(string text)
    {
        var s = KeyChars().Replace(text, "_");
        return s.Length > 60 ? s.Substring(0, 60) : s;
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _session.LogoutAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Releasing is best effort.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_ownsSession)
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await ReleaseAsync(cts.Token).ConfigureAwait(false);
        _session.Dispose();
    }
}
