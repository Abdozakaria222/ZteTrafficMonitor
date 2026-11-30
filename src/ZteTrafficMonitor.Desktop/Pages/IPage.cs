namespace ZteTrafficMonitor.Desktop.Pages;

/// <summary>A dashboard page that can (re)load its data.</summary>
public interface IPage
{
    /// <summary>True when the page should be refreshed periodically while visible.</summary>
    bool AutoRefresh { get; }

    void Refresh();
}
