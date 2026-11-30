using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace ZteTrafficMonitor.RouterIntegration.Upnp;

public sealed class UpnpService
{
    public string ServiceType { get; init; } = string.Empty;

    public Uri ControlUrl { get; init; } = new("http://invalid/");
}

public sealed class UpnpGateway
{
    public Uri Location { get; init; } = new("http://invalid/");

    public string? FriendlyName { get; init; }

    public string? ModelName { get; init; }

    public string? Manufacturer { get; init; }

    public UpnpService? CommonInterfaceConfig { get; init; }

    public UpnpService? Connection { get; init; }
}

/// <summary>
/// Standard UPnP Internet Gateway Device client (unauthenticated LAN protocol designed for this
/// purpose; read-only "Get" actions only). WANCommonInterfaceConfig byte counters are 32-bit, so
/// wrap-around is handled by the accounting engine; some firmwares freeze them at 4294967295,
/// which the diagnostic detects.
/// </summary>
public sealed class UpnpIgdClient : IDisposable
{
    private const string WanCommon = "urn:schemas-upnp-org:service:WANCommonInterfaceConfig:1";
    private readonly HttpClient _http;

    public UpnpIgdClient(TimeSpan timeout)
    {
        _http = new HttpClient { Timeout = timeout, MaxResponseContentBufferSize = 2 * 1024 * 1024 };
    }

    /// <summary>SSDP discovery. Returns description URLs announced by gateways, preferring the router address.</summary>
    public static async Task<List<Uri>> DiscoverLocationsAsync(string? preferredHost, TimeSpan wait, CancellationToken ct)
    {
        var found = new List<Uri>();
        var targets = new[]
        {
            "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
            "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
            "urn:schemas-upnp-org:service:WANCommonInterfaceConfig:1",
        };

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        var multicast = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        foreach (var st in targets)
        {
            var msg = "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: " + st + "\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(msg);
            await udp.SendAsync(bytes, bytes.Length, multicast).ConfigureAwait(false);
        }

        var deadline = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(remaining);
            try
            {
                var result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                var text = Encoding.ASCII.GetString(result.Buffer);
                foreach (var line in text.Split("\r\n"))
                {
                    if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase)
                        && Uri.TryCreate(line.Substring(9).Trim(), UriKind.Absolute, out var uri)
                        && !found.Contains(uri))
                    {
                        found.Add(uri);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
        }

        if (!string.IsNullOrEmpty(preferredHost))
        {
            found = found.OrderByDescending(u => string.Equals(u.Host, preferredHost, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return found;
    }

    public async Task<UpnpGateway?> DescribeAsync(Uri location, CancellationToken ct)
    {
        var xml = await _http.GetStringAsync(location, ct).ConfigureAwait(false);
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (XmlException)
        {
            return null;
        }

        var urlBaseText = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "URLBase")?.Value?.Trim();
        var baseUri = !string.IsNullOrEmpty(urlBaseText) && Uri.TryCreate(urlBaseText, UriKind.Absolute, out var ub) ? ub : location;

        UpnpService? common = null;
        UpnpService? connection = null;
        foreach (var svc in doc.Descendants().Where(e => e.Name.LocalName == "service"))
        {
            var type = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value?.Trim() ?? string.Empty;
            var control = svc.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value?.Trim();
            if (string.IsNullOrEmpty(control) || !Uri.TryCreate(baseUri, control, out var controlUri))
            {
                continue;
            }

            if (type.StartsWith("urn:schemas-upnp-org:service:WANCommonInterfaceConfig", StringComparison.OrdinalIgnoreCase) && common is null)
            {
                common = new UpnpService { ServiceType = type, ControlUrl = controlUri };
            }
            else if ((type.StartsWith("urn:schemas-upnp-org:service:WANPPPConnection", StringComparison.OrdinalIgnoreCase)
                      || type.StartsWith("urn:schemas-upnp-org:service:WANIPConnection", StringComparison.OrdinalIgnoreCase)) && connection is null)
            {
                connection = new UpnpService { ServiceType = type, ControlUrl = controlUri };
            }
        }

        string? First(string local) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == local)?.Value?.Trim();

        return new UpnpGateway
        {
            Location = location,
            FriendlyName = First("friendlyName"),
            ModelName = First("modelName"),
            Manufacturer = First("manufacturer"),
            CommonInterfaceConfig = common,
            Connection = connection,
        };
    }

    public async Task<Dictionary<string, string>> InvokeAsync(UpnpService service, string action, CancellationToken ct)
    {
        var body = "<?xml version=\"1.0\"?>"
                   + "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">"
                   + "<s:Body><u:" + action + " xmlns:u=\"" + service.ServiceType + "\"/></s:Body></s:Envelope>";
        using var request = new HttpRequestMessage(HttpMethod.Post, service.ControlUrl);
        request.Content = new StringContent(body, Encoding.UTF8, "text/xml");
        request.Headers.TryAddWithoutValidation("SOAPAction", "\"" + service.ServiceType + "#" + action + "\"");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!response.IsSuccessStatusCode)
        {
            result["_httpStatus"] = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
            return result;
        }

        try
        {
            var doc = XDocument.Parse(text);
            foreach (var el in doc.Descendants().Where(e => e.Name.LocalName.StartsWith("New", StringComparison.Ordinal) && !e.HasElements))
            {
                result[el.Name.LocalName] = el.Value.Trim();
            }
        }
        catch (XmlException)
        {
            result["_parseError"] = "invalid SOAP response";
        }

        return result;
    }

    public async Task<(long? Received, long? Sent)> GetTotalBytesAsync(UpnpService common, CancellationToken ct)
    {
        var rx = await InvokeAsync(common, "GetTotalBytesReceived", ct).ConfigureAwait(false);
        var tx = await InvokeAsync(common, "GetTotalBytesSent", ct).ConfigureAwait(false);
        return (ParseLong(rx, "NewTotalBytesReceived"), ParseLong(tx, "NewTotalBytesSent"));
    }

    public async Task<(string? Status, long? UptimeSeconds, string? LastError)> GetStatusInfoAsync(UpnpService connection, CancellationToken ct)
    {
        var r = await InvokeAsync(connection, "GetStatusInfo", ct).ConfigureAwait(false);
        r.TryGetValue("NewConnectionStatus", out var status);
        r.TryGetValue("NewLastConnectionError", out var err);
        return (status, ParseLong(r, "NewUptime"), err);
    }

    public async Task<(long? DownMaxBitRate, long? UpMaxBitRate, string? LinkStatus)> GetLinkPropertiesAsync(UpnpService common, CancellationToken ct)
    {
        var r = await InvokeAsync(common, "GetCommonLinkProperties", ct).ConfigureAwait(false);
        r.TryGetValue("NewPhysicalLinkStatus", out var link);
        return (ParseLong(r, "NewLayer1DownstreamMaxBitRate"), ParseLong(r, "NewLayer1UpstreamMaxBitRate"), link);
    }

    private static long? ParseLong(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var v) && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;

    public void Dispose() => _http.Dispose();
}
