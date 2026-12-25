using System.IO;
using System.Text.Json;

namespace NotesSyncApp;

/// <summary>
/// Sync backend that mirrors notes into a plain folder: <c>&lt;root&gt;/Notes/{noteId}.json</c> and
/// <c>&lt;root&gt;/Attachments/{attachmentId}_{fileName}</c>. Useful for syncing through a shared or
/// cloud-synced folder (OneDrive, Dropbox, a USB stick, a network share) and as a test double
/// that behaves like the real remote.
/// </summary>
public sealed class LocalFolderSyncBackend : ISyncBackend
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _root;
    private readonly ISyncLocalStore _store;
    private readonly Action<string> _log;

    public LocalFolderSyncBackend(string rootFolder, ISyncLocalStore store, Action<string>? log = null)
    {
        _root = rootFolder;
        _store = store;
        _log = log ?? (_ => { });
    }

    public string NotesFolder => Path.Combine(_root, "Notes");
    public string AttachmentsFolder => Path.Combine(_root, "Attachments");

    public Task EnsureReadyAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(NotesFolder);
        Directory.CreateDirectory(AttachmentsFolder);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, RemoteNoteRef>> ListNoteFilesAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, RemoteNoteRef>();
        if (!Directory.Exists(NotesFolder))
            return Task.FromResult<IReadOnlyDictionary<string, RemoteNoteRef>>(map);

        foreach (var file in Directory.EnumerateFiles(NotesFolder, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(file);
            var noteId = Path.GetFileNameWithoutExtension(fileName);
            string updated = "";

            try
            {
                var dto = JsonSerializer.Deserialize<RemoteNoteDto>(File.ReadAllText(file));
                if (dto != null)
                {
                    if (!string.IsNullOrEmpty(dto.Id)) noteId = dto.Id;
                    updated = dto.UpdatedAtUtc ?? "";
                }
            }
            catch (JsonException)
            {
                // Unreadable file: keep it listed so the per-note error isolation can report it.
            }

            map[noteId] = new RemoteNoteRef(fileName, updated);
        }

        return Task.FromResult<IReadOnlyDictionary<string, RemoteNoteRef>>(map);
    }

    public Task<RemoteNoteDto?> DownloadNoteAsync(string fileId, CancellationToken ct)
    {
        var path = Path.Combine(NotesFolder, Path.GetFileName(fileId));
        if (!File.Exists(path))
            return Task.FromResult<RemoteNoteDto?>(null);

        var json = File.ReadAllText(path);
        return Task.FromResult(JsonSerializer.Deserialize<RemoteNoteDto>(json));
    }

    public Task<string> UploadNoteAsync(NoteItem note, string? existingFileId, CancellationToken ct)
    {
        Directory.CreateDirectory(NotesFolder);
        Directory.CreateDirectory(AttachmentsFolder);

        if (!note.IsDeleted)
        {
            foreach (var att in note.Attachments)
            {
                if (!string.IsNullOrEmpty(att.DriveFileId) || !File.Exists(att.LocalPath))
                    continue;

                var remoteName = $"{att.Id}_{LocalStore.SanitizeFileName(att.FileName)}";
                var remotePath = Path.Combine(AttachmentsFolder, remoteName);
                File.Copy(att.LocalPath, remotePath, overwrite: true);

                att.DriveFileId = remoteName;
                _store.UpdateAttachmentDriveInfo(att.Id, att.DriveFileId, null);
                _log($"Uploaded attachment: {att.FileName}");
            }
        }

        var dto = RemoteDtoFactory.ToRemoteDto(note);
        var fileName = string.IsNullOrEmpty(existingFileId) ? $"{note.Id}.json" : Path.GetFileName(existingFileId);
        var destination = Path.Combine(NotesFolder, fileName);
        var tempPath = destination + ".tmp";

        File.WriteAllText(tempPath, JsonSerializer.Serialize(dto, JsonOptions));
        File.Move(tempPath, destination, overwrite: true);

        _log(note.IsDeleted ? $"Uploaded deletion: {note.DisplayTitle}" : $"Uploaded note: {note.DisplayTitle}");
        return Task.FromResult(fileName);
    }

    public Task DownloadAttachmentAsync(string fileId, string destinationPath, CancellationToken ct)
    {
        var source = Path.Combine(AttachmentsFolder, Path.GetFileName(fileId));
        if (!File.Exists(source))
            throw new FileNotFoundException("Attachment not found in the sync folder.", source);

        var tempPath = destinationPath + ".tmp";
        File.Copy(source, tempPath, overwrite: true);
        File.Move(tempPath, destinationPath, overwrite: true);
        return Task.CompletedTask;
    }

    /// <summary>Folder contents can change at any time and cannot be queried cheaply, so always reconcile.</summary>
    public Task<bool> HasRemoteChangesAsync(CancellationToken ct) => Task.FromResult(true);

    public void ResetChangeCursor()
    {
    }
}
