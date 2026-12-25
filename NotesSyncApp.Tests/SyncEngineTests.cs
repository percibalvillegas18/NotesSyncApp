using Microsoft.Data.Sqlite;
using NotesSyncApp;

namespace NotesSyncApp.Tests;

/// <summary>In-memory remote used to drive <see cref="SyncEngine"/> without any network.</summary>
internal sealed class FakeBackend : ISyncBackend
{
    public Dictionary<string, RemoteNoteDto> Notes { get; } = new();
    public Dictionary<string, byte[]> Attachments { get; } = new();
    public bool HasChanges { get; set; } = true;
    public int ListCalls { get; private set; }
    public int UploadCalls { get; private set; }
    public int DownloadCalls { get; private set; }
    public int ResetCalls { get; private set; }
    public Func<NoteItem, bool> FailUploadFor { get; set; } = _ => false;

    public void Put(RemoteNoteDto dto) => Notes[dto.Id + ".json"] = dto;

    public RemoteNoteDto? Get(string noteId) => Notes.TryGetValue(noteId + ".json", out var d) ? d : null;

    public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyDictionary<string, RemoteNoteRef>> ListNoteFilesAsync(CancellationToken ct)
    {
        ListCalls++;
        IReadOnlyDictionary<string, RemoteNoteRef> map = Notes.ToDictionary(
            kvp => kvp.Value.Id,
            kvp => new RemoteNoteRef(kvp.Key, kvp.Value.UpdatedAtUtc));
        return Task.FromResult(map);
    }

    public Task<RemoteNoteDto?> DownloadNoteAsync(string fileId, CancellationToken ct)
    {
        DownloadCalls++;
        return Task.FromResult(Notes.TryGetValue(fileId, out var dto) ? dto : null);
    }

    public Task<string> UploadNoteAsync(NoteItem note, string? existingFileId, CancellationToken ct)
    {
        UploadCalls++;
        if (FailUploadFor(note)) throw new IOException("simulated upload failure");

        foreach (var att in note.Attachments.Where(a => string.IsNullOrEmpty(a.DriveFileId)))
            att.DriveFileId = "att-" + att.Id;

        var fileId = existingFileId ?? note.Id + ".json";
        Notes[fileId] = RemoteDtoFactory.ToRemoteDto(note);
        return Task.FromResult(fileId);
    }

    public Task DownloadAttachmentAsync(string fileId, string destinationPath, CancellationToken ct)
    {
        if (!Attachments.TryGetValue(fileId, out var bytes))
            throw new FileNotFoundException("attachment not found", fileId);
        File.WriteAllBytes(destinationPath, bytes);
        return Task.CompletedTask;
    }

    public Task<bool> HasRemoteChangesAsync(CancellationToken ct) => Task.FromResult(HasChanges);

    public void ResetChangeCursor() => ResetCalls++;
}

public sealed class TempStore : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "nsa-tests-" + Guid.NewGuid().ToString("N"));
    public LocalStore Store { get; }

    public TempStore()
    {
        Store = new LocalStore(Dir);
    }

    /// <summary>
    /// Overwrites the stored timestamp of a note. Tests use this to simulate a save that happened
    /// earlier or later without depending on the clock resolution of the machine (on Windows
    /// DateTime.UtcNow only advances in ~15.6 ms steps, so two quick saves can share a timestamp).
    /// </summary>
    public void SetUpdatedAt(string noteId, string updatedAtUtc)
    {
        using var conn = new SqliteConnection($"Data Source={Store.DbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Notes SET UpdatedAtUtc = $t WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$t", updatedAtUtc);
        cmd.Parameters.AddWithValue("$id", noteId);
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Dir, recursive: true);
        }
        catch { }
    }
}

public class SyncEngineTests
{
    private const string T0 = "2026-01-01T00:00:00.0000000Z";
    private const string T1 = "2026-01-02T00:00:00.0000000Z";

