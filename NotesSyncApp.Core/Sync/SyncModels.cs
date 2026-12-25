namespace NotesSyncApp;

/// <summary>A note file as seen on the remote side (Drive file id or local file name + its version stamp).</summary>
public sealed record RemoteNoteRef(string FileId, string UpdatedAtUtc);

/// <summary>Why a sync run failed, so the UI can react appropriately.</summary>
public enum SyncFailureKind
{
    None,
    /// <summary>Network unreachable, timeout or server error - keep retrying.</summary>
    Offline,
    /// <summary>Sign-in expired or access revoked - the user must connect again.</summary>
    Auth,
    /// <summary>Rate limit / quota exceeded - retry later with a slower pace.</summary>
    Quota,
    Unknown
}

/// <summary>Maps HTTP / network failures to a <see cref="SyncFailureKind"/> using stable, testable rules.</summary>
public static class SyncFailureClassifier
{
    public static SyncFailureKind Classify(int? httpStatus, string? errorText, Exception? exception = null)
    {
        if (httpStatus is int code)
        {
            if (code == 401) return SyncFailureKind.Auth;
            if (code == 403)
            {
                // Drive reports rate limiting and quota exhaustion as 403 with a specific reason.
                var text = errorText ?? "";
                bool quota = text.Contains("rateLimit", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("quota", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("dailyLimit", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("userRateLimit", StringComparison.OrdinalIgnoreCase);
                return quota ? SyncFailureKind.Quota : SyncFailureKind.Auth;
            }
            if (code == 429) return SyncFailureKind.Quota;
            if (code >= 500) return SyncFailureKind.Offline;
        }

        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException or System.Net.WebException or TaskCanceledException)
                return SyncFailureKind.Offline;
        }

        return SyncFailureKind.Unknown;
    }
}

/// <summary>What the sync engine needs from local storage (implemented by <see cref="LocalStore"/>).</summary>
public interface ISyncLocalStore
{
    string AttachmentsPath { get; }
    List<NoteItem> GetAllNotesForSync();
    NoteItem? GetNoteById(string id);
    void SaveNoteFromSync(NoteItem note);
    void MarkNoteSynced(string noteId, string uploadedUpdatedAtUtc, string driveFileId, string? syncBase);
    bool HasPendingLocalChanges();
    void UpdateAttachmentDriveInfo(string attachmentId, string driveFileId, string? webViewLink);
}

/// <summary>What the sync engine needs from a remote (Google Drive, a shared folder, a fake in tests...).</summary>
public interface ISyncBackend
{
    Task EnsureReadyAsync(CancellationToken ct);

    /// <summary>All note files on the remote, keyed by note id.</summary>
    Task<IReadOnlyDictionary<string, RemoteNoteRef>> ListNoteFilesAsync(CancellationToken ct);

    Task<RemoteNoteDto?> DownloadNoteAsync(string fileId, CancellationToken ct);

    /// <summary>Uploads the note (and any not-yet-uploaded attachments) and returns the remote file id.</summary>
    Task<string> UploadNoteAsync(NoteItem note, string? existingFileId, CancellationToken ct);

    Task DownloadAttachmentAsync(string fileId, string destinationPath, CancellationToken ct);

    /// <summary>Cheap check used by background polls; true = a full reconcile is needed.</summary>
    Task<bool> HasRemoteChangesAsync(CancellationToken ct);

    /// <summary>Forgets any change-feed cursor so the next poll reconciles from scratch.</summary>
    void ResetChangeCursor();
}

/// <summary>Result of one engine run (backend-agnostic).</summary>
public sealed class SyncOutcome
{
    public bool SkippedAsUpToDate { get; set; }
    public bool PulledChanges { get; set; }
    public bool PushedChanges { get; set; }
    public int MergedNotes { get; set; }
    public int FailedNotes { get; set; }
    public List<string> Errors { get; } = new();

    public bool AnyChanges => PulledChanges || PushedChanges || MergedNotes > 0;
}

public static class RemoteDtoFactory
{
    /// <summary>The wire format of a note. Deleted notes carry no content/links/attachments.</summary>
    public static RemoteNoteDto ToRemoteDto(NoteItem note) => new()
    {
        Id = note.Id,
        Title = note.Title,
        Content = note.IsDeleted ? "" : note.Content,
        UpdatedAtUtc = note.UpdatedAtUtc,
        IsDeleted = note.IsDeleted,
        Tags = note.IsDeleted ? "" : note.Tags,
        ConflictOf = note.IsDeleted ? null : note.ConflictOf,
        Links = note.IsDeleted
            ? new List<RemoteLinkDto>()
            : note.Links.Select(l => new RemoteLinkDto { Id = l.Id, Title = l.Title, Url = l.Url }).ToList(),
        Attachments = note.IsDeleted
            ? new List<RemoteAttachmentDto>()
            : note.Attachments.Select(a => new RemoteAttachmentDto
            {
                Id = a.Id,
                FileName = a.FileName,
                DriveFileId = a.DriveFileId,
                WebViewLink = a.WebViewLink
            }).ToList()
    };
}
