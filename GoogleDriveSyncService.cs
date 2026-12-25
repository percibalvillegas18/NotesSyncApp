using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Download;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Upload;
using DriveChange = Google.Apis.Drive.v3.Data.Change;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace NotesSyncApp;

public class SyncResult
{
    public bool Success { get; set; }
    public bool PulledChanges { get; set; }
    public bool PushedChanges { get; set; }
    public int MergedNotes { get; set; }
    public int FailedNotes { get; set; }
    public SyncFailureKind FailureKind { get; set; } = SyncFailureKind.None;
    public string Message { get; set; } = "";
}

/// <summary>
/// Google Drive implementation of <see cref="ISyncBackend"/>. The reconciliation logic itself lives in
/// <see cref="SyncEngine"/>; this class only knows how to talk to Drive.
/// </summary>
public class GoogleDriveSyncService : ISyncBackend
{
    private const string RootFolderName = "My Notes App";
    private const string NotesFolderName = "Notes";
    private const string AttachmentsFolderName = "Attachments";
    private const string UpdatedPropKey = "noteUpdatedUtc";
    private const string ChangeTokenSettingKey = "DriveChangesPageToken";

    private readonly LocalStore _store;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private DriveService? _drive;
    private string? _notesFolderId;
    private string? _attachmentsFolderId;
    private string? _changeToken;
    private bool _changesApiUnavailable;

    public bool IsConnected => _drive != null;

    public event Action<TransferProgress>? TransferProgressChanged;

    public GoogleDriveSyncService(LocalStore store)
    {
        _store = store;
    }

