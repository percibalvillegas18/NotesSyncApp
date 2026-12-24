using System.IO;
using System.IO.Compression;
using System.Text;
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

public static class BackupService
{
    public static string CreateBackupZip(string destinationZipPath)
    {
        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);

        using var zip = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create);

        var dbPath = Path.Combine(LocalStore.AppDataRoot, "notes.db");
        if (File.Exists(dbPath))
            zip.CreateEntryFromFile(dbPath, "notes.db");

        if (Directory.Exists(LocalStore.AttachmentsFolder))
        {
            foreach (var file in Directory.EnumerateFiles(LocalStore.AttachmentsFolder))
                zip.CreateEntryFromFile(file, "attachments/" + Path.GetFileName(file));
        }

        var info = new StringBuilder();
        info.AppendLine($"Backup created : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        info.AppendLine($"Machine        : {Environment.MachineName}");
        info.AppendLine("App version    : 1.2.0");
        info.AppendLine();
        info.AppendLine("To restore: extract the zip and replace notes.db and the Attachments folder in:");
        info.AppendLine(LocalStore.AppDataRoot);

        var entry = zip.CreateEntry("backup-info.txt");
        using (var writer = new StreamWriter(entry.Open()))
            writer.Write(info.ToString());

        return destinationZipPath;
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