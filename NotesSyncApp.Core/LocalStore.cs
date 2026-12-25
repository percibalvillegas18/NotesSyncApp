using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace NotesSyncApp;

public partial class LocalStore : ISyncLocalStore
{
    public static readonly string AppDataRoot =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NotesSyncApp");

    public static readonly string DatabasePath = Path.Combine(AppDataRoot, "notes.db");
    public static readonly string AttachmentsFolder = Path.Combine(AppDataRoot, "Attachments");
    public static readonly string TokenFolder = Path.Combine(AppDataRoot, "GoogleAuthToken");
    public static readonly string SavedCredentialsPath = Path.Combine(AppDataRoot, "credentials.json");

    private const string NoteSelect =
        "SELECT Id, Title, Content, UpdatedAtUtc, LastSyncedUtc, IsDirty, IsDeleted, DriveFileId, Tags, ConflictOf, SyncBase FROM Notes";

    private readonly string _connectionString;

    /// <summary>Root folder of this store (defaults to %LocalAppData%\NotesSyncApp; tests pass a temp folder).</summary>
    public string RootPath { get; }
    public string DbPath { get; }
    public string AttachmentsPath { get; }

    public LocalStore(string? rootPath = null)
    {
        RootPath = rootPath ?? AppDataRoot;
        DbPath = Path.Combine(RootPath, "notes.db");
        AttachmentsPath = Path.Combine(RootPath, "Attachments");

        Directory.CreateDirectory(RootPath);
        Directory.CreateDirectory(AttachmentsPath);

        // WAL keeps readers and the periodic backup from blocking the UI writer;
        // Default Timeout retries commands that hit a locked database (seconds).
        _connectionString = $"Data Source={DbPath};Default Timeout=5";
        InitializeDatabase();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        // Wait up to 5 s for a writer (e.g. a backup or a second app instance) instead of
        // failing immediately with SQLITE_BUSY.
        using (var busy = conn.CreateCommand())
        {
            busy.CommandText = "PRAGMA busy_timeout=5000;";
            busy.ExecuteNonQuery();
        }
        return conn;
    }

