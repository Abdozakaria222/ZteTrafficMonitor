using Microsoft.Data.Sqlite;

namespace ZteTrafficMonitor.Data;

/// <summary>Owns the SQLite file: connections, schema, integrity checks, backup and restore.</summary>
public sealed class TrafficDatabase
{
    public TrafficDatabase(string filePath)
    {
        FilePath = Path.GetFullPath(filePath);
    }

    public string FilePath { get; }

    /// <summary>Simulation data lives in a separate file and is never mixed with real statistics.</summary>
    public bool IsSimulation =>
        Path.GetFileName(FilePath).StartsWith("simulation", StringComparison.OrdinalIgnoreCase);

    public SqliteConnection Open()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        };

        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=15000; PRAGMA synchronous=NORMAL;";
        cmd.ExecuteNonQuery();
        return connection;
    }

    /// <summary>Creates the file if needed and applies pending migrations.</summary>
    public void Initialize()
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var connection = Open();
        Schema.Apply(connection, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public int SchemaVersion()
    {
        using var connection = Open();
        return (int)Sql.ScalarLong(connection, null, "PRAGMA user_version");
    }

    /// <summary>Runs PRAGMA integrity_check; returns "ok" when healthy.</summary>
    public string IntegrityCheck()
    {
        using var connection = Open();
        var rows = Sql.Query(connection, null, "PRAGMA integrity_check", r => r.GetString(0));
        return rows.Count == 0 ? "unknown" : string.Join("; ", rows);
    }

    public static string IntegrityCheckFile(string file)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        var rows = Sql.Query(connection, null, "PRAGMA integrity_check", r => r.GetString(0));
        return rows.Count == 0 ? "unknown" : string.Join("; ", rows);
    }

    /// <summary>Consistent online backup using the SQLite backup API (safe while the service writes).</summary>
    public string BackupTo(string destinationFile)
    {
        var dir = Path.GetDirectoryName(destinationFile);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(destinationFile))
        {
            File.Delete(destinationFile);
        }

        using (var source = Open())
        {
            var destBuilder = new SqliteConnectionStringBuilder { DataSource = destinationFile, Pooling = false };
            using var destination = new SqliteConnection(destBuilder.ToString());
            destination.Open();
            source.BackupDatabase(destination);
        }

        return destinationFile;
    }

    /// <summary>
    /// Replaces the live database with a verified backup. The caller must make sure that no
    /// collector is writing (the service pauses itself before calling this).
    /// The current database is preserved as a "pre-restore" copy first.
    /// </summary>
    public string RestoreFrom(string backupFile, string safetyCopyFolder)
    {
        if (!File.Exists(backupFile))
        {
            throw new FileNotFoundException("Backup file not found.", backupFile);
        }

        var check = IntegrityCheckFile(backupFile);
        if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The backup failed the integrity check: " + check);
        }

        Directory.CreateDirectory(safetyCopyFolder);
        var safety = Path.Combine(safetyCopyFolder, "pre-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".db");
        if (File.Exists(FilePath))
        {
            BackupTo(safety);
        }

        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var f = FilePath + suffix;
            if (File.Exists(f))
            {
                File.Delete(f);
            }
        }

        File.Copy(backupFile, FilePath, overwrite: true);
        Initialize();
        return safety;
    }

    public long FileSizeBytes()
    {
        long total = 0;
        foreach (var f in new[] { FilePath, FilePath + "-wal" })
        {
            if (File.Exists(f))
            {
                total += new FileInfo(f).Length;
            }
        }

        return total;
    }

    public static void ReleaseAllConnections() => SqliteConnection.ClearAllPools();
}
