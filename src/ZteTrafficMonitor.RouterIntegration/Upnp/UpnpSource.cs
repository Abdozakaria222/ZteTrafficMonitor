using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Sources;

namespace ZteTrafficMonitor.RouterIntegration.Upnp;

/// <summary>WAN byte counters and WAN connection status from UPnP IGD (no login required).</summary>
public sealed class UpnpSource : IDataSource
{
    public const string CachedLocationKey = "router.upnp.location";
    public const string SourceKey = "wan:upnp";

    private readonly string _routerHost;
    private readonly Func<string?> _loadCachedLocation;
    private readonly Action<string>? _saveLocation;
    private readonly UpnpIgdClient _client;
    private UpnpGateway? _gateway;
    private DateTimeOffset _nextDiscoveryUtc = DateTimeOffset.MinValue;

    public UpnpSource(string routerHost, TimeSpan timeout, Func<string?> loadCachedLocation, Action<string>? saveLocation)
    {
        _routerHost = routerHost;
        _loadCachedLocation = loadCachedLocation;
        _saveLocation = saveLocation;
        _client = new UpnpIgdClient(timeout);
    }

    public string Name => "UPnP IGD";

    public bool IsSimulation => false;

    public async Task CollectAsync(RouterSnapshot snapshot, CancellationToken ct)
    {
        try
        {
            if (_gateway?.CommonInterfaceConfig is null)
            {
                if (DateTimeOffset.UtcNow < _nextDiscoveryUtc)
                {
                    return;
                }

                _gateway = await LocateAsync(ct).ConfigureAwait(false);
                if (_gateway?.CommonInterfaceConfig is null)
                {
                    _nextDiscoveryUtc = DateTimeOffset.UtcNow.AddMinutes(30);
                    snapshot.Notes.Add("UPnP IGD not available (UPnP disabled on the router or blocked by the firewall).");
                    return;
                }
            }

            var (rx, tx) = await _client.GetTotalBytesAsync(_gateway.CommonInterfaceConfig!, ct).ConfigureAwait(false);
            if (rx is not null || tx is not null)
            {
                snapshot.RouterReachable = true;
                long? wanUptime = null;
                if (_gateway.Connection is not null)
                {
                    var (status, uptime, _) = await _client.GetStatusInfoAsync(_gateway.Connection, ct).ConfigureAwait(false);
                    wanUptime = uptime;
                    if (snapshot.Wan is null && status is not null)
                    {
                        snapshot.Wan = new WanStatus(
                            string.Equals(status, "Connected", StringComparison.OrdinalIgnoreCase),
                            "UPnP " + (_gateway.Connection.ServiceType.Contains("PPP", StringComparison.OrdinalIgnoreCase) ? "PPP" : "IP"),
                            null,
                            uptime,
                            status);
                    }
                }

                // 32-bit counters: the accounting engine handles wrap-around and detects saturation.
                snapshot.Counters.Add(new CounterReading(SourceKey, CounterKind.Wan, "WAN (UPnP IGD)", rx, tx, 32, SessionSeconds: wanUptime, Origin: "UPnP"));
            }
        }
        catch (HttpRequestException ex)
        {
            snapshot.Notes.Add("UPnP request failed: " + ex.Message);
            _gateway = null;
            _nextDiscoveryUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            snapshot.Notes.Add("UPnP request timed out.");
            _gateway = null;
            _nextDiscoveryUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        }
    }

    public async Task<UpnpGateway?> LocateAsync(CancellationToken ct)
    {
        var cached = _loadCachedLocation();
        if (!string.IsNullOrWhiteSpace(cached) && Uri.TryCreate(cached, UriKind.Absolute, out var cachedUri))
        {
            try
            {
                var gw = await _client.DescribeAsync(cachedUri, ct).ConfigureAwait(false);
                if (gw?.CommonInterfaceConfig is not null)
                {
                    return gw;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        var locations = await UpnpIgdClient.DiscoverLocationsAsync(_routerHost, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        foreach (var loc in locations)
        {
            try
            {
                var gw = await _client.DescribeAsync(loc, ct).ConfigureAwait(false);
                if (gw?.CommonInterfaceConfig is not null)
                {
                    _saveLocation?.Invoke(loc.ToString());
                    return gw;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        return null;
    }

    public UpnpIgdClient Client => _client;

    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