    private void InitializeDatabase()
    {
        using var conn = OpenConnection();
        using (var wal = conn.CreateCommand())
        {
            // Persistent database setting: must be outside of a transaction.
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            wal.ExecuteScalar();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS Settings (
                    Key TEXT PRIMARY KEY,
                    Value TEXT
                );

                CREATE TABLE IF NOT EXISTS Notes (
                    Id TEXT PRIMARY KEY,
                    Title TEXT NOT NULL,
                    Content TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL,
                    LastSyncedUtc TEXT,
                    IsDirty INTEGER NOT NULL DEFAULT 1,
                    IsDeleted INTEGER NOT NULL DEFAULT 0,
                    DriveFileId TEXT
                );

                CREATE TABLE IF NOT EXISTS Links (
                    Id TEXT PRIMARY KEY,
                    NoteId TEXT NOT NULL,
                    Title TEXT NOT NULL,
                    Url TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Attachments (
                    Id TEXT PRIMARY KEY,
                    NoteId TEXT NOT NULL,
                    FileName TEXT NOT NULL,
                    LocalPath TEXT NOT NULL,
                    DriveFileId TEXT,
                    WebViewLink TEXT
                );
                """;
            cmd.ExecuteNonQuery();
        }

        EnsureColumn(conn, "Notes", "Tags", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(conn, "Notes", "ConflictOf", "TEXT");
        EnsureColumn(conn, "Notes", "SyncBase", "TEXT");

        using (var idx = conn.CreateCommand())
        {
            idx.CommandText = """
                CREATE INDEX IF NOT EXISTS IX_Notes_Deleted_Updated ON Notes(IsDeleted, UpdatedAtUtc DESC);
                CREATE INDEX IF NOT EXISTS IX_Notes_Dirty_Deleted ON Notes(IsDirty, IsDeleted);
                CREATE INDEX IF NOT EXISTS IX_Links_NoteId ON Links(NoteId);
                CREATE INDEX IF NOT EXISTS IX_Attachments_NoteId ON Attachments(NoteId);
                """;
            idx.ExecuteNonQuery();
        }

        InitializeFullTextSearch(conn);
    }

    /// <summary>
    /// FTS5 index over Title / Content / Tags, kept in sync by triggers. Existing
    /// databases are back-filled once ("rebuild") when the virtual table is first created.
    /// </summary>
    private static void InitializeFullTextSearch(SqliteConnection conn)
    {
        bool existed;
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'NotesSearch';";
            existed = Convert.ToInt64(check.ExecuteScalar()) > 0;
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS NotesSearch USING fts5(
                    Title, Content, Tags, content='Notes', content_rowid='rowid');

                CREATE TRIGGER IF NOT EXISTS Notes_ai AFTER INSERT ON Notes BEGIN
                    INSERT INTO NotesSearch(rowid, Title, Content, Tags)
                    VALUES (new.rowid, new.Title, new.Content, new.Tags);
                END;

                CREATE TRIGGER IF NOT EXISTS Notes_ad AFTER DELETE ON Notes BEGIN
                    INSERT INTO NotesSearch(NotesSearch, rowid, Title, Content, Tags)
                    VALUES ('delete', old.rowid, old.Title, old.Content, old.Tags);
                END;

                CREATE TRIGGER IF NOT EXISTS Notes_au AFTER UPDATE ON Notes BEGIN
                    INSERT INTO NotesSearch(NotesSearch, rowid, Title, Content, Tags)
                    VALUES ('delete', old.rowid, old.Title, old.Content, old.Tags);
                    INSERT INTO NotesSearch(rowid, Title, Content, Tags)
                    VALUES (new.rowid, new.Title, new.Content, new.Tags);
                END;
                """;
            cmd.ExecuteNonQuery();
        }

        if (!existed)
        {
            using var rebuild = conn.CreateCommand();
            rebuild.CommandText = "INSERT INTO NotesSearch(NotesSearch) VALUES('rebuild');";
            rebuild.ExecuteNonQuery();
        }
    }

    private static void EnsureColumn(SqliteConnection conn, string table, string column, string definition)
    {
        bool exists = false;
        using (var check = conn.CreateCommand())
        {
            check.CommandText = $"PRAGMA table_info({table});";
            using var reader = check.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (exists) return;

        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    public string? GetSetting(string key)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $key;";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string? value)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (value == null)
        {
            cmd.CommandText = "DELETE FROM Settings WHERE Key = $key;";
            cmd.Parameters.AddWithValue("$key", key);
        }
        else
        {
            cmd.CommandText = """
                INSERT INTO Settings (Key, Value) VALUES ($key, $val)
                ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$val", value);
        }
        cmd.ExecuteNonQuery();
    }

    public List<NoteItem> GetVisibleNotes(string? search = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();

        var ftsQuery = string.IsNullOrWhiteSpace(search) ? null : BuildFtsQuery(search);
        if (ftsQuery == null && !string.IsNullOrWhiteSpace(search))
        {
            // The search text contains no word characters (e.g. just punctuation): nothing can match.
            return new List<NoteItem>();
        }

        if (ftsQuery == null)
        {
            cmd.CommandText = NoteSelect + " WHERE IsDeleted = 0 ORDER BY UpdatedAtUtc DESC;";
        }
        else
        {
            // Full-text search through the FTS5 index (prefix match on every term).
            cmd.CommandText = NoteSelect +
                " WHERE IsDeleted = 0 AND rowid IN (SELECT rowid FROM NotesSearch WHERE NotesSearch MATCH $q) ORDER BY UpdatedAtUtc DESC;";
            cmd.Parameters.AddWithValue("$q", ftsQuery);
        }

        return ReadNotes(conn, cmd, includeChildren: false);
    }

    /// <summary>
    /// Builds an FTS5 MATCH expression from free text: every word term becomes a quoted prefix
    /// query. Returns null when the text has no word characters at all.
    /// </summary>
    private static string? BuildFtsQuery(string raw)
    {
        var terms = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Any(char.IsLetterOrDigit))
            .Select(t => "\"" + t.Replace("\"", "\"\"") + "\"*")
            .ToList();
        if (terms.Count == 0) return null;
        return string.Join(" AND ", terms);
    }

    public List<NoteItem> GetAllNotesForSync()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = NoteSelect + ";";
        return ReadNotes(conn, cmd, includeChildren: true);
    }

    /// <summary>True when at least one note (including tombstones) still has local changes to push.</summary>
    public bool HasPendingLocalChanges()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM Notes WHERE IsDirty = 1);";
        var result = cmd.ExecuteScalar();
        return result != null && Convert.ToInt64(result) != 0;
    }

    public NoteItem? GetNoteById(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = NoteSelect + " WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        return ReadNotes(conn, cmd, includeChildren: true).FirstOrDefault();
    }

    private static List<NoteItem> ReadNotes(SqliteConnection conn, SqliteCommand cmd, bool includeChildren)
    {
        var notes = new List<NoteItem>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                notes.Add(new NoteItem
                {
                    Id = reader.GetString(0),
                    Title = reader.GetString(1),
                    Content = reader.GetString(2),
                    UpdatedAtUtc = reader.GetString(3),
                    LastSyncedUtc = reader.IsDBNull(4) ? null : reader.GetString(4),
                    IsDirty = reader.GetInt32(5) != 0,
                    IsDeleted = reader.GetInt32(6) != 0,
                    DriveFileId = reader.IsDBNull(7) ? null : reader.GetString(7),
                    Tags = reader.IsDBNull(8) ? "" : reader.GetString(8),
                    ConflictOf = reader.IsDBNull(9) ? null : reader.GetString(9),
                    SyncBase = reader.IsDBNull(10) ? null : reader.GetString(10)
                });
            }
        }

        if (includeChildren)
        {
            foreach (var note in notes)
            {
                note.Links = ReadLinks(conn, note.Id);
                note.Attachments = ReadAttachments(conn, note.Id);
            }
        }

        return notes;
    }

    private static List<NoteLink> ReadLinks(SqliteConnection conn, string noteId)
    {
        var list = new List<NoteLink>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, NoteId, Title, Url FROM Links WHERE NoteId = $noteId;";
        cmd.Parameters.AddWithValue("$noteId", noteId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new NoteLink
            {
                Id = reader.GetString(0),
                NoteId = reader.GetString(1),
                Title = reader.GetString(2),
                Url = reader.GetString(3)
            });
        }
        return list;
    }

    private static List<NoteAttachment> ReadAttachments(SqliteConnection conn, string noteId)
    {
        var list = new List<NoteAttachment>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, NoteId, FileName, LocalPath, DriveFileId, WebViewLink FROM Attachments WHERE NoteId = $noteId;";
        cmd.Parameters.AddWithValue("$noteId", noteId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new NoteAttachment
            {
                Id = reader.GetString(0),
                NoteId = reader.GetString(1),
                FileName = reader.GetString(2),
                LocalPath = reader.GetString(3),
                DriveFileId = reader.IsDBNull(4) ? null : reader.GetString(4),
                WebViewLink = reader.IsDBNull(5) ? null : reader.GetString(5)
            });
        }
        return list;
    }

    public void SaveNoteFromUi(NoteItem note)
    {
        var saved = GetNoteById(note.Id);

        if (saved != null && saved.UpdatedAtUtc != note.UpdatedAtUtc)
        {
            var originalId = note.ConflictOf ?? note.Id;
            note.Id = Guid.NewGuid().ToString();
            note.Title += $" (Conflict copy - {Environment.MachineName})";
            note.ConflictOf = originalId;
            note.LastSyncedUtc = null;
            note.DriveFileId = null;
            note.IsDeleted = false;
            note.SyncBase = null;
            foreach (var l in note.Links) { l.Id = Guid.NewGuid().ToString(); l.NoteId = note.Id; }
            foreach (var a in note.Attachments) { a.Id = Guid.NewGuid().ToString(); a.NoteId = note.Id; }
        }
        else if (saved != null)
        {
            note.LastSyncedUtc = saved.LastSyncedUtc;
            note.DriveFileId = saved.DriveFileId;
            note.SyncBase = saved.SyncBase;
            foreach (var a in note.Attachments)
            {
                var old = saved.Attachments.FirstOrDefault(x => x.Id == a.Id);
                if (old?.DriveFileId == null) continue;
                a.DriveFileId = old.DriveFileId;
                a.WebViewLink = old.WebViewLink;
            }
        }

        note.UpdatedAtUtc = NextTimestamp(saved?.UpdatedAtUtc);
        note.IsDirty = true;
        UpsertFullNote(note);
    }

    public void SoftDeleteNote(string noteId)
    {
        using var conn = OpenConnection();
        var previous = GetUpdatedAtUtc(conn, noteId);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Notes
            SET IsDeleted = 1, IsDirty = 1, UpdatedAtUtc = $now
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$now", NextTimestamp(previous));
        cmd.Parameters.AddWithValue("$id", noteId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>The stored timestamp of a note (null when the note does not exist).</summary>
    private static string? GetUpdatedAtUtc(SqliteConnection conn, string noteId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT UpdatedAtUtc FROM Notes WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", noteId);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>
    /// A UTC timestamp that is strictly newer than <paramref name="previousUtc"/>. Windows only
    /// advances DateTime.UtcNow in ~15.6 ms steps, so two quick edits could otherwise get the very
    /// same timestamp and look unchanged to conflict detection and sync timestamp comparisons.
    /// </summary>
    internal static string NextTimestamp(string? previousUtc)
    {
        var now = DateTime.UtcNow;
        if (!string.IsNullOrEmpty(previousUtc) &&
            DateTimeOffset.TryParse(previousUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var previous) &&
            now <= previous.UtcDateTime)
        {
            now = previous.UtcDateTime.AddTicks(1);
        }
        return now.ToString("O");
    }

    public void SaveNoteFromSync(NoteItem note)
    {
        UpsertFullNote(note);
    }

    private void UpsertFullNote(NoteItem note)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Notes (Id, Title, Content, UpdatedAtUtc, LastSyncedUtc, IsDirty, IsDeleted, DriveFileId, Tags, ConflictOf, SyncBase)
                VALUES ($id, $title, $content, $updated, $synced, $dirty, $deleted, $driveId, $tags, $conflictOf, $syncBase)
                ON CONFLICT(Id) DO UPDATE SET
                    Title = excluded.Title,
                    Content = excluded.Content,
                    UpdatedAtUtc = excluded.UpdatedAtUtc,
                    LastSyncedUtc = excluded.LastSyncedUtc,
                    IsDirty = excluded.IsDirty,
                    IsDeleted = excluded.IsDeleted,
                    DriveFileId = COALESCE(excluded.DriveFileId, Notes.DriveFileId),
                    Tags = excluded.Tags,
                    ConflictOf = excluded.ConflictOf,
                    SyncBase = COALESCE(excluded.SyncBase, Notes.SyncBase);
                """;
            cmd.Parameters.AddWithValue("$id", note.Id);
            cmd.Parameters.AddWithValue("$title", note.Title);
            cmd.Parameters.AddWithValue("$content", note.Content);
            cmd.Parameters.AddWithValue("$updated", note.UpdatedAtUtc);
            cmd.Parameters.AddWithValue("$synced", (object?)note.LastSyncedUtc ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$dirty", note.IsDirty ? 1 : 0);
            cmd.Parameters.AddWithValue("$deleted", note.IsDeleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$driveId", (object?)note.DriveFileId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tags", note.Tags ?? "");
            cmd.Parameters.AddWithValue("$conflictOf", (object?)note.ConflictOf ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$syncBase", (object?)note.SyncBase ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        using (var delLinks = conn.CreateCommand())
        {
            delLinks.Transaction = tx;
            delLinks.CommandText = "DELETE FROM Links WHERE NoteId = $noteId;";
            delLinks.Parameters.AddWithValue("$noteId", note.Id);
            delLinks.ExecuteNonQuery();
        }

        foreach (var link in note.Links)
        {
            using var insLink = conn.CreateCommand();
            insLink.Transaction = tx;
            insLink.CommandText = "INSERT INTO Links (Id, NoteId, Title, Url) VALUES ($id, $noteId, $title, $url);";
            insLink.Parameters.AddWithValue("$id", link.Id);
            insLink.Parameters.AddWithValue("$noteId", note.Id);
            insLink.Parameters.AddWithValue("$title", link.Title);
            insLink.Parameters.AddWithValue("$url", link.Url);
            insLink.ExecuteNonQuery();
        }

        using (var delAtt = conn.CreateCommand())
        {
            delAtt.Transaction = tx;
            delAtt.CommandText = "DELETE FROM Attachments WHERE NoteId = $noteId;";
            delAtt.Parameters.AddWithValue("$noteId", note.Id);
            delAtt.ExecuteNonQuery();
        }

        foreach (var att in note.Attachments)
        {
            using var insAtt = conn.CreateCommand();
            insAtt.Transaction = tx;
            insAtt.CommandText = """
                INSERT INTO Attachments (Id, NoteId, FileName, LocalPath, DriveFileId, WebViewLink)
                VALUES ($id, $noteId, $name, $path, $driveId, $webLink);
                """;
            insAtt.Parameters.AddWithValue("$id", att.Id);
            insAtt.Parameters.AddWithValue("$noteId", note.Id);
            insAtt.Parameters.AddWithValue("$name", att.FileName);
            insAtt.Parameters.AddWithValue("$path", att.LocalPath);
            insAtt.Parameters.AddWithValue("$driveId", (object?)att.DriveFileId ?? DBNull.Value);
            insAtt.Parameters.AddWithValue("$webLink", (object?)att.WebViewLink ?? DBNull.Value);
            insAtt.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public void UpdateAttachmentDriveInfo(string attachmentId, string driveFileId, string? webViewLink)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Attachments
            SET DriveFileId = $driveId, WebViewLink = $webLink
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$driveId", driveFileId);
        cmd.Parameters.AddWithValue("$webLink", (object?)webViewLink ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", attachmentId);
        cmd.ExecuteNonQuery();
    }

    public void MarkNoteSynced(string noteId, string uploadedUpdatedAtUtc, string driveFileId, string? syncBase)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Notes
            SET IsDirty = CASE WHEN UpdatedAtUtc = $uploadedUtc THEN 0 ELSE 1 END,
                LastSyncedUtc = $uploadedUtc,
                DriveFileId = $driveId,
                SyncBase = COALESCE($syncBase, SyncBase)
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$uploadedUtc", uploadedUpdatedAtUtc);
        cmd.Parameters.AddWithValue("$driveId", driveFileId);
        cmd.Parameters.AddWithValue("$syncBase", (object?)syncBase ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", noteId);
        cmd.ExecuteNonQuery();
    }

    public static string SanitizeFileName(string fileName)
    {
        // Treat both separators as path separators so the result is safe on Windows
        // and when the code runs on Unix-based test runners.
        var justName = Path.GetFileName((fileName ?? "").Replace('\\', '/'));
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            justName = justName.Replace(c, '_');
        }
        justName = justName.Trim();
        if (string.IsNullOrWhiteSpace(justName) || justName is "." or "..")
            return "attachment.bin";
        return justName;
    }
}