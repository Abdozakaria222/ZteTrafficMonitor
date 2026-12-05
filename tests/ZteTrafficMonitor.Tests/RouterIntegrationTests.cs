using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.RouterIntegration.Snmp;
using ZteTrafficMonitor.RouterIntegration.Zte;

namespace ZteTrafficMonitor.Tests;

/// <summary>
/// Parser and classification tests use response SHAPES published for related ZTE firmwares.
/// They prove the parsing logic; they do not claim that the H188A V6.0 returns these exact pages
/// (that is what the compatibility diagnostic verifies on the real router).
/// </summary>
public class ZteResponseParserTests
{
    private const string DeviceListXml = """
        <ajax_response_xml_root>
        <IF_ERRORSTR>SUCC</IF_ERRORSTR><IF_ERRORPARAM>SUCC</IF_ERRORPARAM><IF_ERRORTYPE>SUCC</IF_ERRORTYPE>
        <OBJ_ACCESSDEV_ID>
        <Instance>
        <ParaName>_InstID</ParaName><ParaValue>DEV.HOST.HOST1</ParaValue>
        <ParaName>MACAddress</ParaName><ParaValue>aa:bb:cc:00:11:22</ParaValue>
        <ParaName>IPAddress</ParaName><ParaValue>192.168.1.5</ParaValue>
        <ParaName>HostName</ParaName><ParaValue>android-phone</ParaValue>
        <ParaName>AliasName</ParaName><ParaValue>SSID5</ParaValue>
        </Instance>
        <Instance>
        <ParaName>_InstID</ParaName><ParaValue>DEV.HOST.HOST2</ParaValue>
        <ParaName>MACAddress</ParaName><ParaValue>aa:bb:cc:00:11:33</ParaValue>
        <ParaName>IPAddress</ParaName><ParaValue>192.168.1.6</ParaValue>
        <ParaName>HostName</ParaName><ParaValue>desktop &amp; tv</ParaValue>
        <ParaName>AliasName</ParaName><ParaValue>LAN1</ParaValue>
        </Instance>
        </OBJ_ACCESSDEV_ID>
        </ajax_response_xml_root>
        """;

    private const string WanCountersXml = """
        <ajax_response_xml_root>
        <IF_ERRORSTR>SUCC</IF_ERRORSTR>
        <OBJ_ETH_SFP_ID>
        <Instance>
        <ParaName>_InstID</ParaName><ParaValue>IGD.WD1.ETH1</ParaValue>
        <ParaName>Status</ParaName><ParaValue>Up</ParaValue>
        <ParaName>BytesReceived</ParaName><ParaValue>283600710469</ParaValue>
        <ParaName>BytesSent</ParaName><ParaValue>70968425329</ParaValue>
        </Instance>
        </OBJ_ETH_SFP_ID>
        </ajax_response_xml_root>
        """;

    [Fact]
    public void ParsesParaNameParaValueXml()
    {
        var doc = ZteResponseParser.Parse(DeviceListXml);
        Assert.Equal("xml", doc.Format);
        Assert.False(doc.IsError);
        var list = doc.Objects["OBJ_ACCESSDEV_ID"];
        Assert.Equal(2, list.Count);
        Assert.Equal("aa:bb:cc:00:11:22", list[0]["MACAddress"]);
        Assert.Equal("desktop & tv", list[1].Get("HostName"));
    }

    [Fact]
    public void RecognisesTheLoginForm()
    {
        const string page = "<html><input type=\"text\" id=\"Frm_Username\" name=\"Frm_Username\"/>"
                            + "<input type=\"password\" id=\"Frm_Password\" name=\"Frm_Password\"/>"
                            + "<script>var loadAllowAddr = \"/?_type=loginData&_tag=login_token\";</script></html>";
        Assert.True(ZteResponseParser.Parse(page).LooksLikeLoginPage);
        Assert.True(ZteResponseParser.Parse(page).IsSessionTimeout);
    }

    [Fact]
    public void TokenLoginPageWithoutFieldIdsIsALoginPage()
    {
        const string page = "<html><input type='password' name='pw'><script>$.get('/?_type=loginData&_tag=login_token');</script></html>";
        Assert.True(ZteResponseParser.Parse(page).LooksLikeLoginPage);
    }