    private static NoteItem SeedSynced(LocalStore store, FakeBackend backend, string id, string content, string tags = "")
    {
        var note = new NoteItem
        {
            Id = id,
            Title = "Note " + id,
            Content = content,
            Tags = tags,
            UpdatedAtUtc = T0,
            LastSyncedUtc = T0,
            IsDirty = false,
            DriveFileId = id + ".json",
            SyncBase = NoteBaseSnapshot.Serialize(new NoteItem { Title = "Note " + id, Content = content, Tags = tags })
        };
        store.SaveNoteFromSync(note);
        backend.Put(new RemoteNoteDto { Id = id, Title = note.Title, Content = content, Tags = tags, UpdatedAtUtc = T0 });
        return note;
    }

    [Fact]
    public async Task PushOnly_UploadsDirtyNoteAndMarksItClean()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "p1", Title = "New", Content = "hello" });

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.True(outcome.PushedChanges);
        Assert.False(outcome.PulledChanges);
        Assert.Equal(0, outcome.FailedNotes);
        Assert.Equal(1, backend.UploadCalls);

        var remote = backend.Get("p1");
        Assert.NotNull(remote);
        Assert.Equal("hello", remote!.Content);

        var local = tmp.Store.GetNoteById("p1")!;
        Assert.False(local.IsDirty);
        Assert.Equal(local.UpdatedAtUtc, local.LastSyncedUtc);
        Assert.NotNull(local.SyncBase);
        Assert.False(tmp.Store.HasPendingLocalChanges());

        // A second run has nothing to do.
        var second = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);
        Assert.False(second.PushedChanges);
        Assert.False(second.PulledChanges);
        Assert.Equal(1, backend.UploadCalls);
    }

    [Fact]
    public async Task PullOnly_DownloadsNewRemoteNote()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        backend.Put(new RemoteNoteDto { Id = "r1", Title = "Remote", Content = "from drive", Tags = "a, b", UpdatedAtUtc = T0 });

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.True(outcome.PulledChanges);
        Assert.False(outcome.PushedChanges);

        var local = tmp.Store.GetNoteById("r1");
        Assert.NotNull(local);
        Assert.Equal("from drive", local!.Content);
        Assert.False(local.IsDirty);
        Assert.Equal(T0, local.LastSyncedUtc);
        Assert.NotNull(local.SyncBase);
    }

    [Fact]
    public async Task PullOnly_UpdatesCleanLocalNoteWhenRemoteChanged()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        SeedSynced(tmp.Store, backend, "n1", "old body");
        backend.Get("n1")!.Content = "new body";
        backend.Get("n1")!.UpdatedAtUtc = T1;

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.True(outcome.PulledChanges);
        Assert.False(outcome.PushedChanges);
        var local = tmp.Store.GetNoteById("n1")!;
        Assert.Equal("new body", local.Content);
        Assert.Equal(T1, local.LastSyncedUtc);
        Assert.False(local.IsDirty);
    }

    [Fact]
    public async Task BothChanged_NonOverlapping_IsThreeWayMergedAndPushed()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        SeedSynced(tmp.Store, backend, "n1", "line1\nline2\nline3");

        var local = tmp.Store.GetNoteById("n1")!;
        local.Content = "LOCAL1\nline2\nline3";
        tmp.Store.SaveNoteFromUi(local);
        var editedUtc = DateTimeOffset.Parse(tmp.Store.GetNoteById("n1")!.UpdatedAtUtc);

        var remote = backend.Get("n1")!;
        remote.Content = "line1\nline2\nREMOTE3";
        remote.UpdatedAtUtc = T1;

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.Equal(1, outcome.MergedNotes);
        Assert.True(outcome.PushedChanges);
        Assert.True(outcome.PulledChanges);
        Assert.Equal(0, outcome.FailedNotes);
        Assert.Equal("LOCAL1\nline2\nREMOTE3", backend.Get("n1")!.Content);

        var merged = tmp.Store.GetNoteById("n1")!;
        Assert.Equal("LOCAL1\nline2\nREMOTE3", merged.Content);
        Assert.False(merged.IsDirty);
        Assert.Equal(merged.UpdatedAtUtc, merged.LastSyncedUtc);
        Assert.Contains("LOCAL1", NoteBaseSnapshot.TryParse(merged.SyncBase)!.Content);
        Assert.True(DateTimeOffset.Parse(merged.UpdatedAtUtc) > editedUtc);

        // No conflict copy was created.
        Assert.Empty(tmp.Store.GetConflictCopies());
    }

    [Fact]
    public async Task BothChanged_SameLine_IsThreeWayMergedWhenIdentical()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        SeedSynced(tmp.Store, backend, "n1", "a\nb");

        var local = tmp.Store.GetNoteById("n1")!;
        local.Content = "SAME\nb";
        tmp.Store.SaveNoteFromUi(local);
        var remote = backend.Get("n1")!;
        remote.Content = "SAME\nb";
        remote.UpdatedAtUtc = T1;

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.Equal(1, outcome.MergedNotes);
        Assert.Equal("SAME\nb", tmp.Store.GetNoteById("n1")!.Content);
        Assert.Empty(tmp.Store.GetConflictCopies());
    }

    [Fact]
    public async Task BothChanged_ConflictingLine_CreatesConflictCopyAndTakesRemote()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        SeedSynced(tmp.Store, backend, "n1", "line1\nline2");

        var local = tmp.Store.GetNoteById("n1")!;
        local.Content = "LOCAL\nline2";
        tmp.Store.SaveNoteFromUi(local);

        var remote = backend.Get("n1")!;
        remote.Content = "REMOTE\nline2";
        remote.UpdatedAtUtc = T1;

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.Equal(0, outcome.MergedNotes);
        Assert.True(outcome.PulledChanges);
        Assert.True(outcome.PushedChanges);

        // The original now holds the remote version.
        var original = tmp.Store.GetNoteById("n1")!;
        Assert.Equal("REMOTE\nline2", original.Content);
        Assert.False(original.IsDirty);

        // The local version was preserved as a conflict copy and uploaded.
        var copies = tmp.Store.GetConflictCopies();
        Assert.Single(copies);
        Assert.Equal("LOCAL\nline2", copies[0].Content);
        Assert.Equal("n1", copies[0].ConflictOf);
        Assert.NotNull(backend.Get(copies[0].Id));
        Assert.Equal("n1", backend.Get(copies[0].Id)!.ConflictOf);
    }

    [Fact]
    public async Task PerNoteFailure_DoesNotBlockOtherNotes()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "bad", Title = "Bad", Content = "x" });
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "good", Title = "Good", Content = "y" });
        backend.FailUploadFor = n => n.Id == "bad";

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.Equal(1, outcome.FailedNotes);
        Assert.Single(outcome.Errors);
        Assert.True(outcome.PushedChanges);
        Assert.Null(backend.Get("bad"));
        Assert.NotNull(backend.Get("good"));
        Assert.True(tmp.Store.GetNoteById("bad")!.IsDirty);
        Assert.False(tmp.Store.GetNoteById("good")!.IsDirty);
    }

    [Fact]
    public async Task PerNoteFailure_OnDownload_IsIsolated()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend { HasChanges = true };
        backend.Put(new RemoteNoteDto { Id = "ok", Title = "OK", Content = "fine", UpdatedAtUtc = T0 });
        backend.Put(new RemoteNoteDto
        {
            Id = "broken",
            Title = "Broken",
            Content = "x",
            UpdatedAtUtc = T0,
            Attachments = new List<RemoteAttachmentDto> { new() { Id = "a1", FileName = "missing.bin", DriveFileId = "no-such-attachment" } }
        });

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        // Missing attachments are tolerated (note still imports), so nothing fails here.
        Assert.Equal(0, outcome.FailedNotes);
        Assert.NotNull(tmp.Store.GetNoteById("ok"));
        Assert.NotNull(tmp.Store.GetNoteById("broken"));
    }

    [Fact]
    public async Task PeriodicPoll_WhenCleanAndNoRemoteChanges_SkipsListing()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend { HasChanges = false };
        SeedSynced(tmp.Store, backend, "n1", "body");

        var engine = new SyncEngine(tmp.Store, backend);
        var outcome = await engine.RunAsync(isPeriodicPoll: true, CancellationToken.None);

        Assert.True(outcome.SkippedAsUpToDate);
        Assert.Equal(0, backend.ListCalls);

        // Once something happened remotely, the poll lists and reconciles.
        backend.HasChanges = true;
        await engine.RunAsync(isPeriodicPoll: true, CancellationToken.None);
        Assert.Equal(1, backend.ListCalls);

        // A local pending change always reconciles, even if the remote says "nothing new".
        backend.HasChanges = false;
        var local = tmp.Store.GetNoteById("n1")!;
        local.Content = "edited";
        tmp.Store.SaveNoteFromUi(local);
        await engine.RunAsync(isPeriodicPoll: true, CancellationToken.None);
        Assert.Equal(2, backend.ListCalls);
        Assert.Equal("edited", backend.Get("n1")!.Content);
    }

    [Fact]
    public async Task LocalDelete_IsPushedAsTombstone()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        SeedSynced(tmp.Store, backend, "n1", "body");

        tmp.Store.SoftDeleteNote("n1");
        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.True(outcome.PushedChanges);
        Assert.True(backend.Get("n1")!.IsDeleted);
        Assert.False(tmp.Store.GetNoteById("n1")!.IsDirty);
    }

    [Fact]
    public async Task RemoteDelete_IsPulledAndHidesNote()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        SeedSynced(tmp.Store, backend, "n1", "body");

        var remote = backend.Get("n1")!;
        remote.IsDeleted = true;
        remote.Content = "";
        remote.UpdatedAtUtc = T1;

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.False(outcome.PushedChanges);
        Assert.True(tmp.Store.GetNoteById("n1")!.IsDeleted);
        Assert.DoesNotContain(tmp.Store.GetVisibleNotes(), n => n.Id == "n1");
    }

    [Fact]
    public async Task RestoredTrashNote_IsUploadedAgain_EvenIfRemoteWasDeletedMeanwhile()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        SeedSynced(tmp.Store, backend, "n1", "important body");

        // Another device deleted the note a few minutes ago...
        var remote = backend.Get("n1")!;
        remote.IsDeleted = true;
        remote.Content = "";
        remote.UpdatedAtUtc = DateTime.UtcNow.AddMinutes(-5).ToString("O");

        // ...while this device deleted and restored it just now (so the restore is newer).
        tmp.Store.SoftDeleteNote("n1");
        Assert.True(tmp.Store.RestoreNote("n1"));

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.True(outcome.PushedChanges);
        Assert.Equal(0, outcome.FailedNotes);
        Assert.False(backend.Get("n1")!.IsDeleted);
        Assert.Equal("important body", backend.Get("n1")!.Content);

        var local = tmp.Store.GetNoteById("n1")!;
        Assert.False(local.IsDeleted);
        Assert.False(local.IsDirty);
        Assert.Empty(tmp.Store.GetConflictCopies());
    }

    [Fact]
    public async Task RemoteDeleteNewerThanLocalEdit_WinsAndKeepsLocalEditAsConflictCopy()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        SeedSynced(tmp.Store, backend, "n1", "body");

        var local = tmp.Store.GetNoteById("n1")!;
        local.Content = "edited on this device";
        tmp.Store.SaveNoteFromUi(local);

        // The remote deletion happened after the local edit.
        var remote = backend.Get("n1")!;
        remote.IsDeleted = true;
        remote.Content = "";
        remote.UpdatedAtUtc = DateTime.UtcNow.AddDays(1).ToString("O");

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        Assert.True(outcome.PushedChanges);
        Assert.True(tmp.Store.GetNoteById("n1")!.IsDeleted);
        Assert.True(backend.Get("n1")!.IsDeleted);

        var copy = Assert.Single(tmp.Store.GetConflictCopies());
        Assert.Equal("edited on this device", copy.Content);
        Assert.Equal("n1", copy.ConflictOf);
        Assert.NotNull(backend.Get(copy.Id));
    }

    [Fact]
    public async Task LocalDeleteVsRemoteEdit_RemoteVersionWinsWithoutConflictCopy()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        SeedSynced(tmp.Store, backend, "n1", "body");

        tmp.Store.SoftDeleteNote("n1");

        var remote = backend.Get("n1")!;
        remote.Content = "edited on another device";
        remote.UpdatedAtUtc = DateTime.UtcNow.AddMinutes(-5).ToString("O");

        var outcome = await new SyncEngine(tmp.Store, backend).RunAsync(false, CancellationToken.None);

        var local = tmp.Store.GetNoteById("n1")!;
        Assert.False(local.IsDeleted);
        Assert.Equal("edited on another device", local.Content);
        Assert.False(local.IsDirty);
        Assert.Empty(tmp.Store.GetConflictCopies());
        Assert.Equal(0, backend.UploadCalls);
        Assert.True(outcome.PulledChanges);
    }

    [Fact]
    public async Task Cancellation_IsRethrown()
    {
        using var tmp = new TempStore();
        var backend = new FakeBackend();
        tmp.Store.SaveNoteFromUi(new NoteItem { Id = "p1", Title = "New", Content = "hello" });

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new SyncEngine(tmp.Store, backend).RunAsync(false, cts.Token));
        Assert.Equal(0, backend.UploadCalls);
    }
}

