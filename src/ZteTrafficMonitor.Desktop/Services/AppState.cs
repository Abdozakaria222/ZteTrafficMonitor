using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.RouterIntegration.Vendors;

namespace ZteTrafficMonitor.Desktop.Services;

/// <summary>Application-wide state of the desktop app.</summary>
public static class AppState
{
    public static bool SimulationMode { get; private set; }

    public static TrafficDatabase Database { get; private set; } = null!;

    public static TrafficStore Store { get; private set; } = null!;

    public static UsageService Usage { get; private set; } = null!;

    public static AlertEvaluator Alerts { get; private set; } = null!;

    public static AppSettings Settings { get; private set; } = new();

    public static ServiceClient Service { get; } = new();

    public static OuiVendorLookup Vendors { get; private set; } = new();

    public static PortableCollector? Portable { get; set; }

    /// <summary>Latest status received from the service (null when the service is not reachable).</summary>
    public static ServiceStatusDto? ServiceStatus { get; set; }

    public static bool ServiceAvailable => ServiceStatus is not null;

    public static UserPreferences Preferences { get; private set; } = new();

    public static string? StartupError { get; private set; }

    public static void Initialize(bool simulation)
    {
        SimulationMode = simulation;
        try
        {
            AppPaths.EnsureDataFolders();
        }
        catch (UnauthorizedAccessException ex)
        {
            StartupError = ex.Message;
        }

        Database = new TrafficDatabase(simulation ? AppPaths.SimulationDatabaseFile : AppPaths.DatabaseFile);
        Database.Initialize();
        Store = new TrafficStore(Database);
        var hadSettings = Store.HasSavedSettings();
        Settings = Store.LoadSettings();
        if (!hadSettings)
        {
            Settings.Ui.Language = Loc.DefaultLanguage();
            Store.SaveSettings(Settings);
        }

        Usage = new UsageService(Store, SystemClock.Instance);
        Alerts = new AlertEvaluator(Store, Usage);
        Vendors = OuiVendorLookup.LoadOrEmpty(AppPaths.OuiFile);
        Preferences = UserPreferences.Load();
    }

    public static void ReloadSettings() => Settings = Store.LoadSettings();

    public static void ReloadVendors() => Vendors = OuiVendorLookup.LoadOrEmpty(AppPaths.OuiFile);

    /// <summary>Saves settings to the shared database and tells the service to apply them.</summary>
    public static async Task SaveSettingsAsync(AppSettings settings)
    {
        settings.Normalize();
        Store.SaveSettings(settings);
        Settings = Store.LoadSettings();
        if (!SimulationMode)
        {
            await Service.CommandAsync(IpcCommands.ReloadSettings).ConfigureAwait(false);
        }

        Portable?.Host.RequestRebuild();
    }

    public static string? VendorLookup(string mac) => Vendors.Lookup(mac);
}

/// <summary>Small per-user preferences kept outside the shared database.</summary>
public sealed class UserPreferences
{
    public long LastNotifiedAlertId { get; set; } = -1;

    public bool CloseToTray { get; set; } = true;

    public static UserPreferences Load()
    {
        try
        {
            if (File.Exists(AppPaths.UserPreferencesFile))
            {
                return JsonSerializer.Deserialize<UserPreferences>(File.ReadAllText(AppPaths.UserPreferencesFile)) ?? new UserPreferences();
            }
        }
        catch (IOException)
        {
        }
        catch (JsonException)
        {
        }

        return new UserPreferences();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.UserDataDir);
            File.WriteAllText(AppPaths.UserPreferencesFile, JsonSerializer.Serialize(this));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