    [Fact]
    public void ConsolePagesAfterLoginAreNotTheLoginPage()
    {
        // Shapes seen on the H188A V6 console after a successful login: password inputs (e.g. Wi-Fi
        // key fields), session-timeout handling and logout code, but no login form.
        const string console = "<html><script>var _sessionTmpToken = \"\\x31\";"
                               + "function LogOff(){ $.post(\"/?_type=loginData&_tag=logout_entry\", {IF_LogOff:1}); }"
                               + "if (x == \"SessionTimeout\") { top.location.href = top.location.href; }"
                               + "$.get(\"/?_type=menuData&_tag=devmgr_statusmgr_lua.lua\");</script>"
                               + "<input type=\"password\" id=\"Frm_KeyPassphrase\"/></html>";
        var doc = ZteResponseParser.Parse(console);
        Assert.False(doc.LooksLikeLoginPage);
        Assert.False(doc.IsSessionTimeout);
    }

    [Fact]
    public void DetectsSessionTimeout()
    {
        var doc = ZteResponseParser.Parse("<ajax_response_xml_root><IF_ERRORSTR>SessionTimeout</IF_ERRORSTR></ajax_response_xml_root>");
        Assert.True(doc.IsSessionTimeout);
    }

    [Fact]
    public void ReadsLoginTokenFromRootText()
    {
        var doc = ZteResponseParser.Parse("<ajax_response_xml_root>12345678</ajax_response_xml_root>");
        Assert.Equal("12345678", doc.RootText);
    }

    [Fact]
    public void FallsBackToRegexForMalformedXml()
    {
        var broken = "<ajax_response_xml_root><OBJ_X_ID><Instance><ParaName>Name</ParaName><ParaValue>a & b</ParaValue></Instance></OBJ_X_ID></ajax_response_xml_root>";
        var doc = ZteResponseParser.Parse(broken);
        Assert.Equal("a & b", doc.Objects["OBJ_X_ID"][0]["Name"]);
    }

    [Fact]
    public void FlattensJson()
    {
        var doc = ZteResponseParser.Parse("{\"total\":2,\"clients\":[{\"mac\":\"aa:bb:cc:00:11:22\",\"rx_bytes\":100},{\"mac\":\"aa:bb:cc:00:11:33\",\"rx_bytes\":200}]}");
        Assert.Equal("json", doc.Format);
        Assert.Equal(2, doc.Objects["clients"].Count);
        Assert.Equal("200", doc.Objects["clients"][1]["rx_bytes"]);
    }

    [Fact]
    public void DecodesJavaScriptHexEscapes() =>
        Assert.Equal("A1b", ZteResponseParser.DecodeJsHexEscapes("\\x41\\x31b"));

    [Fact]
    public void LoginHashIsSha256OfPasswordPlusToken()
    {
        // sha256("abc") - verifies the hex encoding used for the router's login hash.
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", ZteSession.Sha256Hex("a" + "bc"));
    }

    // Shapes returned by the H188A V6 (field names from the diagnostic; values invented).
    private const string LanPortsXml = """
        <ajax_response_xml_root>
        <IF_ERRORSTR>SUCC</IF_ERRORSTR>
        <OBJ_ETH_ID>
        <Instance>
        <ParaName>_InstID</ParaName><ParaValue>DEV.ETH.IF1</ParaValue>
        <ParaName>AliasName</ParaName><ParaValue>LAN1</ParaValue>
        <ParaName>MACAddress</ParaName><ParaValue>34:5a:12:00:00:01</ParaValue>
        <ParaName>Status</ParaName><ParaValue>Up</ParaValue>
        <ParaName>LinkSpeed</ParaName><ParaValue>1000</ParaValue>
        <ParaName>LinkDuplex</ParaName><ParaValue>Full</ParaValue>
        <ParaName>BytesReceived</ParaName><ParaValue>123456</ParaValue>
        <ParaName>BytesSent</ParaName><ParaValue>654321</ParaValue>
        </Instance>
        </OBJ_ETH_ID>
        </ajax_response_xml_root>
        """;

