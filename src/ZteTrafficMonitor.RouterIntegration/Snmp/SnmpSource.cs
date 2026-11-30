using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Sources;

namespace ZteTrafficMonitor.RouterIntegration.Snmp;

/// <summary>IF-MIB WAN counters and sysUpTime over SNMP v2c (only when enabled by the user).</summary>
public sealed class SnmpSource : IDataSource
{
    public const string SysUpTime = "1.3.6.1.2.1.1.3.0";
    public const string SysDescr = "1.3.6.1.2.1.1.1.0";
    public const string IfDescr = "1.3.6.1.2.1.2.2.1.2";
    public const string IfInOctets = "1.3.6.1.2.1.2.2.1.10";
    public const string IfOutOctets = "1.3.6.1.2.1.2.2.1.16";
    public const string IfHcInOctets = "1.3.6.1.2.1.31.1.1.1.6";
    public const string IfHcOutOctets = "1.3.6.1.2.1.31.1.1.1.10";

    private readonly SnmpClient _client;
    private int? _wanIndex;
    private string? _wanName;
    private bool _use64;
    private DateTimeOffset _nextLookupUtc = DateTimeOffset.MinValue;

    public SnmpSource(string host, int port, string community, TimeSpan timeout)
    {
        _client = new SnmpClient(host, port, community, timeout);
    }

    public string Name => "SNMP v2c";

    public bool IsSimulation => false;

    public SnmpClient Client => _client;

    /// <summary>Chooses the most WAN-like interface (ppp &gt; ptm/nas/atm/dsl/wan).</summary>
    public static (int Index, string Name)? ChooseWan(IEnumerable<(int Index, string Name)> interfaces)
    {
        int Score(string n)
        {
            var s = n.ToLowerInvariant();
            if (s.StartsWith("ppp", StringComparison.Ordinal))
            {
                return 3;
            }

            if (s.StartsWith("ptm", StringComparison.Ordinal) || s.StartsWith("nas", StringComparison.Ordinal) || s.StartsWith("atm", StringComparison.Ordinal)
                || s.Contains("dsl", StringComparison.Ordinal) || s.Contains("wan", StringComparison.Ordinal))
            {
                return 2;
            }

            return 0;
        }

        var best = interfaces.Select(i => (i.Index, i.Name, Score: Score(i.Name))).Where(i => i.Score > 0).OrderByDescending(i => i.Score).ThenBy(i => i.Index).FirstOrDefault();
        return best.Score > 0 ? (best.Index, best.Name) : null;
    }

    public async Task<List<(int Index, string Name)>> ListInterfacesAsync(CancellationToken ct)
    {
        var list = new List<(int, string)>();
        foreach (var v in await _client.WalkAsync(IfDescr, 64, ct).ConfigureAwait(false))
        {
            var last = v.Oid.Substring(v.Oid.LastIndexOf('.') + 1);
            if (int.TryParse(last, out var idx))
            {
                list.Add((idx, v.Text ?? ("if" + idx)));
            }
        }

        return list;
    }

    public async Task CollectAsync(RouterSnapshot snapshot, CancellationToken ct)
    {
        if (_wanIndex is null)
        {
            if (DateTimeOffset.UtcNow < _nextLookupUtc)
            {
                return;
            }

            _nextLookupUtc = DateTimeOffset.UtcNow.AddMinutes(30);
            var interfaces = await ListInterfacesAsync(ct).ConfigureAwait(false);
            var wan = ChooseWan(interfaces);
            if (wan is null)
            {
                snapshot.Notes.Add(interfaces.Count == 0 ? "SNMP agent not responding." : "SNMP: no WAN-like interface found.");
                return;
            }

            _wanIndex = wan.Value.Index;
            _wanName = wan.Value.Name;
            var hc = await _client.GetAsync(new[] { IfHcInOctets + "." + _wanIndex }, ct).ConfigureAwait(false);
            _use64 = hc is { Count: > 0 } && !hc[0].IsMissing && hc[0].Unsigned is not null;
        }

        var inOid = (_use64 ? IfHcInOctets : IfInOctets) + "." + _wanIndex;
        var outOid = (_use64 ? IfHcOutOctets : IfOutOctets) + "." + _wanIndex;
        var values = await _client.GetAsync(new[] { SysUpTime, inOid, outOid }, ct).ConfigureAwait(false);
        if (values is null || values.Count < 3)
        {
            snapshot.Notes.Add("SNMP request got no answer.");
            return;
        }

        snapshot.RouterReachable = true;
        if (values[0].Unsigned is { } ticks && snapshot.RouterUptimeSeconds is null)
        {
            snapshot.RouterUptimeSeconds = (long)(ticks / 100UL);
            snapshot.RouterUptimeOrigin = "SNMP sysUpTime";
        }

        long? rx = values[1].Unsigned is { } a && a <= long.MaxValue ? (long)a : null;
        long? tx = values[2].Unsigned is { } b && b <= long.MaxValue ? (long)b : null;
        if (rx is not null || tx is not null)
        {
            snapshot.Counters.Add(new CounterReading("wan:snmp:" + _wanIndex, CounterKind.Wan, "WAN SNMP " + _wanName, rx, tx, _use64 ? 64 : 32, Origin: "SNMP"));
        }
    }

    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
