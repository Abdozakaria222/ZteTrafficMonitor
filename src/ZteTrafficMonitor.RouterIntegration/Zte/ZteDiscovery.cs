using System.Text.RegularExpressions;

namespace ZteTrafficMonitor.RouterIntegration.Zte;

/// <summary>What one probed endpoint returned (structure only - no values are kept here).</summary>
public sealed class EndpointInventoryItem
{
    public string Type { get; set; } = string.Empty;

    public string Tag { get; set; } = string.Empty;

    public string? View { get; set; }

    public int HttpStatus { get; set; }

    public string Format { get; set; } = string.Empty;

    public string? RouterError { get; set; }

    public int Instances { get; set; }

    public int Bytes { get; set; }

    public Dictionary<string, List<string>> ObjectFields { get; set; } = new();

    public List<string> Purposes { get; set; } = new();

    public List<string> AdvertisedDataTags { get; set; } = new();

    public bool Exists => HttpStatus is > 0 and < 400 && Format is "xml" or "json" && RouterError is null;
}

public sealed class DiscoveryResult
{
    public List<EndpointInventoryItem> Inventory { get; } = new();

    public ZteProfile Profile { get; } = new();

    /// <summary>Parsed documents of successful data endpoints (kept in memory for the diagnostic only).</summary>
    public Dictionary<string, ZteDocument> Documents { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> SkippedForSafety { get; } = new();

    public static string DocKey(string type, string tag) => type + "|" + tag;
}

/// <summary>
/// Discovers which read-only data endpoints THIS firmware exposes, the same way the router's
/// own web pages load them (menuView then menuData, or vueData). Requests are GET only, are
/// spaced out, are capped in number, and skip anything that could relate to configuration
/// changes, credentials, wizards or maintenance actions.
/// </summary>
public sealed partial class ZteDiscovery
{
    /// <summary>Views/tags seen on related ZTE firmwares (H288A/H298A/F6640/H6745 families). Unverified for H188A V6.</summary>
    public static readonly string[] KnownClassicViews =
    {
        "statusMgr", "localNetStatus", "ethWanStatus", "ethSfpWanStatus", "dslWanStatus", "wanStatus", "internetStatus",
        "dslStatus", "ptmWanStatus", "atmWanStatus", "wlanStatus", "lanStatus", "homePage", "netTopo", "lanDevStatus",
        "wlanClientStat", "dhcpClient", "accessDev", "deviceInfo", "wanConnStatus", "vdslStatus", "lanMgrStatus",
    };

    public static readonly (string View, string Tag)[] KnownClassicData =
    {
        ("statusMgr", "devmgr_statusmgr_lua.lua"),
        ("localNetStatus", "accessdev_landevs_lua.lua"),
        ("localNetStatus", "accessdev_ssiddev_lua.lua"),
        ("localNetStatus", "wlan_client_stat_lua.lua"),
        ("localNetStatus", "accessdev_homepage_lua.lua"),
        ("localNetStatus", "status_lan_info_lua.lua"),
        ("ethWanStatus", "wan_internetstatus_lua.lua&TypeUplink=2&pageType=1"),
        ("ethWanStatus", "wan_internet_lua.lua&TypeUplink=2&pageType=1"),
        ("ethSfpWanStatus", "eth_sfp_interface_status_lua.lua"),
        ("dslWanStatus", "wan_internetstatus_lua.lua&TypeUplink=1&pageType=1"),
        ("dslWanStatus", "dsl_interface_status_lua.lua"),
    };

    /// <summary>Tags used by the newer Vue consoles (named in the project brief plus public integrations).</summary>
    public static readonly string[] KnownVueTags =
    {
        "vue_home_device_data_no_update_sess", "vue_client_data", "localnet_lan_info_lua", "vue_home_device_data",
        "vue_userif_data", "vue_wan_info_data", "vue_dev_info_data", "vue_statistic_data",
    };

    [GeneratedRegex(@"(?i)(reboot|restart|reset|restore|factory|upgrade|firmware|backup|delete|remove|apply|save|logout|logoff|ping|trace|diag|wps|telnet|ssh|password|passwd|pwd|psk|wpakey|wizard|tedata|account|usermgr|login|cert|tr069|acs|preempt|derestart|cfg_|config)")]
    private static partial Regex UnsafeName();

