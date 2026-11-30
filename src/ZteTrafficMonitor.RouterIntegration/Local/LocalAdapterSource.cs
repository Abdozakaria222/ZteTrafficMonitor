using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Sources;

namespace ZteTrafficMonitor.RouterIntegration.Local;

/// <summary>
/// Exact byte counters of THIS Windows PC's network adapter(s) that use the router as gateway.
/// These are real measurements for this one device (they include its local LAN traffic too),
/// and are also used by the diagnostic to validate the router's counter direction.
/// </summary>
public sealed class LocalAdapterSource : IDataSource
{
    private readonly string _routerHost;

    public LocalAdapterSource(string routerHost)
    {
        _routerHost = routerHost;
    }

    public string Name => "This PC adapter";

    public bool IsSimulation => false;

    public sealed record AdapterInfo(
        string Id,
        string Name,
        string Mac,
        long BytesReceived,
        long BytesSent,
        bool UsesRouterAsGateway,
        string? IPv4 = null,
        ConnectionType Connection = ConnectionType.Unknown);

    public static List<AdapterInfo> GetAdapters(string? routerHost)
    {
        var list = new List<AdapterInfo>();
        IPAddress? router = null;
        if (!string.IsNullOrWhiteSpace(routerHost))
        {
            IPAddress.TryParse(routerHost, out router);
        }

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var mac = MacAddress.Normalize(nic.GetPhysicalAddress().ToString());
                if (mac is null)
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                var usesRouter = router is not null && props.GatewayAddresses.Any(g => g.Address.Equals(router));
                if (!usesRouter && router is not null)
                {
                    // Also accept adapters on the router's /24 subnet (gateway may be listed as IPv6 only).
                    var routerBytes = router.GetAddressBytes();
                    usesRouter = props.UnicastAddresses.Any(u =>
                        u.Address.AddressFamily == AddressFamily.InterNetwork
                        && u.Address.GetAddressBytes().Take(3).SequenceEqual(routerBytes.Take(3)));
                }

                var stats = nic.GetIPStatistics();
                var ipv4 = props.UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(u => u.Address.ToString())
                    .FirstOrDefault();
                var connection = nic.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Wireless80211 => ConnectionType.Wifi,
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
                        or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit => ConnectionType.Ethernet,
                    _ => ConnectionType.Unknown,
                };
                list.Add(new AdapterInfo(nic.Id, nic.Name, mac, stats.BytesReceived, stats.BytesSent, usesRouter, ipv4, connection));
            }
            catch (NetworkInformationException)
            {
            }
            catch (PlatformNotSupportedException)
            {
            }
        }

        return list;
    }

    public static IReadOnlyCollection<string> GetLocalMacs() =>
        GetAdapters(null).Select(a => a.Mac).ToHashSet(StringComparer.Ordinal);

    public Task CollectAsync(RouterSnapshot snapshot, CancellationToken cancellationToken)
    {
        var bootSeconds = Environment.TickCount64 / 1000;
        foreach (var a in GetAdapters(_routerHost).Where(a => a.UsesRouterAsGateway))
        {
            // Windows resets adapter counters at boot (and when an adapter is disabled); the PC uptime
            // lets the accounting engine recognise that reset.
            snapshot.Counters.Add(new CounterReading(
                "local:" + a.Mac,
                CounterKind.LocalAdapter,
                "This PC (" + a.Name + ")",
                a.BytesReceived,
                a.BytesSent,
                64,
                SessionSeconds: bootSeconds,
                DeviceMac: a.Mac,
                Origin: "Windows adapter statistics"));
            snapshot.ThisPc.Add(new DeviceObservation(
                a.Mac, a.IPv4, Array.Empty<string>(), Environment.MachineName, a.Connection, a.Name, true, Origin: "this PC"));
        }

        return Task.CompletedTask;
    }

    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
