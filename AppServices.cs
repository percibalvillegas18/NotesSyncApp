using System.IO;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace NotesSyncApp;

public static class ActivityLog
{
    public static readonly string LogPath =
        Path.Combine(LocalStore.AppDataRoot, "ActivityLog.txt");

    private const long MaxLogBytes = 512 * 1024;

    public static void Write(string message)
    {
        try
        {
            Directory.CreateDirectory(LocalStore.AppDataRoot);

            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
            {
                var lines = File.ReadAllLines(LogPath);
                File.WriteAllLines(LogPath, lines.Skip(lines.Length / 2));
            }

            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {message}{Environment.NewLine}");
        }
        catch { }
    }

    public static string ReadAll() =>
        File.Exists(LogPath) ? File.ReadAllText(LogPath) : "(no log entries yet)";

    public static void Clear()
    {
        try { if (File.Exists(LogPath)) File.Delete(LogPath); } catch { }
    }
}

public static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "My Notes App";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(AppName) != null;
        }
        catch { return false; }
    }

    public static void Enable()
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath)) return;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
        key?.SetValue(AppName, "\"" + exePath + "\" --minimized");
    }

    public static void Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            key?.DeleteValue(AppName, throwOnMissingValue: false);
        }
        catch { }
    }
}

public sealed record RestoreResult(int NotesRestored, int AttachmentsRestored, string SafetyBackupPath);

public static class BackupService
{
    private const string AttachmentsPrefix = "attachments/";

    /// <summary>
    /// Creates a backup zip. The database is copied with SQLite's online backup API,
    /// so the snapshot is transactionally consistent even while the app is writing
    /// (this also includes data still sitting in the WAL file).
    /// </summary>
    public static string CreateBackupZip(string destinationZipPath)
    {
        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);

        var snapshotPath = Path.Combine(Path.GetTempPath(), $"notesync-backup-{Guid.NewGuid():N}.db");
        try
        {
            if (File.Exists(LocalStore.DatabasePath))
            {
                using var source = new SqliteConnection(GetConnectionString(LocalStore.DatabasePath));
                using var snapshot = new SqliteConnection(GetConnectionString(snapshotPath));
                source.Open();
                snapshot.Open();
                source.BackupDatabase(snapshot);
            }

            using var zip = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create);

            if (File.Exists(snapshotPath))
                zip.CreateEntryFromFile(snapshotPath, "notes.db", CompressionLevel.Optimal);

            if (Directory.Exists(LocalStore.AttachmentsFolder))
            {
                foreach (var file in Directory.EnumerateFiles(LocalStore.AttachmentsFolder))
                    zip.CreateEntryFromFile(file, AttachmentsPrefix + Path.GetFileName(file), CompressionLevel.Optimal);
            }

