namespace NotesSyncApp;

public class NoteItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public string? LastSyncedUtc { get; set; }
    public bool IsDirty { get; set; } = true;
    public bool IsDeleted { get; set; }
    public string? DriveFileId { get; set; }
    public string Tags { get; set; } = "";
    public string? ConflictOf { get; set; }

    public List<NoteLink> Links { get; set; } = new();
    public List<NoteAttachment> Attachments { get; set; } = new();

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? "Untitled Note" : Title;

    public string DisplayUpdated =>
        DateTimeOffset.TryParse(UpdatedAtUtc, out var dto)
            ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : "";

    public List<string> TagList =>
        Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    public string DisplayTags => string.IsNullOrWhiteSpace(Tags) ? "" : $"Tags: {Tags}";

    public bool IsConflict => !string.IsNullOrEmpty(ConflictOf);
    public string ConflictBadge => IsConflict ? "[CONFLICT COPY]" : "";

    public static string NormalizeTags(string? raw) =>
        string.Join(", ", (raw ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase));
}

public class NoteLink
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string NoteId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Url : $"{Title} ({Url})";
}

public class NoteAttachment
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string NoteId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public string? DriveFileId { get; set; }
    public string? WebViewLink { get; set; }

    public string SyncBadge => string.IsNullOrEmpty(DriveFileId) ? "[Pending Sync]" : "[Synced]";
}

public class RemoteNoteDto
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public bool IsDeleted { get; set; }
    public string Tags { get; set; } = "";
    public string? ConflictOf { get; set; }
    public List<RemoteLinkDto> Links { get; set; } = new();
    public List<RemoteAttachmentDto> Attachments { get; set; } = new();
}

public class RemoteLinkDto
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
}

public class RemoteAttachmentDto
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string? DriveFileId { get; set; }
    public string? WebViewLink { get; set; }
}

public record TransferProgress(string FileName, long BytesDone, long TotalBytes, bool Completed);