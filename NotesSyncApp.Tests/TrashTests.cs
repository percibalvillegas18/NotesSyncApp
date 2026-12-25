using Microsoft.Data.Sqlite;
using NotesSyncApp;

namespace NotesSyncApp.Tests;

public class TrashTests
{
    [Fact]
    public void SoftDelete_MovesNoteToRecentlyDeleted_AndRestoreBringsItBack()
    {
        using var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "T", Content = "body" });
        const string oldUtc = "2026-01-01T00:00:00.0000000Z";
        tmp.SetUpdatedAt("n1", oldUtc);

        tmp.Store.SoftDeleteNote("n1");

        Assert.Empty(tmp.Store.GetVisibleNotes());
        var trash = tmp.Store.GetRecentlyDeletedNotes();
        Assert.Equal(new[] { "n1" }, trash.Select(n => n.Id).ToArray());
        Assert.Equal("body", trash[0].Content);

        Assert.True(tmp.Store.RestoreNote("n1"));

        var restored = tmp.Store.GetNoteById("n1")!;
        Assert.False(restored.IsDeleted);
        Assert.True(restored.IsDirty);
        Assert.True(DateTimeOffset.Parse(restored.UpdatedAtUtc) > DateTimeOffset.Parse(oldUtc));
        Assert.Equal(new[] { "n1" }, tmp.Store.GetVisibleNotes().Select(n => n.Id).ToArray());
        Assert.Empty(tmp.Store.GetRecentlyDeletedNotes());

        // Restoring again (or restoring a note that was never deleted) does nothing.
        Assert.False(tmp.Store.RestoreNote("n1"));
        Assert.False(tmp.Store.RestoreNote("no-such-note"));
    }

    [Fact]
    public void DeleteThenRestore_WithinTheSameClockTick_StillAdvancesTheTimestamp()
    {
        // Delete + restore back to back can share a Windows clock tick; the timestamp must still move
        // forward so the restored note wins over an older remote tombstone.
        using var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "T", Content = "body" });
        var savedUtc = DateTimeOffset.Parse(tmp.Store.GetNoteById("n1")!.UpdatedAtUtc);

        tmp.Store.SoftDeleteNote("n1");
        var deletedUtc = DateTimeOffset.Parse(tmp.Store.GetNoteById("n1")!.UpdatedAtUtc);
        Assert.True(deletedUtc > savedUtc);

        Assert.True(tmp.Store.RestoreNote("n1"));
        var restoredUtc = DateTimeOffset.Parse(tmp.Store.GetNoteById("n1")!.UpdatedAtUtc);
        Assert.True(restoredUtc > deletedUtc);
    }

    [Fact]
    public void RestoreNote_KeepsTagsContentAndLinks()
    {
        using var tmp = new TempStore();
        var note = new NoteItem { Id = "n1", Title = "Keep me", Content = "text", Tags = "a, b" };
        note.Links.Add(new NoteLink { Id = "l1", NoteId = "n1", Title = "Example", Url = "https://example.com" });
        tmp.Store.SaveNoteFromUi(note);
        tmp.Store.SoftDeleteNote("n1");
        tmp.Store.RestoreNote("n1");

        var restored = tmp.Store.GetNoteById("n1")!;
        Assert.Equal("Keep me", restored.Title);
        Assert.Equal("text", restored.Content);
        Assert.Equal("a, b", restored.Tags);
        Assert.Single(restored.Links);
    }

    [Fact]
    public void GetRecentlyDeletedNotes_RespectsLimit()
    {
        using var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "One", Content = "1" });
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n2", Title = "Two", Content = "2" });
        tmp.Store.SoftDeleteNote("n1");
        tmp.Store.SoftDeleteNote("n2");
        // Explicit deletion times so the order does not depend on the clock resolution.
        tmp.SetUpdatedAt("n1", "2026-01-01T00:00:00.0000000Z");
        tmp.SetUpdatedAt("n2", "2026-01-02T00:00:00.0000000Z");

        Assert.Equal(2, tmp.Store.GetRecentlyDeletedNotes().Count);

        var newest = tmp.Store.GetRecentlyDeletedNotes(limit: 1);
        Assert.Equal(new[] { "n2" }, newest.Select(n => n.Id).ToArray());
    }

    [Fact]
    public void PurgeNote_RemovesDeletedNoteAndItsLinksAndAttachments()
    {
        using var tmp = new TempStore();
        var note = new NoteItem { Id = "n1", Title = "Gone", Content = "x" };
        note.Links.Add(new NoteLink { Id = "l1", NoteId = "n1", Title = "Ex", Url = "https://example.com" });
        note.Attachments.Add(new NoteAttachment { Id = "a1", NoteId = "n1", FileName = "f.txt", LocalPath = "C:/tmp/f.txt" });
        tmp.Store.SaveNoteFromUi(note);

        // A live note cannot be purged - it must be deleted (soft) first.
        Assert.False(tmp.Store.PurgeNote("n1"));
        Assert.NotNull(tmp.Store.GetNoteById("n1"));

        tmp.Store.SoftDeleteNote("n1");
        Assert.True(tmp.Store.PurgeNote("n1"));

        Assert.Null(tmp.Store.GetNoteById("n1"));
        Assert.Empty(tmp.Store.GetRecentlyDeletedNotes());
        Assert.Equal(0L, CountRows(tmp.Store.DbPath, "Links", "n1"));
        Assert.Equal(0L, CountRows(tmp.Store.DbPath, "Attachments", "n1"));

        // Purging again (or an unknown id) reports that nothing was removed.
        Assert.False(tmp.Store.PurgeNote("n1"));
        Assert.False(tmp.Store.PurgeNote("no-such-note"));
    }

    [Fact]
    public void PurgeNote_LeavesOtherNotesAlone()
    {
        using var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "One", Content = "1" });
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n2", Title = "Two", Content = "2" });
        tmp.Store.SoftDeleteNote("n1");

        Assert.True(tmp.Store.PurgeNote("n1"));
        Assert.NotNull(tmp.Store.GetNoteById("n2"));
        Assert.Equal(new[] { "n2" }, tmp.Store.GetVisibleNotes().Select(n => n.Id).ToArray());
    }

    [Fact]
    public void SyncBadge_DescribesTheSyncState()
    {
        Assert.Equal("Local only", new NoteItem { IsDirty = true, LastSyncedUtc = null }.SyncBadge);
        Assert.Equal("Pending sync", new NoteItem { IsDirty = true, LastSyncedUtc = "2026-01-01T00:00:00Z" }.SyncBadge);
        Assert.Equal("Synced", new NoteItem { IsDirty = false, LastSyncedUtc = "2026-01-01T00:00:00Z" }.SyncBadge);
        Assert.Equal("Conflict copy", new NoteItem { IsDirty = false, ConflictOf = "n1" }.SyncBadge);
        Assert.Equal("", new NoteItem { IsDeleted = true }.SyncBadge);
    }

    private static long CountRows(string dbPath, string table, string noteId)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table} WHERE NoteId = $id;";
        cmd.Parameters.AddWithValue("$id", noteId);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
