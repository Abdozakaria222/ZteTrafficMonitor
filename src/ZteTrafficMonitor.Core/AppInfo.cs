namespace ZteTrafficMonitor.Core;

/// <summary>Product-wide constants shared by the service, the desktop app and the tools.</summary>
public static class AppInfo
{
    public const string ProductName = "ZTE Traffic Monitor";
    public const string ServiceName = "ZteTrafficMonitor";
    public const string ServiceDisplayName = "ZTE Traffic Monitor (Internet Usage Accounting)";
    public const string PipeName = "ZteTrafficMonitor.Ipc.v1";
    public const string Version = "1.0.0";
    public const string DefaultRouterHost = "192.168.1.1";
    public const string TargetRouterModel = "ZTE ZXHN H188A V6.0";

    /// <summary>Logical counter source that holds the accounted internet (WAN) total.</summary>
    public const string WanTotalSourceKey = "wan:total";
}
