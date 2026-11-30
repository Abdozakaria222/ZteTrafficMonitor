namespace ZteTrafficMonitor.Core;

/// <summary>
/// How trustworthy a traffic figure is. Never mix these categories without labelling them.
/// </summary>
public enum DataQuality
{
    /// <summary>Delta of a cumulative router counter between two normal, consecutive samples.</summary>
    Measured = 0,

    /// <summary>
    /// Delta of a cumulative counter that spans a monitoring gap (PC off, service stopped, router
    /// unreachable) or the period after a counter reset. The total is exact; only its distribution
    /// over hours/days inside the gap is apportioned by time.
    /// </summary>
    Recovered = 1,

    /// <summary>Derived from live-rate sampling. Never added to the accounted totals.</summary>
    Estimated = 2,

    /// <summary>Period without any usable measurement. No bytes are invented for it.</summary>
    Missing = 3,
}

/// <summary>Result classification used by the compatibility diagnostic.</summary>
public enum CapabilityStatus
{
    FullySupported = 0,
    PartiallySupported = 1,
    NotSupported = 2,
    RequiresAlternativeMethod = 3,

    /// <summary>Could not be tested yet (for example: behaviour across a router reboot).</summary>
    NotTested = 4,
}

public enum CounterKind
{
    Wan = 0,
    LanPort = 1,
    WlanSsid = 2,
    Device = 3,
    LocalAdapter = 4,
    EstimatedDevice = 5,
    Other = 6,
}

public enum ConnectionType
{
    Unknown = 0,
    Ethernet = 1,
    Wifi24 = 2,
    Wifi5 = 3,
    Wifi = 4,
    Usb = 5,
}

public enum AlertSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2,
}