    public static string? FindCredentialsFile()
    {
        // Only return a file that really is a Google OAuth client secrets JSON. Any other JSON
        // picked earlier (for example NotesSyncApp.deps.json) must not count as credentials.
        var candidates = new[]
        {
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "credentials.json"),
            LocalStore.SavedCredentialsPath
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path) && GoogleCredentials.ValidateFile(path) == null)
                return path;
        }

        return null;
    }

    public bool HasSavedLoginToken()
    {
        return _store.GetSetting("GoogleConnected") == "true"
            && Directory.Exists(LocalStore.TokenFolder)
            && Directory.GetFiles(LocalStore.TokenFolder, "*.dpapi").Length > 0
            && FindCredentialsFile() != null;
    }

    public async Task ConnectAsync(string credentialsPath, CancellationToken ct = default)
    {
        var problem = GoogleCredentials.ValidateFile(credentialsPath);
        if (problem != null)
            throw new InvalidOperationException(problem);

        // Tokens saved by older versions were written in plain text. Encrypt them first.
        await TokenStoreMigration.MigrateLegacyTokenAsync();

        using var stream = new FileStream(credentialsPath, FileMode.Open, FileAccess.Read);
        var secrets = GoogleClientSecrets.FromStream(stream).Secrets;

        var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            secrets,
            new[] { DriveService.Scope.DriveFile },
            "user",
            ct,
            new DpapiFileDataStore(LocalStore.TokenFolder));

        _drive = new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = RootFolderName
        });

        _changeToken = _store.GetSetting(ChangeTokenSettingKey);
        _changesApiUnavailable = false;
        _store.SetSetting("GoogleConnected", "true");
    }

    public void Disconnect()
    {
        _drive?.Dispose();
        _drive = null;
        _notesFolderId = null;
        _attachmentsFolderId = null;
        _changeToken = null;
        _changesApiUnavailable = false;
        _store.SetSetting("GoogleConnected", null);
        _store.SetSetting(ChangeTokenSettingKey, null);

        try
        {
            if (Directory.Exists(LocalStore.TokenFolder))
                Directory.Delete(LocalStore.TokenFolder, recursive: true);
        }
        catch { }
    }

    /// <param name="isPeriodicPoll">
    /// True for the background timer. A periodic poll first asks Drive's change feed
    /// whether anything relevant happened, and skips the full listing when nothing did.
    /// </param>
    /// <param name="ct">
    /// Cancelled when the app is shutting down, so an in-flight sync stops promptly
    /// instead of being killed mid-write.
    /// </param>
    public async Task<SyncResult> SyncNowAsync(bool isPeriodicPoll = false, CancellationToken ct = default)
    {
        if (_drive == null)
            return new SyncResult
            {
                Success = false,
                FailureKind = SyncFailureKind.Auth,
                Message = "Not connected"
            };

        if (!await _syncLock.WaitAsync(0))
            return new SyncResult { Success = true, Message = "Sync already running..." };

        try
        {
            var engine = new SyncEngine(_store, this, ActivityLog.Write);
            var outcome = await engine.RunAsync(isPeriodicPoll, ct);

            if (outcome.SkippedAsUpToDate)
                return new SyncResult { Success = true, Message = $"Up to date ({DateTime.Now:HH:mm:ss})" };

            var message = $"Synced {DateTime.Now:HH:mm:ss}";
            if (outcome.MergedNotes > 0)
                message += $" - {outcome.MergedNotes} merged";
            if (outcome.FailedNotes > 0)
                message += $" - {outcome.FailedNotes} note(s) failed";

            return new SyncResult
            {
                Success = true,
                PulledChanges = outcome.PulledChanges,
                PushedChanges = outcome.PushedChanges,
                MergedNotes = outcome.MergedNotes,
                FailedNotes = outcome.FailedNotes,
                Message = message
            };
        }
        catch (OperationCanceledException)
        {
            // App is shutting down: leave the change cursor alone so the next launch reconciles.
            ResetChangeToken();
            ActivityLog.Write("Sync cancelled");
            return new SyncResult { Success = false, Message = "Sync cancelled" };
        }
        catch (Exception ex)
        {
            // Forget the change-feed cursor so the next poll does a full reconciliation
            // instead of trusting a partially processed change batch.
            ResetChangeToken();
            var kind = ClassifyFailure(ex);
            ActivityLog.Write($"Sync ERROR ({kind}): {ex.Message}");
            return new SyncResult
            {
                Success = false,
                FailureKind = kind,
                Message = DescribeFailure(kind, ex)
            };
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Turns a sync exception into a category the UI can act on.</summary>
    public static SyncFailureKind ClassifyFailure(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is GoogleApiException g)
            {
                var reasons = g.Error?.Errors != null
                    ? string.Join(" ", g.Error.Errors.Select(x => x.Reason + " " + x.Message))
                    : "";
                return SyncFailureClassifier.Classify((int)g.HttpStatusCode, (g.Message ?? "") + " " + reasons, ex);
            }
        }

        return SyncFailureClassifier.Classify(null, ex.Message, ex);
    }

    private static string DescribeFailure(SyncFailureKind kind, Exception ex) => kind switch
    {
        SyncFailureKind.Auth => "Google sign-in expired or access revoked. Click 'Connect Google Drive' to sign in again.",
        SyncFailureKind.Offline => $"Offline - will retry automatically ({ex.Message})",
        SyncFailureKind.Quota => $"Google Drive rate limit reached - syncing will resume shortly ({ex.Message})",
        _ => $"Sync paused (error): {ex.Message}"
    };

    // ----- ISyncBackend -----

    public Task EnsureReadyAsync(CancellationToken ct) => EnsureDriveFoldersAsync(ct);

    public async Task<IReadOnlyDictionary<string, RemoteNoteRef>> ListNoteFilesAsync(CancellationToken ct)
    {
        var files = await ListRemoteNoteFilesAsync(ct);
        var map = new Dictionary<string, RemoteNoteRef>();
        foreach (var kvp in files)
        {
            string? updated = null;
            kvp.Value.AppProperties?.TryGetValue(UpdatedPropKey, out updated);
            map[kvp.Key] = new RemoteNoteRef(kvp.Value.Id, updated ?? "");
        }
        return map;
    }

    public async Task<RemoteNoteDto?> DownloadNoteAsync(string fileId, CancellationToken ct)
    {
        if (_drive == null) throw new InvalidOperationException("Not connected to Google Drive.");

        using var ms = new MemoryStream();
        var dl = await _drive.Files.Get(fileId).DownloadAsync(ms, ct);
        if (dl.Status != DownloadStatus.Completed)
            throw dl.Exception ?? new IOException("Failed downloading note from Google Drive.");

        var json = Encoding.UTF8.GetString(ms.ToArray());
        return JsonSerializer.Deserialize<RemoteNoteDto>(json);
    }

    public async Task<string> UploadNoteAsync(NoteItem note, string? existingFileId, CancellationToken ct)
    {
        if (_drive == null) throw new InvalidOperationException("Not connected to Google Drive.");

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

                var uploadReq = _drive.Files.Create(attMeta, fileStream, "application/octet-stream");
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

        var jsonBytes = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(RemoteDtoFactory.ToRemoteDto(note), new JsonSerializerOptions { WriteIndented = true }));
        using var jsonStream = new MemoryStream(jsonBytes);

        string finalDriveId;
        if (string.IsNullOrEmpty(existingFileId))
        {
            var meta = new DriveFile
            {
                Name = $"{note.Id}.json",
                Parents = new List<string> { _notesFolderId! },
                AppProperties = new Dictionary<string, string> { [UpdatedPropKey] = note.UpdatedAtUtc }
            };
            var createReq = _drive.Files.Create(meta, jsonStream, "application/json");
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
            var updateReq = _drive.Files.Update(meta, existingFileId, jsonStream, "application/json");
            updateReq.Fields = "id";
            var prog = await updateReq.UploadAsync(ct);
            if (prog.Status != UploadStatus.Completed)
                throw prog.Exception ?? new IOException("Failed updating note on Google Drive.");

            finalDriveId = existingFileId;
        }

        ActivityLog.Write(note.IsDeleted
            ? $"Uploaded deletion: {note.DisplayTitle}"
            : $"Uploaded note: {note.DisplayTitle}");
        return finalDriveId;
    }

    public async Task DownloadAttachmentAsync(string fileId, string destinationPath, CancellationToken ct)
    {
        if (_drive == null) throw new InvalidOperationException("Not connected to Google Drive.");

        var tempPath = destinationPath + ".tmp";
        bool ok;
        Exception? error = null;

        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var dl = await _drive.Files.Get(fileId).DownloadAsync(fs, ct);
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

    public void ResetChangeCursor() => ResetChangeToken();

    // ----- Drive helpers -----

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

    /// <summary>
    /// Asks Drive's change feed whether anything relevant changed since the last poll.
    /// Falls back to "assume changed" when the change feed is not usable, so the full
    /// sync still runs exactly as before.
    /// </summary>
    public async Task<bool> HasRemoteChangesAsync(CancellationToken ct)
    {
        if (_drive == null) return false;
        if (_changesApiUnavailable) return true;

        try
        {
            if (string.IsNullOrEmpty(_changeToken))
            {
                // First poll after connecting (or after a failure): establish a baseline.
                var start = await _drive.Changes.GetStartPageToken().ExecuteAsync(ct);
                SaveChangeToken(start.StartPageTokenValue);
                return true;
            }

            bool relevant = false;
            string? pageToken = _changeToken;
            string? newStartToken = null;

            while (!string.IsNullOrEmpty(pageToken))
            {
                var req = _drive.Changes.List(pageToken);
                req.PageSize = 1000;
                req.IncludeRemoved = true;
                req.Fields = "nextPageToken, newStartPageToken, changes(fileId, removed, file(id, name, mimeType, parents, trashed))";
                var res = await req.ExecuteAsync(ct);

                if (res.Changes != null)
                {
                    foreach (var change in res.Changes)
                    {
                        if (IsRelevantChange(change))
                            relevant = true;
                    }
                }

                pageToken = res.NextPageToken;
                if (string.IsNullOrEmpty(pageToken))
                    newStartToken = res.NewStartPageToken;
            }

            if (!string.IsNullOrEmpty(newStartToken))
                SaveChangeToken(newStartToken);

            return relevant;
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Forbidden ||
                                            ex.HttpStatusCode == HttpStatusCode.BadRequest ||
                                            ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            _changesApiUnavailable = true;
            ActivityLog.Write($"Drive change feed unavailable ({ex.Message}); falling back to full sync polls.");
            return true;
        }
    }

    /// <summary>Note files end in ".json"; folder and attachment changes are not interesting here.</summary>
    private static bool IsRelevantChange(DriveChange change)
    {
        if (change.Removed == true) return true;
        var name = change.File?.Name;
        if (string.IsNullOrEmpty(name)) return true; // be safe
        return name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    private void SaveChangeToken(string token)
    {
        _changeToken = token;
        _store.SetSetting(ChangeTokenSettingKey, token);
    }

    private void ResetChangeToken()
    {
        _changeToken = null;
        _store.SetSetting(ChangeTokenSettingKey, null);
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
}