    [Fact]
    public void PortTablesWithOnlyAPortMacAreCountersNotDevices()
    {
        var profile = new ZteProfile();
        var doc = ZteResponseParser.Parse(LanPortsXml);
        ZteDiscovery.Classify(new EndpointInventoryItem(), doc, "menuData", "eth_lanstatus_lua.lua", "localNetStatus", profile);
        Assert.DoesNotContain(profile.Endpoints, e => e.Purpose == EndpointPurpose.Devices);
        Assert.Contains(profile.Endpoints, e => e.Purpose == EndpointPurpose.LanCounters);

        var wanProfile = new ZteProfile();
        ZteDiscovery.Classify(new EndpointInventoryItem(), doc, "menuData", "eth_interface_status_lua.lua", "ethWanStatus", wanProfile);
        Assert.DoesNotContain(wanProfile.Endpoints, e => e.Purpose == EndpointPurpose.Devices);
        var wan = Assert.Single(wanProfile.Endpoints, e => e.Purpose == EndpointPurpose.WanCounters);
        Assert.False(wan.LanSide);
    }

    [Theory]
    [InlineData("wan_internet_lua.lua&TypeUplink=1&pageType=1", "dslWanStatus", "DSL")]
    [InlineData("wan_internet_lua.lua&TypeUplink=2&pageType=1", "ethWanStatus", "Ethernet")]
    [InlineData("wwan_mobile_status_lua.lua", "wan3gStatus", "Mobile")]
    [InlineData("devmgr_statusmgr_lua.lua", "statusMgr", null)]
    public void WanStatusPagesNameTheirUplink(string tag, string view, string? expected) =>
        Assert.Equal(expected, ZteWebSource.UplinkOf(tag, view));

    [Fact]
    public void TheSameDeviceListedOnTwoPagesIsOneDevice()
    {
        var list = new List<ZteTrafficMonitor.Core.Models.DeviceObservation>();
        ZteWebSource.AddOrMerge(list, new ZteTrafficMonitor.Core.Models.DeviceObservation("aa:bb:cc:00:11:22", null, Array.Empty<string>(), "phone", ConnectionType.Wifi, null, true));
        ZteWebSource.AddOrMerge(list, new ZteTrafficMonitor.Core.Models.DeviceObservation("aa:bb:cc:00:11:22", "192.168.1.5", new[] { "fe80::1" }, null, ConnectionType.Wifi5, "SSID5", true));
        var d = Assert.Single(list);
        Assert.Equal("192.168.1.5", d.IPv4);
        Assert.Equal("phone", d.HostName);
        Assert.Equal(ConnectionType.Wifi5, d.Connection);
        Assert.Single(d.IPv6);
    }

    [Fact]
    public void ClassifiesWanCountersAndDevices()
    {
        var profile = new ZteProfile();
        ZteDiscovery.Classify(new EndpointInventoryItem(), ZteResponseParser.Parse(WanCountersXml), "menuData", "eth_sfp_interface_status_lua.lua", "ethSfpWanStatus", profile);
        var wan = Assert.Single(profile.Endpoints, e => e.Purpose == EndpointPurpose.WanCounters);
        Assert.Equal("BytesReceived", wan.RxField);
        Assert.Equal("BytesSent", wan.TxField);
        Assert.False(wan.LanSide);
        Assert.Equal(64, wan.CounterBits);

        ZteDiscovery.Classify(new EndpointInventoryItem(), ZteResponseParser.Parse(DeviceListXml), "menuData", "accessdev_landevs_lua.lua", "localNetStatus", profile);
        Assert.Contains(profile.Endpoints, e => e.Purpose == EndpointPurpose.Devices && e.LanSide);
    }

    [Fact]
    public void DirectionMappingFollowsTheInterfaceSide()
    {
        var inst = new ZteInstance { ["BytesReceived"] = "1000", ["BytesSent"] = "5000" };
        var wan = new ZteEndpointUse { RxField = "BytesReceived", TxField = "BytesSent", LanSide = false };
        var lan = new ZteEndpointUse { RxField = "BytesReceived", TxField = "BytesSent", LanSide = true };
        var inverted = new ZteEndpointUse { RxField = "BytesReceived", TxField = "BytesSent", LanSide = true, InvertDirection = true };

        var w = ZteWebSource.ReadDirection(wan, inst);
        Assert.Equal(1000L, w.Down);
        Assert.Equal(5000L, w.Up);

        // LAN side: what the router SENT to the device is the device's download.
        var l = ZteWebSource.ReadDirection(lan, inst);
        Assert.Equal(5000L, l.Down);
        Assert.Equal(1000L, l.Up);
        var i = ZteWebSource.ReadDirection(inverted, inst);
        Assert.Equal(1000L, i.Down);
    }