    [GeneratedRegex(@"(?<tag>[A-Za-z0-9_]+_lua\.lua)(?<extra>(?:&[A-Za-z0-9_]+=[A-Za-z0-9_]+)*)")]
    private static partial Regex ClassicDataTag();

    [GeneratedRegex(@"menuView&_tag=(?<v>[A-Za-z0-9_]+)")]
    private static partial Regex MenuViewRef();

    [GeneratedRegex(@"(?i)menu_?page\s*[=:]\s*[""'](?<v>[A-Za-z0-9_]+)[""']")]
    private static partial Regex MenuPageAttr();

    [GeneratedRegex(@"[""'](?<v>[a-z][A-Za-z0-9]{2,40}(?:Status|Mgr|Stat|Info|Topo|List|Dev))[""']")]
    private static partial Regex ViewLikeWord();

    [GeneratedRegex(@"(?i)<script[^>]+src\s*=\s*[""'](?<src>[^""']+\.js[^""']*)[""']")]
    private static partial Regex ScriptSrc();

    [GeneratedRegex(@"(?:vueData|vuejsonData|hiddenData)&_tag=(?<t>[A-Za-z0-9_]+)")]
    private static partial Regex VueTagRef();

    [GeneratedRegex(@"[""'](?<t>vue_[a-z0-9_]{3,60}|[a-z][a-z0-9_]{2,60}_lua)[""']")]
    private static partial Regex VueTagLiteral();

    /// <summary>Live throughput fields named from the client's side (link-rate fields such as TxRate/RxRate are NOT used).</summary>
    public static readonly string[] DownRateNames = { "DownRate", "DownSpeed", "CurrentDownRate", "RealDownRate", "DownloadSpeed", "down_rate", "DownloadRate" };

    public static readonly string[] UpRateNames = { "UpRate", "UpSpeed", "CurrentUpRate", "RealUpRate", "UploadSpeed", "up_rate", "UploadRate" };

    public static bool IsUnsafe(string name) => UnsafeName().IsMatch(name);

    public int MaxViews { get; init; } = 45;

    public int MaxDataRequests { get; init; } = 110;

    public int MaxScripts { get; init; } = 6;