public class LocalFolderBackendTests
{
    [Fact]
    public async Task TwoStores_RoundTripNoteAndAttachment()
    {
        using var storeA = new TempStore();
        using var storeB = new TempStore();
        var shareDir = Path.Combine(Path.GetTempPath(), "nsa-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(shareDir);

        try
        {
            var sourceFile = Path.Combine(shareDir, "source-attachment.txt");
            File.WriteAllText(sourceFile, "attachment-content-123");

            var note = new NoteItem { Id = "n1", Title = "Shared", Content = "hello folder", Tags = "alpha" };
            note.Attachments.Add(new NoteAttachment
            {
                Id = "a1",
                NoteId = "n1",
                FileName = "my file.txt",
                LocalPath = sourceFile
            });
            storeA.Store.SaveNoteFromUi(note);

            var backendA = new LocalFolderSyncBackend(shareDir, storeA.Store);
            await new SyncEngine(storeA.Store, backendA).RunAsync(false, CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(shareDir, "Notes", "n1.json")));
            Assert.Single(Directory.GetFiles(Path.Combine(shareDir, "Attachments")));

            var backendB = new LocalFolderSyncBackend(shareDir, storeB.Store);
            var outcomeB = await new SyncEngine(storeB.Store, backendB).RunAsync(false, CancellationToken.None);

            Assert.True(outcomeB.PulledChanges);
            var noteB = storeB.Store.GetNoteById("n1")!;
            Assert.Equal("hello folder", noteB.Content);
            Assert.Equal("alpha", noteB.Tags);
            Assert.False(noteB.IsDirty);
            var attB = Assert.Single(noteB.Attachments);
            Assert.Equal("my file.txt", attB.FileName);
            Assert.True(File.Exists(attB.LocalPath));
            Assert.Equal("attachment-content-123", File.ReadAllText(attB.LocalPath));

            // Edit in B, push, then pull into A.
            noteB.Content = "edited in B";
            storeB.Store.SaveNoteFromUi(noteB);
            await new SyncEngine(storeB.Store, backendB).RunAsync(false, CancellationToken.None);
            var outcomeA = await new SyncEngine(storeA.Store, backendA).RunAsync(false, CancellationToken.None);

            Assert.True(outcomeA.PulledChanges);
            Assert.Equal("edited in B", storeA.Store.GetNoteById("n1")!.Content);
        }
        finally
        {
            try { Directory.Delete(shareDir, recursive: true); } catch { }
        }
    }
}