    [Fact]
    public void RoundedCountersAreNotUsedForAccounting()
    {
        var inst = new ZteInstance { ["BytesReceived"] = "1.2 GB", ["BytesSent"] = "300 MB" };
        var use = new ZteEndpointUse { RxField = "BytesReceived", TxField = "BytesSent", CountersAreRounded = true };
        var (down, up) = ZteWebSource.ReadDirection(use, inst);
        Assert.Null(down);
        Assert.Null(up);
    }

    [Fact]
    public void ExtractsDataTagsIncludingUplinkVariants()
    {
        var tags = ZteDiscovery.ExtractClassicDataTags("load('?_type=menuData&_tag=wan_internetstatus_lua.lua&TypeUplink=' + t); x('devmgr_statusmgr_lua.lua')").ToList();
        Assert.Contains("devmgr_statusmgr_lua.lua", tags);
        Assert.Contains("wan_internetstatus_lua.lua&TypeUplink=1&pageType=1", tags);
        Assert.Contains("wan_internetstatus_lua.lua&TypeUplink=2&pageType=1", tags);
    }

    [Fact]
    public void LoginTraceDescriptionsNeverContainTokenValues()
    {
        var text = ZteSession.Describe(200, "{\"sess_token\":\"SECRET123456\",\"loginErrMsg\":\"\",\"lockingTime\":0}");
        Assert.DoesNotContain("SECRET123456", text);
        Assert.Contains("sess_token", text);
        Assert.Contains("lockingTime='0'", text);
        Assert.Contains("loginErrMsg=''", text);
    }

    [Fact]
    public void PageMarkersRecogniseTheLoginForm()
    {
        var markers = ZteSession.PageMarkers("<input type=\"password\" id=\"Frm_Password\"><script>var _sessionTmpToken = \"\\x31\\x32\";</script>");
        Assert.Contains("Frm_Password", markers);
        Assert.Contains("password-input", markers);
        Assert.Contains("_sessionTmpToken", markers);
        Assert.DoesNotContain("logout_entry", markers);
    }

    [Theory]
    [InlineData("<script>var _sessionTmpToken = \"\\x31\\x32\\x33\";</script>", "123")]
    [InlineData("<script>var g_sessionTmpToken = '8419555';</script>", "8419555")]
    [InlineData("<input type=\"hidden\" name=\"_sessionTOKEN\" id=\"_sessionTOKEN\" value=\"841955577\"/>", "841955577")]
    [InlineData("<input value='77' type='hidden' id='_sessionTOKEN' name='_sessionTOKEN'>", "77")]
    [InlineData("<input type=\"hidden\" name=\"_vueSessionTOKEN\" value=\"99\"/>", null)]
    [InlineData("<html>no token</html>", null)]
    public void LandingPageSessionTokenIsFoundInAllKnownForms(string html, string? expected) =>
        Assert.Equal(expected, ZteSession.ExtractTmpToken(html));

    [Fact]
    public void HttpNoteShowsCookieNamesAndRedirectsButNoValues()
    {
        var requested = new Uri("http://192.168.1.1/?_type=loginData&_tag=login_entry");
        using var followed = new HttpRequestMessage(HttpMethod.Get, "http://192.168.1.1/start.ghtml?token=SECRETQUERY");
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { RequestMessage = followed };
        response.Headers.TryAddWithoutValidation("Set-Cookie", "SID=SECRETVALUE123; path=/; HttpOnly");
        response.Headers.TryAddWithoutValidation("Set-Cookie", "_TESTCOOKIESUPPORT=1; PATH=/");

        var note = ZteSession.HttpNote(requested, response);

        Assert.DoesNotContain("SECRETVALUE123", note);
        Assert.DoesNotContain("SECRETQUERY", note);
        Assert.Contains("SID(14 chars; path,httponly)", note);
        Assert.Contains("_TESTCOOKIESUPPORT(1 chars; path)", note);
        Assert.Contains("redirected to http://192.168.1.1/start.ghtml", note);
    }

