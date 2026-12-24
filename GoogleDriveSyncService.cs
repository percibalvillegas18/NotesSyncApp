using System.IO;
using System.Text;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Download;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Upload;
using Google.Apis.Util.Store;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace NotesSyncApp;

public class SyncResult
{
    public bool Success { get; set; }
    public bool PulledChanges { get; set; }
    public string Message { get; set; } = "";
}

public class GoogleDriveSyncService
{
    private const string RootFolderName = "My Notes App";
    private const string NotesFolderName = "Notes";
    private const string AttachmentsFolderName = "Attachments";
    private const string UpdatedPropKey = "noteUpdatedUtc";

    private readonly LocalStore _store;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private DriveService? _drive;
    private string? _notesFolderId;
    private string? _attachmentsFolderId;

    public bool IsConnected => _drive != null;

    public event Action<TransferProgress>? TransferProgressChanged;

    public GoogleDriveSyncService(LocalStore store)
    {
        _store = store;
    }

    public static string? FindCredentialsFile()
    {
        var exeDirCreds = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "credentials.json");
        if (File.Exists(exeDirCreds)) return exeDirCreds;
        if (File.Exists(LocalStore.SavedCredentialsPath)) return LocalStore.SavedCredentialsPath;
        return null;
    }

    public bool HasSavedLoginToken()
    {
        return _store.GetSetting("GoogleConnected") == "true"
            && Directory.Exists(LocalStore.TokenFolder)
            && Directory.GetFiles(LocalStore.TokenFolder).Length > 0
            && FindCredentialsFile() != null;
    }

    public async Task ConnectAsync(string credentialsPath, CancellationToken ct = default)
    {
        using var stream = new FileStream(credentialsPath, FileMode.Open, FileAccess.Read);
        var secrets = GoogleClientSecrets.FromStream(stream).Secrets;

        var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            secrets,
            new[] { DriveService.Scope.DriveFile },
            "user",
            ct,
            new FileDataStore(LocalStore.TokenFolder, true));

        _drive = new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = RootFolderName
        });

        _store.SetSetting("GoogleConnected", "true");
    }

    public void Disconnect()
    {
        _drive?.Dispose();
        _drive = null;
        _notesFolderId = null;
        _attachmentsFolderId = null;
        _store.SetSetting("GoogleConnected", null);

        try
        {
            if (Directory.Exists(LocalStore.TokenFolder))
                Directory.Delete(LocalStore.TokenFolder, recursive: true);
        }
        catch { }
    }

    private async Task EnsureDriveFoldersAsync(CancellationToken ct)
    {
        if (_drive == null) throw new InvalidOperationException("Not connected to Google Drive.");
        if (!string.IsNullOrEmpty(_notesFolderId) && !string.IsNullOrEmpty(_attachmentsFolderId))
            return;

        var rootId = await FindOrCreateFolderAsync(RootFolderName, parentId: null, ct);
        _notesFolderId = await FindOrCreateFolderAsync(NotesFolderName, rootId, ct);
        _attachmentsFolderId = await FindOrCreateFolderAsync(AttachmentsFolderName, rootId, ct);
    }

    private async Task<string> FindOrCreateFolderAsync(string folderName, string? parentId, CancellationToken ct)
    {
        var listReq = _drive!.Files.List();
        var parentClause = parentId != null ? $" and '{parentId}' in parents" : "";
        listReq.Q = $"name = '{folderName}' and mimeType = 'application/vnd.google-apps.folder' and trashed = false{parentClause}";
        listReq.Fields = "files(id, name)";
        listReq.Spaces = "drive";

        var existing = await listReq.ExecuteAsync(ct);
        if (existing.Files != null && existing.Files.Count > 0)
            return existing.Files[0].Id;

        var folderMeta = new DriveFile
        {
            Name = folderName,
            MimeType = "application/vnd.google-apps.folder",
            Parents = parentId != null ? new List<string> { parentId } : null
        };

        var createReq = _drive.Files.Create(folderMeta);
        createReq.Fields = "id";
        var created = await createReq.ExecuteAsync(ct);
        ActivityLog.Write($"Created Drive folder: {folderName}");
        return created.Id;
    }

    public async Task<SyncResult> SyncNowAsync(CancellationToken ct = default)
    {
        if (_drive == null)
            return new SyncResult { Success = false, Message = "Not connected" };

        if (!await _syncLock.WaitAsync(0, ct))
            return new SyncResult { Success = true, Message = "Sync already running..." };

        try
        {
            await EnsureDriveFoldersAsync(ct);

            bool pulledAny = false;
            var remoteFiles = await ListRemoteNoteFilesAsync(ct);
            var localNotes = _store.GetAllNotesForSync().ToDictionary(n => n.Id, n => n);

            foreach (var local in localNotes.Values)
            {
                if (remoteFiles.TryGetValue(local.Id, out var remoteFile))
                {
                    string? remoteUpdatedUtc = null;
                    remoteFile.AppProperties?.TryGetValue(UpdatedPropKey, out remoteUpdatedUtc);

                    bool remoteChanged = remoteUpdatedUtc == null || remoteUpdatedUtc != local.LastSyncedUtc;

                    if (!local.IsDirty && !remoteChanged)
                        continue;

                    if (local.IsDirty && !remoteChanged)
                    {
                        await PushNoteToDriveAsync(local, remoteFile.Id, ct);
                    }
                    else if (!local.IsDirty && remoteChanged)
                    {
                        await PullNoteFromDriveAsync(remoteFile.Id, local.UpdatedAtUtc, ct);
                        pulledAny = true;
                    }
                    else
                    {
                        if (!local.IsDeleted)
                        {
                            var conflictCopy = CreateConflictCopy(local);
                            _store.SaveNoteFromSync(conflictCopy);
                            ActivityLog.Write($"Conflict detected: {local.DisplayTitle}");
                            await PushNoteToDriveAsync(conflictCopy, existingDriveFileId: null, ct);
                        }

                        await PullNoteFromDriveAsync(remoteFile.Id, local.UpdatedAtUtc, ct);
                        pulledAny = true;
                    }
                }
                else if (!local.IsDeleted)
                {
                    await PushNoteToDriveAsync(local, existingDriveFileId: null, ct);
                }
            }

            foreach (var kvp in remoteFiles)
            {
                if (localNotes.ContainsKey(kvp.Key)) continue;

                bool addedVisible = await PullNoteFromDriveAsync(kvp.Value.Id, expectedUtc: null, ct);
                if (addedVisible) pulledAny = true;
            }

            return new SyncResult
            {
                Success = true,
                PulledChanges = pulledAny,
                Message = $"Synced {DateTime.Now:HH:mm:ss}"
            };
        }
        catch (Exception ex)
        {
            ActivityLog.Write($"Sync ERROR: {ex.Message}");
            return new SyncResult
            {
                Success = false,
                Message = $"Sync paused (offline or error): {ex.Message}"
            };
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task<Dictionary<string, DriveFile>> ListRemoteNoteFilesAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, DriveFile>();
        string? pageToken = null;

        do
        {
            var req = _drive!.Files.List();
            req.Q = $"'{_notesFolderId}' in parents and trashed = false";
            req.Fields = "nextPageToken, files(id, name, appProperties)";
            req.PageSize = 200;
            req.PageToken = pageToken;

            var res = await req.ExecuteAsync(ct);
            if (res.Files != null)
            {
                foreach (var f in res.Files)
                {
                    if (f.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        map[Path.GetFileNameWithoutExtension(f.Name)] = f;
                }
            }
            pageToken = res.NextPageToken;
        } while (!string.IsNullOrEmpty(pageToken));

        return map;
    }

    private async Task PushNoteToDriveAsync(NoteItem note, string? existingDriveFileId, CancellationToken ct)
    {
        if (!note.IsDeleted)
        {
            foreach (var att in note.Attachments)
            {
                if (!string.IsNullOrEmpty(att.DriveFileId) || !File.Exists(att.LocalPath))
                    continue;

                using var fileStream = new FileStream(att.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                long total = fileStream.Length;

                var attMeta = new DriveFile
                {
                    Name = $"{att.Id}_{att.FileName}",
                    Parents = new List<string> { _attachmentsFolderId! }
                };

                var uploadReq = _drive!.Files.Create(attMeta, fileStream, "application/octet-stream");
                uploadReq.Fields = "id, webViewLink";
                uploadReq.ChunkSize = 2 * 1024 * 1024;

                uploadReq.ProgressChanged += p =>
                    TransferProgressChanged?.Invoke(new TransferProgress(att.FileName, p.BytesSent, total, Completed: false));

                var progress = await uploadReq.UploadAsync(ct);
                if (progress.Status != UploadStatus.Completed)
                    throw progress.Exception ?? new IOException($"Failed uploading attachment {att.FileName}");

                att.DriveFileId = uploadReq.ResponseBody.Id;
                att.WebViewLink = uploadReq.ResponseBody.WebViewLink;
                _store.UpdateAttachmentDriveInfo(att.Id, att.DriveFileId, att.WebViewLink);

                TransferProgressChanged?.Invoke(new TransferProgress(att.FileName, total, total, Completed: true));
                ActivityLog.Write($"Uploaded attachment: {att.FileName}");
            }
        }

        var dto = new RemoteNoteDto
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

        var jsonBytes = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
        using var jsonStream = new MemoryStream(jsonBytes);

        string finalDriveId;
        if (string.IsNullOrEmpty(existingDriveFileId))
        {
            var meta = new DriveFile
            {
                Name = $"{note.Id}.json",
                Parents = new List<string> { _notesFolderId! },
                AppProperties = new Dictionary<string, string> { [UpdatedPropKey] = note.UpdatedAtUtc }
            };
            var createReq = _drive!.Files.Create(meta, jsonStream, "application/json");
            createReq.Fields = "id";
            var prog = await createReq.UploadAsync(ct);
            if (prog.Status != UploadStatus.Completed)
                throw prog.Exception ?? new IOException("Failed creating note on Google Drive.");

            finalDriveId = createReq.ResponseBody.Id;
        }
        else
        {
            var meta = new DriveFile
            {
                Name = $"{note.Id}.json",
                AppProperties = new Dictionary<string, string> { [UpdatedPropKey] = note.UpdatedAtUtc }
            };
            var updateReq = _drive!.Files.Update(meta, existingDriveFileId, jsonStream, "application/json");
            updateReq.Fields = "id";
            var prog = await updateReq.UploadAsync(ct);
            if (prog.Status != UploadStatus.Completed)
                throw prog.Exception ?? new IOException("Failed updating note on Google Drive.");

            finalDriveId = existingDriveFileId;
        }

        _store.MarkNoteSynced(note.Id, note.UpdatedAtUtc, finalDriveId);
        ActivityLog.Write(note.IsDeleted
            ? $"Uploaded deletion: {note.DisplayTitle}"
            : $"Uploaded note: {note.DisplayTitle}");
    }

    private async Task<bool> PullNoteFromDriveAsync(string remoteFileId, string? expectedUtc, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var dl = await _drive!.Files.Get(remoteFileId).DownloadAsync(ms, ct);
        if (dl.Status != DownloadStatus.Completed)
            throw dl.Exception ?? new IOException("Failed downloading note from Google Drive.");

        var json = Encoding.UTF8.GetString(ms.ToArray());
        var dto = JsonSerializer.Deserialize<RemoteNoteDto>(json);
        if (dto == null || string.IsNullOrEmpty(dto.Id)) return false;

        var attachments = new List<NoteAttachment>();
        if (!dto.IsDeleted)
        {
            foreach (var rAtt in dto.Attachments ?? new List<RemoteAttachmentDto>())
            {
                var safeName = LocalStore.SanitizeFileName(rAtt.FileName);
                var localPath = Path.Combine(LocalStore.AttachmentsFolder, $"{rAtt.Id}_{safeName}");

                if (!File.Exists(localPath) && !string.IsNullOrEmpty(rAtt.DriveFileId))
                {
                    try
                    {
                        await DownloadAttachmentFileAsync(rAtt.DriveFileId, localPath, ct);
                        ActivityLog.Write($"Downloaded attachment: {safeName}");
                    }
                    catch (Exception ex)
                    {
                        ActivityLog.Write($"Attachment download failed ({safeName}): {ex.Message}");
                    }
                }

                attachments.Add(new NoteAttachment
                {
                    Id = rAtt.Id,
                    NoteId = dto.Id,
                    FileName = safeName,
                    LocalPath = localPath,
                    DriveFileId = rAtt.DriveFileId,
                    WebViewLink = rAtt.WebViewLink
                });
            }
        }

        var syncedNote = new NoteItem
        {
            Id = dto.Id,
            Title = dto.Title,
            Content = dto.Content,
            Tags = dto.Tags ?? "",
            ConflictOf = dto.ConflictOf,
            UpdatedAtUtc = dto.UpdatedAtUtc,
            LastSyncedUtc = dto.UpdatedAtUtc,
            IsDirty = false,
            IsDeleted = dto.IsDeleted,
            DriveFileId = remoteFileId,
            Links = (dto.Links ?? new List<RemoteLinkDto>()).Select(l => new NoteLink
            {
                Id = l.Id,
                NoteId = dto.Id,
                Title = l.Title,
                Url = l.Url
            }).ToList(),
            Attachments = attachments
        };

        if (_store.GetNoteById(dto.Id)?.UpdatedAtUtc != expectedUtc) return false;

        _store.SaveNoteFromSync(syncedNote);
        ActivityLog.Write(dto.IsDeleted
            ? $"Downloaded deletion: {dto.Title}"
            : $"Downloaded note: {dto.Title}");
        return !dto.IsDeleted;
    }

    private async Task DownloadAttachmentFileAsync(string driveFileId, string destinationPath, CancellationToken ct)
    {
        var tempPath = destinationPath + ".tmp";
        bool ok;
        Exception? error = null;

        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var dl = await _drive!.Files.Get(driveFileId).DownloadAsync(fs, ct);
            ok = dl.Status == DownloadStatus.Completed;
            error = dl.Exception;
        }

        if (!ok)
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
            throw error ?? new IOException("Attachment download failed.");
        }

        File.Move(tempPath, destinationPath, overwrite: true);
    }

    private static NoteItem CreateConflictCopy(NoteItem original)
    {
        var newNoteId = Guid.NewGuid().ToString();
        var now = DateTime.UtcNow.ToString("O");

        return new NoteItem
        {
            Id = newNoteId,
            Title = $"{original.DisplayTitle} (Conflict copy - {Environment.MachineName})",
            Content = original.Content,
            Tags = original.Tags,
            UpdatedAtUtc = now,
            LastSyncedUtc = null,
            IsDirty = true,
            IsDeleted = false,
            ConflictOf = original.Id,
            Links = original.Links.Select(l => new NoteLink
            {
                Id = Guid.NewGuid().ToString(),
                NoteId = newNoteId,
                Title = l.Title,
                Url = l.Url
            }).ToList(),
            Attachments = original.Attachments.Select(a => new NoteAttachment
            {
                Id = Guid.NewGuid().ToString(),
                NoteId = newNoteId,
                FileName = a.FileName,
                LocalPath = a.LocalPath,
                DriveFileId = a.DriveFileId,
                WebViewLink = a.WebViewLink
            }).ToList()
        };
    }
}