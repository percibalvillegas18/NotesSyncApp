using NotesSyncApp;

namespace NotesSyncApp.Tests;

public class LocalStoreTests
{
    [Fact]
    public void SaveAndLoad_RoundTripsNoteWithLinksAndAttachments()
    {
        using var tmp = new TempStore();
        var note = new NoteItem { Id = "n1", Title = "My note", Content = "body", Tags = "a, b" };
        note.Links.Add(new NoteLink { Id = "l1", NoteId = "n1", Title = "Example", Url = "https://example.com" });
        note.Attachments.Add(new NoteAttachment { Id = "a1", NoteId = "n1", FileName = "f.txt", LocalPath = "C:\\tmp\\f.txt" });
        tmp.Store.SaveNoteFromUi(note);

        var loaded = tmp.Store.GetNoteById("n1")!;
        Assert.Equal("My note", loaded.Title);
        Assert.Equal("body", loaded.Content);
        Assert.Equal("a, b", loaded.Tags);
        Assert.True(loaded.IsDirty);
        Assert.Single(loaded.Links);
        Assert.Equal("https://example.com", loaded.Links[0].Url);
        Assert.Single(loaded.Attachments);
        Assert.Equal("f.txt", loaded.Attachments[0].FileName);
    }

    [Fact]
    public void ReopeningStore_KeepsData()
    {
        using var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "Persisted", Content = "x" });

        var reopened = new LocalStore(tmp.Dir);
        Assert.Equal("Persisted", reopened.GetNoteById("n1")!.Title);
    }

    [Fact]
    public void SaveNoteFromUi_StaleCopy_CreatesConflictCopy()
    {
        using var tmp = new TempStore();
        var note = new NoteItem { Id = "n1", Title = "Original", Content = "v1" };
        tmp.Store.SaveNoteFromUi(note);
        // Backdate the first save so the next one is guaranteed to be newer, whatever the
        // clock resolution of the machine (Windows ticks are ~15.6 ms).
        tmp.SetUpdatedAt("n1", "2026-01-01T00:00:00.0000000Z");
        var stale = tmp.Store.GetNoteById("n1")!;

        // Another save happened in between (newer UpdatedAtUtc in the database).
        var latest = tmp.Store.GetNoteById("n1")!;
        latest.Content = "v2";
        tmp.Store.SaveNoteFromUi(latest);

        stale.Content = "v1-local-edit";
        tmp.Store.SaveNoteFromUi(stale);

        Assert.NotEqual("n1", stale.Id);
        Assert.Equal("n1", stale.ConflictOf);
        Assert.Contains("Conflict copy", stale.Title);
        Assert.Null(stale.SyncBase);

        var copies = tmp.Store.GetConflictCopies();
        Assert.Single(copies);
        Assert.Equal("v1-local-edit", copies[0].Content);
        Assert.Equal("v2", tmp.Store.GetNoteById("n1")!.Content);
    }

    [Fact]
    public void ResolveConflict_KeepOriginal_DeletesCopy()
    {
        var (store, originalId, copyId) = CreateConflict();
        store.ResolveConflict(copyId, ConflictChoice.KeepOriginal);

        Assert.Empty(store.GetConflictCopies());
        Assert.True(store.GetNoteById(copyId)!.IsDeleted);
        Assert.Equal("v2", store.GetNoteById(originalId)!.Content);
    }

    [Fact]
    public void ResolveConflict_KeepConflictCopy_CopiesContentToOriginal()
    {
        var (store, originalId, copyId) = CreateConflict();
        store.ResolveConflict(copyId, ConflictChoice.KeepConflictCopy);

        Assert.Empty(store.GetConflictCopies());
        var original = store.GetNoteById(originalId)!;
        Assert.Equal("v1-local-edit", original.Content);
        Assert.Equal("Original", original.Title);
        Assert.True(store.GetNoteById(copyId)!.IsDeleted);
    }

    [Fact]
    public void ResolveConflict_KeepBoth_ClearsConflictMarker()
    {
        var (store, originalId, copyId) = CreateConflict();
        store.ResolveConflict(copyId, ConflictChoice.KeepBoth);

        Assert.Empty(store.GetConflictCopies());
        var copy = store.GetNoteById(copyId)!;
        Assert.Null(copy.ConflictOf);
        Assert.False(copy.IsDeleted);
        Assert.Equal("v2", store.GetNoteById(originalId)!.Content);
    }

    private static (LocalStore Store, string OriginalId, string CopyId) CreateConflict()
    {
        var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "Original", Content = "v1" });
        // Backdate so the second save always gets a newer timestamp (see SaveNoteFromUi_StaleCopy test).
        tmp.SetUpdatedAt("n1", "2026-01-01T00:00:00.0000000Z");
        var stale = tmp.Store.GetNoteById("n1")!;
        var latest = tmp.Store.GetNoteById("n1")!;
        latest.Content = "v2";
        tmp.Store.SaveNoteFromUi(latest);

        stale.Content = "v1-local-edit";
        tmp.Store.SaveNoteFromUi(stale);
        return (tmp.Store, "n1", stale.Id);
    }

    [Fact]
    public void RapidSuccessiveSaves_AlwaysGetStrictlyNewerTimestamps()
    {
        // Windows ticks are ~15.6 ms apart, so two saves in the same tick must not share a timestamp.
        using var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "T", Content = "v0" });
        var previous = DateTimeOffset.Parse(tmp.Store.GetNoteById("n1")!.UpdatedAtUtc);

        for (int i = 1; i <= 10; i++)
        {
            var note = tmp.Store.GetNoteById("n1")!;
            note.Content = "v" + i;
            tmp.Store.SaveNoteFromUi(note);

            var next = DateTimeOffset.Parse(tmp.Store.GetNoteById("n1")!.UpdatedAtUtc);
            Assert.True(next > previous, $"save {i}: {next:O} should be newer than {previous:O}");
            previous = next;
        }
    }

    [Fact]
    public void MarkNoteSynced_ClearsDirtyAndStoresBase()
    {
        using var tmp = new TempStore();
        var note = new NoteItem { Id = "n1", Title = "T", Content = "c" };
        tmp.Store.SaveNoteFromUi(note);
        Assert.True(tmp.Store.GetNoteById("n1")!.IsDirty);
        Assert.True(tmp.Store.HasPendingLocalChanges());

        var saved = tmp.Store.GetNoteById("n1")!;
        var baseJson = NoteBaseSnapshot.Serialize(saved);
        tmp.Store.MarkNoteSynced("n1", saved.UpdatedAtUtc, "file-1", baseJson);

        var synced = tmp.Store.GetNoteById("n1")!;
        Assert.False(synced.IsDirty);
        Assert.Equal(saved.UpdatedAtUtc, synced.LastSyncedUtc);
        Assert.Equal("file-1", synced.DriveFileId);
        Assert.Equal(baseJson, synced.SyncBase);
        Assert.False(tmp.Store.HasPendingLocalChanges());
    }

    [Fact]
    public void MarkNoteSynced_AfterFurtherEdit_StaysDirty()
    {
        using var tmp = new TempStore();
        var note = new NoteItem { Id = "n1", Title = "T", Content = "c" };
        tmp.Store.SaveNoteFromUi(note);
        // Backdate the upload timestamp so the edit below is guaranteed to be newer.
        tmp.SetUpdatedAt("n1", "2026-01-01T00:00:00.0000000Z");
        var uploadedAt = tmp.Store.GetNoteById("n1")!.UpdatedAtUtc;

        var edited = tmp.Store.GetNoteById("n1")!;
        edited.Content = "changed while uploading";
        tmp.Store.SaveNoteFromUi(edited);

        tmp.Store.MarkNoteSynced("n1", uploadedAt, "file-1", null);

        var after = tmp.Store.GetNoteById("n1")!;
        Assert.True(after.IsDirty);
        Assert.Equal(uploadedAt, after.LastSyncedUtc);
        Assert.Equal("changed while uploading", after.Content);
    }

    [Theory]
    [InlineData("normal.txt", "normal.txt")]
    [InlineData("..\\..\\evil.txt", "evil.txt")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..", "attachment.bin")]
    [InlineData("", "attachment.bin")]
    [InlineData("   ", "attachment.bin")]
    public void SanitizeFileName_StripsPathsAndTraversal(string input, string expected)
    {
        Assert.Equal(expected, LocalStore.SanitizeFileName(input));
    }

    [Fact]
    public void SanitizeFileName_NeverReturnsSeparators()
    {
        var result = LocalStore.SanitizeFileName("a/b\\c:d*e?f.txt");
        Assert.DoesNotContain('/' , result);
        Assert.DoesNotContain('\\', result);
    }

    [Fact]
    public void FullTextSearch_FindsByTitleContentAndTags()
    {
        using var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "Banana bread", Content = "uses ripe bananas", Tags = "recipe, dessert" });
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n2", Title = "Shopping list", Content = "milk, chocolate, bread", Tags = "todo" });
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n3", Title = "Deep thought", Content = "notes about bananas and the universe", Tags = "" });

        Assert.Equal(new[] { "n2" }, Ids(tmp.Store.GetVisibleNotes("chocolate")));
        Assert.Equal(new[] { "n1" }, Ids(tmp.Store.GetVisibleNotes("dessert")));
        Assert.Equal(new[] { "n1", "n3" }.OrderBy(x => x), Ids(tmp.Store.GetVisibleNotes("banana")).OrderBy(x => x));
        Assert.Equal(new[] { "n1" }, Ids(tmp.Store.GetVisibleNotes("banana bread")));
        Assert.Equal(3, tmp.Store.GetVisibleNotes().Count);
        Assert.Equal(3, tmp.Store.GetVisibleNotes("   ").Count);
    }

    [Fact]
    public void FullTextSearch_TracksUpdatesAndDeletes()
    {
        using var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "Banana bread", Content = "ripe bananas", Tags = "dessert" });
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n2", Title = "Chocolate cake", Content = "cocoa", Tags = "dessert" });

        var n1 = tmp.Store.GetNoteById("n1")!;
        n1.Title = "Berry tart";
        n1.Content = "strawberries";
        n1.Tags = "fruit";
        tmp.Store.SaveNoteFromUi(n1);

        Assert.Empty(tmp.Store.GetVisibleNotes("banana"));
        Assert.Equal(new[] { "n1" }, Ids(tmp.Store.GetVisibleNotes("strawberries")));

        tmp.Store.SoftDeleteNote("n2");
        Assert.Empty(tmp.Store.GetVisibleNotes("chocolate"));
        Assert.Equal(new[] { "n1" }, Ids(tmp.Store.GetVisibleNotes("fruit")));
    }

    [Fact]
    public void FullTextSearch_QuotesAndSpecialCharacters_DoNotThrow()
    {
        using var tmp = new TempStore();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "n1", Title = "He said \"hi\"", Content = "100% sure: C++ & C# (notes)", Tags = "misc" });

        tmp.Store.GetVisibleNotes("\"hi\"");
        tmp.Store.GetVisibleNotes("C++");
        tmp.Store.GetVisibleNotes("100%");
        tmp.Store.GetVisibleNotes("NOT");
        tmp.Store.GetVisibleNotes("*");
        Assert.Equal(new[] { "n1" }, Ids(tmp.Store.GetVisibleNotes("hi")));
    }

    private static string[] Ids(List<NoteItem> notes) => notes.Select(n => n.Id).ToArray();
}
