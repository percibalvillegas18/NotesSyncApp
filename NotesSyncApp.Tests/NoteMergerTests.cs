using NotesSyncApp;

namespace NotesSyncApp.Tests;

public class NoteMergerTests
{
    private static NoteItem Local(string title, string content, string tags, string baseTitle, string baseContent, string baseTags) =>
        new()
        {
            Id = "n1",
            Title = title,
            Content = content,
            Tags = tags,
            SyncBase = NoteBaseSnapshot.Serialize(new NoteItem { Title = baseTitle, Content = baseContent, Tags = baseTags })
        };

    private static RemoteNoteDto Remote(string title, string content, string tags) =>
        new() { Id = "n1", Title = title, Content = content, Tags = tags };

    [Fact]
    public void NoBase_FallsBackToConflict()
    {
        var local = new NoteItem { Id = "n1", Title = "T", Content = "x" };
        Assert.False(NoteMerger.TryMerge(local, Remote("T2", "y", ""), out _, out var reason));
        Assert.Contains("base", reason);
    }

    [Fact]
    public void RemoteDeleted_CannotMerge()
    {
        var local = Local("T", "a", "", "T", "a", "");
        var remote = new RemoteNoteDto { Id = "n1", IsDeleted = true, UpdatedAtUtc = "t2" };
        Assert.False(NoteMerger.TryMerge(local, remote, out _, out _));
    }

    [Fact]
    public void NonOverlappingEdits_AreBothKept()
    {
        const string b = "line1\nline2\nline3\nline4\nline5";
        var local = Local("T", "L1\nline2\nline3\nline4\nline5", "", "T", b, "");
        var remote = Remote("T", "line1\nline2\nline3\nline4\nR5", "");

        Assert.True(NoteMerger.TryMerge(local, remote, out var merged, out var reason), reason);
        Assert.Equal("L1\nline2\nline3\nline4\nR5", merged.Content);
    }

    [Fact]
    public void SameLineEditedDifferently_IsConflict()
    {
        const string b = "line1\nline2\nline3";
        var local = Local("T", "line1\nLOCAL\nline3", "", "T", b, "");
        var remote = Remote("T", "line1\nREMOTE\nline3", "");

        Assert.False(NoteMerger.TryMerge(local, remote, out _, out var reason));
        Assert.Contains("content", reason);
    }

    [Fact]
    public void SameEditOnBothSides_MergesOnce()
    {
        const string b = "line1\nline2\nline3";
        var local = Local("T", "line1\nSAME\nline3", "", "T", b, "");
        var remote = Remote("T", "line1\nSAME\nline3", "");

        Assert.True(NoteMerger.TryMerge(local, remote, out var merged, out var reason), reason);
        Assert.Equal("line1\nSAME\nline3", merged.Content);
    }

    [Fact]
    public void InsertionsAtSamePoint_ConflictWhenDifferent()
    {
        var local = Local("T", "LOCAL\na\nb", "", "T", "a\nb", "");
        var remote = Remote("T", "REMOTE\na\nb", "");
        Assert.False(NoteMerger.TryMerge(local, remote, out _, out _));
    }

    [Fact]
    public void InsertionsAtSamePoint_SameText_Merges()
    {
        var local = Local("T", "NEW\na\nb", "", "T", "a\nb", "");
        var remote = Remote("T", "NEW\na\nb", "");
        Assert.True(NoteMerger.TryMerge(local, remote, out var merged, out _));
        Assert.Equal("NEW\na\nb", merged.Content);
    }

    [Fact]
    public void LocalAppend_WithRemoteEditElsewhere_BothKept()
    {
        var local = Local("T", "A\nb\nappended", "", "T", "a\nb", "");
        var remote = Remote("T", "a\nb", "");

        Assert.True(NoteMerger.TryMerge(local, remote, out var merged, out var reason), reason);
        Assert.Equal("A\nb\nappended", merged.Content);
    }