    public async Task<DiscoveryResult> DiscoverAsync(ZteSession session, IProgress<string>? progress, CancellationToken ct)
    {
        var result = new DiscoveryResult();
        result.Profile.UiFamily = session.UiFamily;
        result.Profile.ClassifierVersion = ZteProfile.CurrentClassifierVersion;
        var budget = MaxDataRequests;
        var fetchedData = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var sources = new List<string>();
        if (!string.IsNullOrEmpty(session.RootPageHtml))
        {
            sources.Add(session.RootPageHtml);
            foreach (var js in await LoadScriptsAsync(session, session.RootPageHtml, ct).ConfigureAwait(false))
            {
                sources.Add(js);
            }
        }

        // 1) Always check the two Vue endpoints named in the brief (they may not exist on classic firmware).
        foreach (var tag in KnownVueTags.Concat(ExtractVueTags(sources)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (budget <= 0)
            {
                break;
            }

            if (IsUnsafe(tag))
            {
                result.SkippedForSafety.Add("vueData:" + tag);
                continue;
            }

            var isNamedTarget = tag is "vue_home_device_data_no_update_sess" or "vue_client_data";
            if (session.UiFamily != "vue" && !isNamedTarget)
            {
                continue;
            }

            progress?.Report("Probing vueData " + tag);
            budget--;
            await ProbeDataAsync(session, result, "vueData", tag, null, ct).ConfigureAwait(false);
        }

        // 2) Classic menuView/menuData discovery.
        if (session.UiFamily != "vue")
        {
            // Views the console links to come first, then views seen on related firmwares,
            // then view-like words from its scripts (guesses).
            var views = ExtractLinkedViews(sources);
            views.AddRange(KnownClassicViews);
            views.AddRange(ExtractViews(sources));
            var viewCount = 0;
            foreach (var view in views.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (viewCount >= MaxViews || budget <= 0)
                {
                    break;
                }

                if (IsUnsafe(view))
                {
                    result.SkippedForSafety.Add("menuView:" + view);
                    continue;
                }

                viewCount++;
                progress?.Report("Reading view " + view);
                var (status, body) = await session.GetViewAsync(view, ct).ConfigureAwait(false);
                var viewItem = new EndpointInventoryItem
                {
                    Type = "menuView",
                    Tag = view,
                    HttpStatus = status,
                    Format = status < 400 ? "html" : "error",
                    Bytes = body.Length,
                };
                result.Inventory.Add(viewItem);
                if (status >= 400 || body.Length == 0)
                {
                    continue;
                }

                var viewDoc = ZteResponseParser.Parse(body);
                if (viewDoc.IsSessionTimeout)
                {
                    viewItem.RouterError = viewDoc.ErrorString ?? "login page";
                    continue;
                }

                var advertised = ExtractClassicDataTags(body)
                    .Concat(KnownClassicData.Where(k => k.View.Equals(view, StringComparison.OrdinalIgnoreCase)).Select(k => k.Tag))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                viewItem.AdvertisedDataTags = advertised;

                var perView = 0;
                foreach (var tag in advertised)
                {
                    if (budget <= 0 || perView >= 15)
                    {
                        break;
                    }

                    if (IsUnsafe(tag))
                    {
                        result.SkippedForSafety.Add("menuData:" + tag);
                        continue;
                    }

                    if (!fetchedData.Add(tag))
                    {
                        continue;
                    }

                    perView++;
                    budget--;
                    progress?.Report("Reading data " + tag);
                    if (session.LastView != view)
                    {
                        await session.GetViewAsync(view, ct).ConfigureAwait(false);
                    }

                    await ProbeDataAsync(session, result, "menuData", tag, view, ct).ConfigureAwait(false);
                }
            }
        }

        result.Profile.FirmwareVersion = FindFirmware(result);
        return result;
    }

    private static async Task<List<string>> LoadScriptsAsync(ZteSession session, string html, CancellationToken ct)
    {
        var list = new List<string>();
        var count = 0;
        foreach (Match m in ScriptSrc().Matches(html))
        {
            if (count >= 6)
            {
                break;
            }

            var src = m.Groups["src"].Value;
            if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !src.Contains(session.Host, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                var idx = src.IndexOf('/', src.IndexOf("//", StringComparison.Ordinal) + 2);
                src = idx > 0 ? src.Substring(idx) : "/";
            }

            if (!src.StartsWith('/'))
            {
                src = "/" + src;
            }

            try
            {
                var (status, body, _) = await session.GetAsync(src, ct).ConfigureAwait(false);
                if (status < 400 && body.Length < 4_000_000)
                {
                    list.Add(body);
                    count++;
                }
            }
            catch (HttpRequestException)
            {
            }
        }

        return list;
    }

    public static IEnumerable<string> ExtractClassicDataTags(string text)
    {
        foreach (Match m in ClassicDataTag().Matches(text))
        {
            var tag = m.Groups["tag"].Value;
            var extra = m.Groups["extra"].Value;
            yield return tag + extra;
            if (tag.StartsWith("wan_internet", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(extra))
            {
                // The page builds the uplink parameter in script; try the documented variants.
                yield return tag + "&TypeUplink=1&pageType=1";
                yield return tag + "&TypeUplink=2&pageType=1";
            }
        }
    }

    /// <summary>Views the console links to explicitly (menuView URLs and menupage attributes).</summary>
    public static List<string> ExtractLinkedViews(IEnumerable<string> sources)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in sources)
        {
            foreach (Match m in MenuViewRef().Matches(text))
            {
                if (seen.Add(m.Groups["v"].Value))
                {
                    ordered.Add(m.Groups["v"].Value);
                }
            }

            foreach (Match m in MenuPageAttr().Matches(text))
            {
                if (seen.Add(m.Groups["v"].Value))
                {
                    ordered.Add(m.Groups["v"].Value);
                }
            }
        }

        return ordered;
    }

