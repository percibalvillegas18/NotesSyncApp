using System.Text.RegularExpressions;

namespace NotesSyncApp;

public enum ConflictChoice
{
    KeepOriginal,
    KeepConflictCopy,
    KeepBoth
}

public partial class LocalStore
{
    public List<NoteItem> GetConflictCopies()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = NoteSelect + " WHERE IsDeleted = 0 AND ConflictOf IS NOT NULL ORDER BY UpdatedAtUtc DESC;";
        return ReadNotes(conn, cmd, includeChildren: true);
    }

    public void ResolveConflict(string conflictCopyId, ConflictChoice choice)
    {
        var copy = GetNoteById(conflictCopyId);
        if (copy?.ConflictOf == null) return;

        var original = GetNoteById(copy.ConflictOf);
        if (original is { IsDeleted: true }) original = null;

        if (choice == ConflictChoice.KeepOriginal)
        {
            SoftDeleteNote(copy.Id);
            return;
        }

        if (choice == ConflictChoice.KeepConflictCopy && original != null)
        {
            original.Title = Regex.Replace(copy.Title, @"\s*\(Conflict copy[^)]*\)\s*$", "");
            original.Content = copy.Content;
            original.Tags = copy.Tags;
            original.Links = copy.Links.Select(l => new NoteLink
            {
                Id = Guid.NewGuid().ToString(),
                NoteId = original.Id,
                Title = l.Title,
                Url = l.Url
            }).ToList();

            foreach (var att in copy.Attachments.Where(c => original.Attachments.All(x => x.FileName != c.FileName)))
            {
                original.Attachments.Add(new NoteAttachment
                {
                    Id = Guid.NewGuid().ToString(),
                    NoteId = original.Id,
                    FileName = att.FileName,
                    LocalPath = att.LocalPath,
                    DriveFileId = att.DriveFileId,
                    WebViewLink = att.WebViewLink
                });
            }

            SaveNoteFromUi(original);
            SoftDeleteNote(copy.Id);
            return;
        }

        copy.ConflictOf = null;
        SaveNoteFromUi(copy);
    }
}