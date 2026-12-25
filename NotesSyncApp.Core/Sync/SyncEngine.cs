using System.IO;

namespace NotesSyncApp;

/// <summary>
/// Backend-agnostic reconciliation between the local store and a remote:
/// pushes local-only changes, pulls remote-only changes, three-way merges notes changed on both
/// sides (falling back to conflict copies), and isolates failures per note so one bad file never
/// blocks the rest of the run.
/// </summary>
public sealed class SyncEngine
{
    private readonly ISyncLocalStore _store;
    private readonly ISyncBackend _backend;
    private readonly Action<string> _log;

    public SyncEngine(ISyncLocalStore store, ISyncBackend backend, Action<string>? log = null)
    {
        _store = store;
        _backend = backend;
        _log = log ?? (_ => { });
    }

    public async Task<SyncOutcome> RunAsync(bool isPeriodicPoll, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var outcome = new SyncOutcome();

        await _backend.EnsureReadyAsync(ct);

        if (isPeriodicPoll && !_store.HasPendingLocalChanges())
        {
            // Cheap check first: one changes.list call instead of listing every note file.
            if (!await _backend.HasRemoteChangesAsync(ct))
            {
                outcome.SkippedAsUpToDate = true;
                return outcome;
            }
        }

        var remoteFiles = await _backend.ListNoteFilesAsync(ct);
        var localNotes = _store.GetAllNotesForSync().ToDictionary(n => n.Id, n => n);

        foreach (var local in localNotes.Values)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (remoteFiles.TryGetValue(local.Id, out var remoteRef))
                    await SyncExistingAsync(local, remoteRef, outcome, ct);
                else if (!local.IsDeleted)
                    await PushAsync(local, existingFileId: null, outcome, ct);
                // Local tombstone with no remote file: nothing left to tell the remote.
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                outcome.FailedNotes++;
                outcome.Errors.Add($"{local.DisplayTitle}: {ex.Message}");
                _log($"Sync failed for '{local.DisplayTitle}': {ex.Message}");
            }
        }

        foreach (var kvp in remoteFiles)
        {
            if (localNotes.ContainsKey(kvp.Key)) continue;

            ct.ThrowIfCancellationRequested();
            try
            {
                var dto = await _backend.DownloadNoteAsync(kvp.Value.FileId, ct);
                if (dto == null || string.IsNullOrEmpty(dto.Id)) continue;

                if (await ApplyRemoteNoteAsync(dto, kvp.Value.FileId, expectedLocalUpdatedUtc: null, ct))
                    outcome.PulledChanges = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                outcome.FailedNotes++;
                outcome.Errors.Add($"{kvp.Key}: {ex.Message}");
                _log($"Sync failed for '{kvp.Key}': {ex.Message}");
            }
        }

        return outcome;
    }

    private async Task SyncExistingAsync(NoteItem local, RemoteNoteRef remote, SyncOutcome outcome, CancellationToken ct)
    {
        bool remoteChanged = string.IsNullOrEmpty(local.LastSyncedUtc) || remote.UpdatedAtUtc != local.LastSyncedUtc;
        if (!local.IsDirty && !remoteChanged) return;

        if (local.IsDirty && !remoteChanged)
        {
            await PushAsync(local, remote.FileId, outcome, ct);
            return;
        }

        if (!local.IsDirty && remoteChanged)
        {
            var dto = await _backend.DownloadNoteAsync(remote.FileId, ct);
            if (dto == null || string.IsNullOrEmpty(dto.Id)) return;

            if (await ApplyRemoteNoteAsync(dto, remote.FileId, local.UpdatedAtUtc, ct))
                outcome.PulledChanges = true;
            return;
        }

        // Both sides changed: try a real three-way merge first.
        var remoteDto = await _backend.DownloadNoteAsync(remote.FileId, ct);
        if (remoteDto == null || string.IsNullOrEmpty(remoteDto.Id)) return;

        // The note was deleted on another device, but it was edited here - or restored from the
        // trash - after that deletion: the newer change wins, so the note is uploaded again.
        if (remoteDto.IsDeleted && !local.IsDeleted && IsNewer(local.UpdatedAtUtc, remoteDto.UpdatedAtUtc))
        {
            _log($"Restored note that was deleted on another device: {local.DisplayTitle}");
            await PushAsync(local, remote.FileId, outcome, ct);
            return;
        }

        string reason = "";
        if (!remoteDto.IsDeleted && !local.IsDeleted && NoteMerger.TryMerge(local, remoteDto, out var merged, out reason))
        {
            local.Title = merged.Title;
            local.Content = merged.Content;
            local.Tags = merged.Tags;
            local.UpdatedAtUtc = LocalStore.NextTimestamp(local.UpdatedAtUtc);
            local.LastSyncedUtc = remoteDto.UpdatedAtUtc;
            local.IsDirty = true;
            local.IsDeleted = false;
            _store.SaveNoteFromSync(local);
            _log($"Merged changes: {local.DisplayTitle}");

            await PushAsync(local, remote.FileId, outcome, ct);
            outcome.MergedNotes++;
            outcome.PulledChanges = true;
            return;
        }

        _log(reason.Length > 0
            ? $"Conflict ({reason}): {local.DisplayTitle}"
            : $"Conflict: {local.DisplayTitle}");

        // Fallback: keep the local version as a conflict copy and take the remote version.
        if (!local.IsDeleted)
        {
            var conflictCopy = CreateConflictCopy(local);
            _store.SaveNoteFromSync(conflictCopy);
            await PushAsync(conflictCopy, existingFileId: null, outcome, ct);
        }

        if (await ApplyRemoteNoteAsync(remoteDto, remote.FileId, local.UpdatedAtUtc, ct))
            outcome.PulledChanges = true;
    }

    private static bool IsNewer(string? candidateUtc, string? referenceUtc) =>
        DateTimeOffset.TryParse(candidateUtc, out var a) &&
        DateTimeOffset.TryParse(referenceUtc, out var b) &&
        a > b;

    private async Task PushAsync(NoteItem note, string? existingFileId, SyncOutcome outcome, CancellationToken ct)
    {
        var fileId = await _backend.UploadNoteAsync(note, existingFileId, ct);
        var baseSnapshot = NoteBaseSnapshot.Serialize(note);
        _store.MarkNoteSynced(note.Id, note.UpdatedAtUtc, fileId, baseSnapshot);

        note.DriveFileId = fileId;
        note.IsDirty = false;
        note.LastSyncedUtc = note.UpdatedAtUtc;
        note.SyncBase = baseSnapshot;
        outcome.PushedChanges = true;
    }

    private async Task<bool> ApplyRemoteNoteAsync(
        RemoteNoteDto dto,
        string remoteFileId,
        string? expectedLocalUpdatedUtc,
        CancellationToken ct)
    {
        // The local note may have been edited (auto-save) while this sync was in flight.
        if (expectedLocalUpdatedUtc != null && _store.GetNoteById(dto.Id)?.UpdatedAtUtc != expectedLocalUpdatedUtc)
            return false;

        var attachments = new List<NoteAttachment>();
        if (!dto.IsDeleted)
        {
            foreach (var rAtt in dto.Attachments ?? new List<RemoteAttachmentDto>())
            {
                var safeName = LocalStore.SanitizeFileName(rAtt.FileName);
                var localPath = Path.Combine(_store.AttachmentsPath, $"{rAtt.Id}_{safeName}");

                if (!File.Exists(localPath) && !string.IsNullOrEmpty(rAtt.DriveFileId))
                {
                    try
                    {
                        await _backend.DownloadAttachmentAsync(rAtt.DriveFileId, localPath, ct);
                        _log($"Downloaded attachment: {safeName}");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log($"Attachment download failed ({safeName}): {ex.Message}");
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

        var synced = new NoteItem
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
            SyncBase = dto.IsDeleted ? null : NoteBaseSnapshot.Serialize(new NoteItem
            {
                Title = dto.Title,
                Content = dto.Content,
                Tags = dto.Tags ?? ""
            }),
            Links = (dto.Links ?? new List<RemoteLinkDto>()).Select(l => new NoteLink
            {
                Id = l.Id,
                NoteId = dto.Id,
                Title = l.Title,
                Url = l.Url
            }).ToList(),
            Attachments = attachments
        };

        _store.SaveNoteFromSync(synced);
        _log(dto.IsDeleted ? $"Downloaded deletion: {dto.Title}" : $"Downloaded note: {dto.Title}");
        return !dto.IsDeleted;
    }

    private static NoteItem CreateConflictCopy(NoteItem original)
    {
        var newNoteId = Guid.NewGuid().ToString();

        return new NoteItem
        {
            Id = newNoteId,
            Title = $"{original.DisplayTitle} (Conflict copy - {Environment.MachineName})",
            Content = original.Content,
            Tags = original.Tags,
            UpdatedAtUtc = LocalStore.NextTimestamp(original.UpdatedAtUtc),
            LastSyncedUtc = null,
            IsDirty = true,
            IsDeleted = false,
            ConflictOf = original.Id,
            SyncBase = null,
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