            var info = new StringBuilder();
            info.AppendLine($"Backup created : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            info.AppendLine($"Machine        : {Environment.MachineName}");
            info.AppendLine($"App version    : {AppInfo.Version}");
            info.AppendLine();
            info.AppendLine("To restore, open the app and use File > Restore backup... and select this zip.");
            info.AppendLine($"(Manual alternative: extract the zip and replace notes.db and the Attachments folder in {LocalStore.AppDataRoot})");

            var entry = zip.CreateEntry("backup-info.txt");
            using (var writer = new StreamWriter(entry.Open()))
                writer.Write(info.ToString());

            return destinationZipPath;
        }
        finally
        {
            try { if (File.Exists(snapshotPath)) File.Delete(snapshotPath); } catch { }
        }
    }

    /// <summary>
    /// Replaces the local database and attachments with the contents of a backup zip.
    /// The current data is first saved to a safety backup under AppData\Backups.
    /// </summary>
    public static RestoreResult RestoreFromBackupZip(string zipPath)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("The selected backup file does not exist.", zipPath);

        using var archive = ZipFile.OpenRead(zipPath);

        var dbEntry = archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), "notes.db", StringComparison.OrdinalIgnoreCase));
        if (dbEntry == null)
            throw new InvalidDataException("This zip is not a NotesSyncApp backup: notes.db is missing.");

        var stagingDir = Path.Combine(Path.GetTempPath(), $"notesync-restore-{Guid.NewGuid():N}");
        var stagingAttachments = Path.Combine(stagingDir, "attachments");
        Directory.CreateDirectory(stagingAttachments);

        try
        {
            var stagedDb = Path.Combine(stagingDir, "notes.db");
            dbEntry.ExtractToFile(stagedDb, overwrite: true);
            ValidateNotesDatabase(stagedDb);

            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (!name.StartsWith(AttachmentsPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Length <= AttachmentsPrefix.Length || name.EndsWith('/')) continue;

                var safeName = LocalStore.SanitizeFileName(name[AttachmentsPrefix.Length..]);
                entry.ExtractToFile(Path.Combine(stagingAttachments, safeName), overwrite: true);
            }

            // Safety net: never destroy the current data without a way back.
            var backupsFolder = Path.Combine(LocalStore.AppDataRoot, "Backups");
            Directory.CreateDirectory(backupsFolder);
            var safetyBackup = Path.Combine(backupsFolder, $"pre-restore-{DateTime.Now:yyyyMMdd_HHmmss}.zip");
            CreateBackupZip(safetyBackup);

            // The snapshot was taken from a WAL database, so its header still says WAL.
            // Flush everything into the main file and make sure only that single file
            // is copied over the live database.
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                var side = stagedDb + suffix;
                if (File.Exists(side)) File.Delete(side);
            }

            // Replace the database. The old WAL/SHM side files must be removed, otherwise
            // SQLite would replay the previous journal on top of the restored file.
            File.Copy(stagedDb, LocalStore.DatabasePath, overwrite: true);
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                var side = LocalStore.DatabasePath + suffix;
                if (File.Exists(side)) File.Delete(side);
            }

            if (Directory.Exists(LocalStore.AttachmentsFolder))
                Directory.Delete(LocalStore.AttachmentsFolder, recursive: true);
            Directory.CreateDirectory(LocalStore.AttachmentsFolder);

            var restoredAttachments = 0;
            foreach (var file in Directory.EnumerateFiles(stagingAttachments))
            {
                File.Copy(file, Path.Combine(LocalStore.AttachmentsFolder, Path.GetFileName(file)), overwrite: true);
                restoredAttachments++;
            }

            var notesRestored = CountVisibleNotes(LocalStore.DatabasePath);
            ActivityLog.Write($"Restored backup: {notesRestored} notes, {restoredAttachments} attachments (safety copy: {safetyBackup})");
            return new RestoreResult(notesRestored, restoredAttachments, safetyBackup);
        }
        finally
        {
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    private static string GetConnectionString(string dbPath) => $"Data Source={dbPath};Default Timeout=5";

    private static void ValidateNotesDatabase(string dbPath)
    {
        using var conn = new SqliteConnection(GetConnectionString(dbPath));
        conn.Open();

        using (var check = conn.CreateCommand())
        {
            check.CommandText = "PRAGMA integrity_check;";
            var result = check.ExecuteScalar() as string;
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The backup database failed its integrity check: {result}");
        }

        using (var table = conn.CreateCommand())
        {
            table.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Notes';";
            if (Convert.ToInt64(table.ExecuteScalar()) == 0)
                throw new InvalidDataException("The backup database does not contain a Notes table.");
        }

        // Make the validated database self-contained again (no -wal file needed).
        using (var checkpoint = conn.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }
    }

    private static int CountVisibleNotes(string dbPath)
    {
        using var conn = new SqliteConnection(GetConnectionString(dbPath));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Notes WHERE IsDeleted = 0;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
}

public class AppSettings
{
    public bool MinimizeToTray { get; set; } = true;
    public int SyncIntervalSeconds { get; set; } = 30;
    public bool AutoSyncOnStartup { get; set; } = true;

    public static AppSettings Load(LocalStore store) => new AppSettings
    {
        MinimizeToTray = store.GetSetting("MinimizeToTray") != "false",
        SyncIntervalSeconds = int.TryParse(store.GetSetting("SyncInterval"), out var s) && s >= 10 ? s : 30,
        AutoSyncOnStartup = store.GetSetting("AutoSyncOnStartup") != "false"
    };

    public void Save(LocalStore store)
    {
        store.SetSetting("MinimizeToTray", MinimizeToTray ? "true" : "false");
        store.SetSetting("SyncInterval", SyncIntervalSeconds.ToString());
        store.SetSetting("AutoSyncOnStartup", AutoSyncOnStartup ? "true" : "false");
    }
}