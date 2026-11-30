using System.Net.Sockets;
using System.Text;

namespace ZteTrafficMonitor.RouterIntegration.Snmp;

public sealed class SnmpValue
{
    public string Oid { get; init; } = string.Empty;

    public byte Type { get; init; }

    public long? Integer { get; init; }

    public ulong? Unsigned { get; init; }

    public string? Text { get; init; }

    public bool IsMissing => Type is Ber.NoSuchObject or Ber.NoSuchInstance or Ber.EndOfMibView;

    public bool Is64Bit => Type == Ber.Counter64;
}

/// <summary>
/// Minimal read-only SNMP client: v2c GET/GETNEXT with the configured community, plus an SNMPv3
/// engine-discovery probe that only detects whether a v3 agent exists (no credentials are sent).
/// </summary>
public sealed class SnmpClient
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _community;
    private readonly TimeSpan _timeout;
    private int _requestId = Environment.TickCount & 0x3FFFFFFF;

    public SnmpClient(string host, int port, string community, TimeSpan timeout)
    {
        _host = host;
        _port = port;
        _community = community;
        _timeout = timeout;
    }

    public async Task<List<SnmpValue>?> GetAsync(IReadOnlyList<string> oids, CancellationToken ct) =>
        await RequestAsync(Ber.GetRequest, oids, ct).ConfigureAwait(false);

    public async Task<SnmpValue?> GetNextAsync(string oid, CancellationToken ct)
    {
        var r = await RequestAsync(Ber.GetNextRequest, new[] { oid }, ct).ConfigureAwait(false);
        return r is { Count: > 0 } ? r[0] : null;
    }

    /// <summary>Walks a subtree with GETNEXT (bounded).</summary>
    public async Task<List<SnmpValue>> WalkAsync(string rootOid, int max, CancellationToken ct)
    {
        var list = new List<SnmpValue>();
        var current = rootOid;
        var prefix = rootOid.TrimEnd('.') + ".";
        for (var i = 0; i < max; i++)
        {
            var next = await GetNextAsync(current, ct).ConfigureAwait(false);
            if (next is null || next.IsMissing || !next.Oid.StartsWith(prefix, StringComparison.Ordinal))
            {
                break;
            }

            list.Add(next);
            current = next.Oid;
        }

        return list;
    }

    private async Task<List<SnmpValue>?> RequestAsync(byte pduType, IReadOnlyList<string> oids, CancellationToken ct)
    {
        var requestId = Interlocked.Increment(ref _requestId);
        var varbinds = oids.Select(o => Ber.Constructed(Ber.Sequence, Ber.EncodeOid(o), Ber.EncodeNull())).ToArray();
        var pdu = Ber.Constructed(pduType, Ber.EncodeInteger(requestId), Ber.EncodeInteger(0), Ber.EncodeInteger(0), Ber.Constructed(Ber.Sequence, varbinds));
        var message = Ber.Constructed(Ber.Sequence, Ber.EncodeInteger(1), Ber.EncodeOctetString(_community), pdu);

        var response = await ExchangeAsync(_host, _port, message, _timeout, ct).ConfigureAwait(false);
        if (response is null)
        {
            return null;
        }

        try
        {
            var root = Ber.Decode(response);
            if (root.Children.Count < 3)
            {
                return null;
            }

            var responsePdu = root.Children[2];
            if (responsePdu.Tag != Ber.Response || responsePdu.Children.Count < 4)
            {
                return null;
            }

            if (Ber.DecodeSigned(responsePdu.Children[0].Value) != requestId)
            {
                return null;
            }

            var errorStatus = Ber.DecodeSigned(responsePdu.Children[1].Value);
            var result = new List<SnmpValue>();
            foreach (var vb in responsePdu.Children[3].Children)
            {
                if (vb.Children.Count < 2)
                {
                    continue;
                }

                var oid = Ber.DecodeOid(vb.Children[0].Value);
                var v = vb.Children[1];
                result.Add(errorStatus != 0 ? new SnmpValue { Oid = oid, Type = Ber.NoSuchObject } : ToValue(oid, v));
            }

            return result;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static SnmpValue ToValue(string oid, Ber.Node v) => v.Tag switch
    {
        Ber.Integer => new SnmpValue { Oid = oid, Type = v.Tag, Integer = Ber.DecodeSigned(v.Value) },
        Ber.Counter32 or Ber.Gauge32 or Ber.TimeTicks or Ber.Counter64 => new SnmpValue { Oid = oid, Type = v.Tag, Unsigned = Ber.DecodeUnsigned(v.Value) },
        Ber.OctetString => new SnmpValue { Oid = oid, Type = v.Tag, Text = Encoding.UTF8.GetString(v.Value).TrimEnd('\0') },
        Ber.ObjectIdentifier => new SnmpValue { Oid = oid, Type = v.Tag, Text = Ber.DecodeOid(v.Value) },
        Ber.IpAddress => new SnmpValue { Oid = oid, Type = v.Tag, Text = string.Join(".", v.Value.Select(b => b.ToString(System.Globalization.CultureInfo.InvariantCulture))) },
        _ => new SnmpValue { Oid = oid, Type = v.Tag },
    };

    private static async Task<byte[]?> ExchangeAsync(string host, int port, byte[] message, TimeSpan timeout, CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            udp.Connect(host, port);
            await udp.SendAsync(message, message.Length).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
            return result.Buffer;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sends an SNMPv3 discovery request (noAuthNoPriv, empty user). A v3 agent answers with a
    /// Report PDU that reveals its engine ID. No credentials are guessed or sent.
    /// </summary>
    public static async Task<(bool Present, string? EngineId)> ProbeV3Async(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        var msgId = Environment.TickCount & 0x3FFFFFFF;
        var empty = Array.Empty<byte>();
        var globalData = Ber.Constructed(Ber.Sequence, Ber.EncodeInteger(msgId), Ber.EncodeInteger(65507), Ber.EncodeOctetString(new byte[] { 0x04 }), Ber.EncodeInteger(3));
        var usm = Ber.Constructed(Ber.Sequence, Ber.EncodeOctetString(empty), Ber.EncodeInteger(0), Ber.EncodeInteger(0),
            Ber.EncodeOctetString(empty), Ber.EncodeOctetString(empty), Ber.EncodeOctetString(empty));
        var pdu = Ber.Constructed(Ber.GetRequest, Ber.EncodeInteger(msgId), Ber.EncodeInteger(0), Ber.EncodeInteger(0), Ber.Constructed(Ber.Sequence));
        var scoped = Ber.Constructed(Ber.Sequence, Ber.EncodeOctetString(empty), Ber.EncodeOctetString(empty), pdu);
        var message = Ber.Constructed(Ber.Sequence, Ber.EncodeInteger(3), globalData, Ber.EncodeOctetString(usm), scoped);

        var response = await ExchangeAsync(host, port, message, timeout, ct).ConfigureAwait(false);
        if (response is null)
        {
            return (false, null);
        }

        try
        {
            var root = Ber.Decode(response);
            if (root.Children.Count >= 3 && root.Children[0].Tag == Ber.Integer && Ber.DecodeSigned(root.Children[0].Value) == 3)
            {
                string? engine = null;
                var sec = root.Children[2];
                if (sec.Tag == Ber.OctetString && sec.Value.Length > 0)
                {
                    var usmNode = Ber.Decode(sec.Value);
                    if (usmNode.Children.Count > 0)
                    {
                        engine = Convert.ToHexString(usmNode.Children[0].Value);
                    }
                }

                return (true, engine);
            }

            return (true, null);
        }
        catch (FormatException)
        {
            return (true, null);
        }
    }
}
