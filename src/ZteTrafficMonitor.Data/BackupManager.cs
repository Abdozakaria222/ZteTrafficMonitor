using System.Globalization;

namespace ZteTrafficMonitor.Data;

/// <summary>Creates verified, rotated backups of the traffic database.</summary>
public sealed class BackupManager
{
    private const string Prefix = "traffic-";

    public BackupManager(TrafficDatabase database, string backupFolder)
    {
        Database = database;
        BackupFolder = backupFolder;
    }

    public TrafficDatabase Database { get; }

    public string BackupFolder { get; }

    public string CreateBackup(string reason)
    {
        Directory.CreateDirectory(BackupFolder);
        var safeReason = new string((reason ?? "manual").Where(char.IsLetterOrDigit).Take(20).ToArray());
        if (safeReason.Length == 0)
        {
            safeReason = "manual";
        }

        var simulationTag = Database.IsSimulation ? "SIMULATION-" : string.Empty;
        var file = Path.Combine(BackupFolder,
            Prefix + simulationTag + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + safeReason + ".db");
        Database.BackupTo(file);

        var check = TrafficDatabase.IntegrityCheckFile(file);
        if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(file);
            throw new InvalidDataException("Backup verification failed: " + check);
        }

        return file;
    }

    public List<FileInfo> ListBackups()
    {
        if (!Directory.Exists(BackupFolder))
        {
            return new List<FileInfo>();
        }

        return new DirectoryInfo(BackupFolder)
            .GetFiles("*.db")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();
    }

    /// <summary>Keeps the newest <paramref name="keep"/> automatic/manual backups. Pre-restore safety copies are kept.</summary>
    public int Rotate(int keep)
    {
        var candidates = ListBackups()
            .Where(f => f.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var removed = 0;
        foreach (var old in candidates.Skip(Math.Max(1, keep)))
        {
            try
            {
                old.Delete();
                removed++;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }

    public DateTime? LastBackupUtc()
    {
        var latest = ListBackups().FirstOrDefault(f => f.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase));
        return latest?.LastWriteTimeUtc;
    }
}