    /// <summary>
    /// View names the console references: explicit links first, then view-like words found in
    /// its scripts (guesses).
    /// </summary>
    public static IEnumerable<string> ExtractViews(IEnumerable<string> sources)
    {
        var texts = sources.ToList();
        var ordered = ExtractLinkedViews(texts);
        var seen = new HashSet<string>(ordered, StringComparer.OrdinalIgnoreCase);
        foreach (var text in texts)
        {
            foreach (Match m in ViewLikeWord().Matches(text))
            {
                if (seen.Add(m.Groups["v"].Value))
                {
                    ordered.Add(m.Groups["v"].Value);
                }
            }
        }

        return ordered;
    }

    public static IEnumerable<string> ExtractVueTags(IEnumerable<string> sources)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in sources)
        {
            foreach (Match m in VueTagRef().Matches(text))
            {
                set.Add(m.Groups["t"].Value);
            }

            foreach (Match m in VueTagLiteral().Matches(text))
            {
                set.Add(m.Groups["t"].Value);
            }
        }

        return set.Take(80);
    }

    private static async Task ProbeDataAsync(ZteSession session, DiscoveryResult result, string type, string tag, string? view, CancellationToken ct)
    {
        int status;
        ZteDocument doc;
        string raw;
        try
        {
            (status, doc, raw) = await session.GetDataAsync(type, tag, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            result.Inventory.Add(new EndpointInventoryItem { Type = type, Tag = tag, View = view, HttpStatus = 0, Format = "error", RouterError = ex.Message });
            return;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            result.Inventory.Add(new EndpointInventoryItem { Type = type, Tag = tag, View = view, HttpStatus = 0, Format = "timeout" });
            return;
        }

        var item = new EndpointInventoryItem
        {
            Type = type,
            Tag = tag,
            View = view,
            HttpStatus = status,
            Format = doc.Format,
            Instances = doc.InstanceCount,
            Bytes = raw.Length,
            RouterError = doc.IsError || doc.IsSessionTimeout ? doc.ErrorString ?? "session/login page" : null,
        };

        foreach (var kv in doc.Objects)
        {
            item.ObjectFields[kv.Key] = kv.Value.SelectMany(i => i.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        }

        result.Inventory.Add(item);
        if (status < 400 && item.RouterError is null && doc.InstanceCount > 0)
        {
            result.Documents[DiscoveryResult.DocKey(type, tag)] = doc;
            Classify(item, doc, type, tag, view, result.Profile);
        }
    }

    /// <summary>Decides what an endpoint can be used for, based on the field names it actually returned.</summary>
    public static void Classify(EndpointInventoryItem item, ZteDocument doc, string type, string tag, string? view, ZteProfile profile)
    {
        foreach (var (objectName, instances) in doc.Objects.Select(kv => (kv.Key, kv.Value)))
        {
            if (instances.Count == 0)
            {
                continue;
            }

            var fields = new ZteInstance();
            foreach (var inst in instances)
            {
                foreach (var kv in inst)
                {
                    if (!fields.ContainsKey(kv.Key) || string.IsNullOrWhiteSpace(fields[kv.Key]))
                    {
                        fields[kv.Key] = kv.Value;
                    }
                }
            }

            var firstId = instances[0].Get("_InstID") ?? string.Empty;
            var context = tag + " " + (view ?? string.Empty) + " " + objectName + " " + firstId;

            var rx = FieldSemantics.FindField(fields, FieldSemantics.RouterRxBytes);
            var tx = FieldSemantics.FindField(fields, FieldSemantics.RouterTxBytes);
            var userDown = FieldSemantics.FindField(fields, FieldSemantics.UserDownloadBytes);
            var userUp = FieldSemantics.FindField(fields, FieldSemantics.UserUploadBytes);
            var hasCounters = rx is not null || tx is not null || userDown is not null || userUp is not null;
            var userPerspective = rx is null && tx is null && (userDown is not null || userUp is not null);
            var rxField = userPerspective ? userDown : rx;
            var txField = userPerspective ? userUp : tx;
            var rounded = hasCounters && instances.Any(i =>
                (rxField is not null && i.TryGetValue(rxField, out var a) && !string.IsNullOrWhiteSpace(a) && !FieldSemantics.IsPlainCounter(a))
                || (txField is not null && i.TryGetValue(txField, out var b) && !string.IsNullOrWhiteSpace(b) && !FieldSemantics.IsPlainCounter(b)));
            var bits = instances.Any(i => ExceedsUInt32(i, rxField) || ExceedsUInt32(i, txField)) ? 64 : 32;

            var mac = FieldSemantics.FindField(fields, FieldSemantics.MacFields);
            var macValid = mac is not null && instances.Any(i => Core.MacAddress.Normalize(i.Get(mac)) is not null);

            // A client list names its devices (IP address or host name). Interface tables (LAN
            // ports, the Ethernet WAN port) also carry a MAC address - the port's own - but no
            // client identity: on the H188A V6 they were wrongly listed as connected devices.
            var clientIdentity = FieldSemantics.HasAny(fields, FieldSemantics.IPv4Fields)
                                 || FieldSemantics.HasAny(fields, FieldSemantics.IPv6Fields)
                                 || FieldSemantics.HasAny(fields, FieldSemantics.HostNameFields);
            var isClientList = macValid && clientIdentity;
            var downRateField = isClientList ? FieldSemantics.FindField(fields, DownRateNames) : null;
            var upRateField = isClientList ? FieldSemantics.FindField(fields, UpRateNames) : null;

            void AddUse(EndpointPurpose purpose, bool lanSide)
            {
                if (profile.Endpoints.Any(e => e.Type == type && e.Tag == tag && e.Purpose == purpose && string.Equals(e.ObjectName, objectName, StringComparison.OrdinalIgnoreCase)))
                {
                    return;
                }

                profile.Endpoints.Add(new ZteEndpointUse
                {
                    View = type == "menuData" ? view : null,
                    Type = type,
                    Tag = tag,
                    Purpose = purpose,
                    ObjectName = objectName,
                    RxField = rxField,
                    TxField = txField,
                    UserPerspective = userPerspective,
                    LanSide = lanSide,
                    CounterBits = bits,
                    InstanceKeyField = FieldSemantics.FindField(fields, FieldSemantics.InstanceIdFields),
                    CountersAreRounded = rounded,
                    DownRateField = purpose == EndpointPurpose.Devices ? downRateField : null,
                    UpRateField = purpose == EndpointPurpose.Devices ? upRateField : null,
                    RateBytesPerUnit = 0,
                });
                item.Purposes.Add(purpose + "(" + objectName + ")");
            }

            if (isClientList)
            {
                AddUse(EndpointPurpose.Devices, lanSide: true);
            }
            else if (hasCounters)
            {
                if (FieldSemantics.LooksLikeWan(context))
                {
                    AddUse(EndpointPurpose.WanCounters, lanSide: false);
                }
                else if (FieldSemantics.LooksLikeWlan(context))
                {
                    AddUse(EndpointPurpose.WlanCounters, lanSide: true);
                }
                else if (FieldSemantics.LooksLikeLan(context))
                {
                    AddUse(EndpointPurpose.LanCounters, lanSide: true);
                }
                else
                {
                    AddUse(EndpointPurpose.OtherCounters, lanSide: false);
                }
            }

            if (FieldSemantics.HasAny(fields, FieldSemantics.SoftwareFields) || FieldSemantics.HasAny(fields, FieldSemantics.ModelFields) && FieldSemantics.HasAny(fields, FieldSemantics.HardwareFields))
            {
                AddUse(EndpointPurpose.DeviceInfo, lanSide: false);
            }

            if (FieldSemantics.HasAny(fields, FieldSemantics.RouterUptimeFields))
            {
                AddUse(EndpointPurpose.RouterUptime, lanSide: false);
            }

            if (!isClientList && FieldSemantics.HasAny(fields, FieldSemantics.WanStatusFields) && FieldSemantics.LooksLikeWan(context))
            {
                AddUse(EndpointPurpose.WanStatus, lanSide: false);
            }
        }
    }

    private static bool ExceedsUInt32(ZteInstance instance, string? field)
    {
        if (field is null)
        {
            return false;
        }

        var v = FieldSemantics.ParseLong(instance.Get(field));
        return v is > uint.MaxValue;
    }

    private static string? FindFirmware(DiscoveryResult result)
    {
        foreach (var doc in result.Documents.Values)
        {
            foreach (var (_, inst) in doc.AllInstances())
            {
                var sw = inst.Get(FieldSemantics.SoftwareFields);
                if (!string.IsNullOrWhiteSpace(sw))
                {
                    return sw;
                }
            }
        }

        return null;
    }
}
