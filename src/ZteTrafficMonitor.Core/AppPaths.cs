namespace ZteTrafficMonitor.Core;

/// <summary>
/// Well-known file locations. Program files live in "Program Files"; all data lives in
/// %ProgramData%\ZteTrafficMonitor so that application updates never touch the history.
/// Set the ZTM_DATA_DIR environment variable to relocate the data folder (portable/dev use).
/// </summary>
public static class AppPaths
{
    public const string DataDirEnvironmentVariable = "ZTM_DATA_DIR";

    public static string Root { get; private set; } = ResolveRoot();

    private static string ResolveRoot()
    {
        var env = Environment.GetEnvironmentVariable(DataDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env);
        }

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(programData))
        {
            programData = Path.Combine(Path.GetTempPath(), "ProgramData");
        }

        return Path.Combine(programData, "ZteTrafficMonitor");
    }

    /// <summary>Used by tests and portable mode.</summary>
    public static void OverrideRoot(string path) => Root = Path.GetFullPath(path);

    public static string DataDir => Path.Combine(Root, "data");
    public static string DatabaseFile => Path.Combine(DataDir, "traffic.db");
    public static string SimulationDatabaseFile => Path.Combine(DataDir, "simulation.db");
    public static string BackupDir => Path.Combine(Root, "backups");
    public static string LogDir => Path.Combine(Root, "logs");
    public static string ReportDir => Path.Combine(Root, "reports");
    public static string DiagnosticsDir => Path.Combine(Root, "diagnostics");
    public static string SecretsDir => Path.Combine(Root, "secrets");
    public static string MachineCredentialFile => Path.Combine(SecretsDir, "router.cred");
    public static string OuiFile => Path.Combine(DataDir, "oui.csv");

    public static string UserDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZteTrafficMonitor");

    public static string UserCredentialFile => Path.Combine(UserDataDir, "router.user.cred");
    public static string UserPreferencesFile => Path.Combine(UserDataDir, "desktop.json");

    public static void EnsureDataFolders()
    {
        foreach (var dir in new[] { DataDir, BackupDir, LogDir, ReportDir, DiagnosticsDir })
        {
            Directory.CreateDirectory(dir);
        }
    }
}