    [Theory]
    [InlineData("https://192.168.1.1/", "192.168.1.1", "http://192.168.1.1", "https://192.168.1.1")]
    [InlineData("https://192.168.1.1:8443/", "192.168.1.1", "http://192.168.1.1", "https://192.168.1.1:8443")]
    [InlineData("https://192.168.1.1/", "192.168.1.1", "https://192.168.1.1", null)]
    [InlineData("http://192.168.1.1/", "192.168.1.1", "https://192.168.1.1", null)]
    [InlineData("https://example.com/", "192.168.1.1", "http://192.168.1.1", null)]
    public void SessionFollowsTheRoutersRedirectToHttpsOnlyForTheSameHost(string final, string host, string baseUrl, string? expected) =>
        Assert.Equal(expected, ZteSession.RedirectedBase(new Uri(final), host, baseUrl));

    [Fact]
    public void HttpNoteIsEmptyWithoutCookiesOrRedirects()
    {
        var requested = new Uri("http://192.168.1.1/?_type=menuView&_tag=statusMgr");
        using var same = new HttpRequestMessage(HttpMethod.Get, requested);
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { RequestMessage = same };
        Assert.Equal(string.Empty, ZteSession.HttpNote(requested, response));
    }

    [Theory]
    [InlineData("reboot_lua.lua")]
    [InlineData("wizard_tedataNotLogin")]
    [InlineData("wlan_password_lua.lua")]
    [InlineData("factoryreset")]
    [InlineData("upgrade_firmware")]
    public void UnsafeEndpointsAreNeverRequested(string name) => Assert.True(ZteDiscovery.IsUnsafe(name));

    [Theory]
    [InlineData("devmgr_statusmgr_lua.lua")]
    [InlineData("accessdev_landevs_lua.lua")]
    [InlineData("vue_client_data")]
    public void StatusEndpointsAreAllowed(string name) => Assert.False(ZteDiscovery.IsUnsafe(name));

    [Fact]
    public void ViewsTheConsoleLinksToComeBeforeGuessedOnes()
    {
        const string html = "<a menupage=\"ethWanStatus\"></a><script>var x = \"wlanBasicInfo\";"
                            + " $.get('?_type=menuView&_tag=statusMgr&Menu3Location=0');</script>";
        Assert.Equal(new[] { "statusMgr", "ethWanStatus" }, ZteDiscovery.ExtractLinkedViews(new[] { html }));
        Assert.Equal(new[] { "statusMgr", "ethWanStatus", "wlanBasicInfo" }, ZteDiscovery.ExtractViews(new[] { html }));
    }
}

public class FieldSemanticsTests
{
    [Theory]
    [InlineData("3600", 3600L)]
    [InlineData("1 days 02:03:04", 93784L)]
    [InlineData("02:03:04", 7384L)]
    [InlineData("1d 2h 3m 4s", 93784L)]
    [InlineData("3 hours 2 min", 10920L)]
    public void ParsesDurations(string text, long seconds) => Assert.Equal(seconds, FieldSemantics.ParseDurationSeconds(text));

    [Theory]
    [InlineData("1", true)]
    [InlineData("Up", true)]
    [InlineData("Connected", true)]
    [InlineData("0", false)]
    [InlineData("Disconnected", false)]
    public void ParsesOnline(string text, bool expected) => Assert.Equal(expected, FieldSemantics.ParseOnline(text));

    [Fact]
    public void GuessesConnectionType()
    {
        Assert.Equal(ConnectionType.Ethernet, FieldSemantics.GuessConnection("OBJ_ACCESSDEV_ID", new ZteInstance { ["AliasName"] = "LAN2" }));
        Assert.Equal(ConnectionType.Wifi5, FieldSemantics.GuessConnection("OBJ_WLAN_AD_ID", new ZteInstance { ["Band"] = "5GHz" }));
    }
}

public class SnmpTests
{
    [Fact]
    public void ChoosesPppAsWanInterface()
    {
        var wan = SnmpSource.ChooseWan(new[] { (1, "lo"), (2, "eth0"), (5, "ptm0"), (9, "ppp0") });
        Assert.NotNull(wan);
        Assert.Equal(9, wan.Value.Index);
    }

    [Fact]
    public void NoWanWhenOnlyLanInterfaces() => Assert.Null(SnmpSource.ChooseWan(new[] { (1, "lo"), (2, "br0") }));
}