    [Fact]
    public void Title_OneSideChanged_IsTaken()
    {
        var local = Local("Local", "x", "", "Base", "x", "");
        var remote = Remote("Base", "y", "");
        Assert.True(NoteMerger.TryMerge(local, remote, out var merged, out _));
        Assert.Equal("Local", merged.Title);

        var local2 = Local("Base", "x", "", "Base", "x", "");
        var remote2 = Remote("Remote", "y", "");
        Assert.True(NoteMerger.TryMerge(local2, remote2, out var merged2, out _));
        Assert.Equal("Remote", merged2.Title);
    }

    [Fact]
    public void Title_ChangedOnBothSidesDifferently_IsConflict()
    {
        var local = Local("Local", "x", "", "Base", "x", "");
        var remote = Remote("Remote", "x", "");
        Assert.False(NoteMerger.TryMerge(local, remote, out _, out var reason));
        Assert.Contains("title", reason);
    }

    [Fact]
    public void Tags_UnionOfAdditionsAndRemovals()
    {
        var local = Local("T", "x", "work, urgent", "T", "x", "work, home");
        var remote = Remote("T", "x", "work, home, travel");

        Assert.True(NoteMerger.TryMerge(local, remote, out var merged, out var reason), reason);
        Assert.Equal("work, urgent, travel", merged.Tags);
    }

    [Fact]
    public void Tags_AddOnOneSideAndRemoveOnTheOther_BothApply()
    {
        Assert.True(NoteMerger.TryMergeTags("work", "work, urgent", "", out var merged));
        Assert.Equal("urgent", merged);
    }

    [Fact]
    public void LinksDiffer_FallsBackToConflict()
    {
        var local = Local("T", "x", "", "T", "x", "");
        local.Links.Add(new NoteLink { Id = "l1", NoteId = "n1", Title = "a", Url = "https://a" });
        var remote = Remote("T", "x", "");

        Assert.False(NoteMerger.TryMerge(local, remote, out _, out var reason));
        Assert.Contains("links", reason);
    }

    [Fact]
    public void AttachmentsDiffer_FallsBackToConflict()
    {
        var local = Local("T", "x", "", "T", "x", "");
        local.Attachments.Add(new NoteAttachment { Id = "a1", NoteId = "n1", FileName = "f.txt", LocalPath = "f" });
        var remote = Remote("T", "x", "");

        Assert.False(NoteMerger.TryMerge(local, remote, out _, out var reason));
        Assert.Contains("attachments", reason);
    }

    [Fact]
    public void SameLinksOnBothSides_StillMerges()
    {
        var local = Local("T", "local body", "", "T", "base", "");
        local.Links.Add(new NoteLink { Id = "l1", NoteId = "n1", Title = "a", Url = "https://a" });
        var remote = Remote("T", "remote body", "");
        remote.Links.Add(new RemoteLinkDto { Id = "l1", Title = "a", Url = "https://a" });

        // Content differs only on... remote changed the single line; local changed the same line too -> conflict.
        Assert.False(NoteMerger.TryMerge(local, remote, out _, out _));

        // With non-overlapping content changes the shared link list does not block the merge.
        var local2 = Local("T", "LOCAL\nbase line\ntail", "", "T", "base line\ntail", "");
        local2.Links.Add(new NoteLink { Id = "l1", NoteId = "n1", Title = "a", Url = "https://a" });
        var remote2 = Remote("T", "base line\ntail\nremote added", "");
        remote2.Links.Add(new RemoteLinkDto { Id = "l1", Title = "a", Url = "https://a" });
        Assert.True(NoteMerger.TryMerge(local2, remote2, out var merged2, out var reason));
        Assert.Equal("LOCAL\nbase line\ntail\nremote added", merged2.Content);
    }

    [Fact]
    public void CrlfContent_PreservesLineEndings()
    {
        var baseContent = "a\r\nb\r\nc";
        var local = Local("T", "A\r\nb\r\nc", "", "T", baseContent, "");
        var remote = Remote("T", "a\r\nb\r\nC", "");

        Assert.True(NoteMerger.TryMerge(local, remote, out var merged, out var reason), reason);
        Assert.Equal("A\r\nb\r\nC", merged.Content);
    }
}
