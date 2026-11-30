using ZteTrafficMonitor.Core.Models;

namespace ZteTrafficMonitor.Core.Sources;

/// <summary>
/// A read-only source of router/network data (ZTE web interface, UPnP IGD, SNMP, this PC's
/// adapter, or the clearly-labelled simulator). Sources add what they can to the snapshot and
/// record problems in snapshot.Errors instead of throwing.
/// </summary>
public interface IDataSource : IAsyncDisposable
{
    string Name { get; }

    bool IsSimulation { get; }

    Task CollectAsync(RouterSnapshot snapshot, CancellationToken cancellationToken);

    /// <summary>Releases any router admin session (called on pause/shutdown).</summary>
    Task ReleaseAsync(CancellationToken cancellationToken);
}
