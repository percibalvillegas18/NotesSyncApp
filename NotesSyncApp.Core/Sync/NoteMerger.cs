namespace NotesSyncApp;

public sealed class MergedNote
{
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string Tags { get; set; } = "";
}

/// <summary>
/// Three-way merge of a note that changed both locally and remotely, using the snapshot taken at
/// the last successful sync (<see cref="NoteItem.SyncBase"/>) as the common ancestor.
/// Title is merged as a scalar, tags as a set, and the body line by line (diff3 style).
/// Anything that cannot be merged cleanly returns false so the caller can fall back to conflict copies.
/// </summary>
public static class NoteMerger
{
    /// <summary>Upper bound for the LCS table (lines x lines); above this the merge bails out.</summary>
    public const long MaxDiffCells = 2_000_000;

    public static bool TryMerge(NoteItem local, RemoteNoteDto remote, out MergedNote merged, out string reason)
    {
        merged = new MergedNote();
        reason = "";

        var baseSnap = NoteBaseSnapshot.TryParse(local.SyncBase);
        if (baseSnap == null)
        {
            reason = "no common base";
            return false;
        }

        if (remote.IsDeleted)
        {
            reason = "remote was deleted";
            return false;
        }

        // Links and attachments are not merged field by field: if either side changed them,
        // fall back to the conflict-copy path so nothing is silently lost.
        if (!LinksEqual(local.Links, remote.Links))
        {
            reason = "links changed on both sides";
            return false;
        }

        if (!AttachmentsEqual(local.Attachments, remote.Attachments))
        {
            reason = "attachments changed on both sides";
            return false;
        }

        var localTitle = local.Title ?? "";
        var remoteTitle = remote.Title ?? "";
        var baseTitle = baseSnap.Title ?? "";

        string title;
        if (localTitle == remoteTitle) title = localTitle;
        else if (localTitle == baseTitle) title = remoteTitle;
        else if (remoteTitle == baseTitle) title = localTitle;
        else
        {
            reason = "title changed on both sides";
            return false;
        }

        if (!TryMergeTags(baseSnap.Tags, local.Tags, remote.Tags, out var tags))
        {
            reason = "tags conflicting (added on one side, removed on the other)";
            return false;
        }

        if (!TryMergeContent(baseSnap.Content ?? "", local.Content ?? "", remote.Content ?? "", out var content))
        {
            reason = "content changed in the same place on both sides";
            return false;
        }

        merged = new MergedNote { Title = title, Content = content, Tags = tags };
        return true;
    }

    private static bool LinksEqual(List<NoteLink> local, List<RemoteLinkDto>? remote)
    {
        var r = remote ?? new List<RemoteLinkDto>();
        if (local.Count != r.Count) return false;

        var l = local.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
        var rr = r.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
        for (int i = 0; i < l.Count; i++)
        {
            if (l[i].Id != rr[i].Id || (l[i].Title ?? "") != (rr[i].Title ?? "") || (l[i].Url ?? "") != (rr[i].Url ?? ""))
                return false;
        }
        return true;
    }

    private static bool AttachmentsEqual(List<NoteAttachment> local, List<RemoteAttachmentDto>? remote)
    {
        var r = remote ?? new List<RemoteAttachmentDto>();
        if (local.Count != r.Count) return false;

        var l = local.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
        var rr = r.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
        for (int i = 0; i < l.Count; i++)
        {
            if (l[i].Id != rr[i].Id ||
                (l[i].FileName ?? "") != (rr[i].FileName ?? "") ||
                (l[i].DriveFileId ?? "") != (rr[i].DriveFileId ?? ""))
                return false;
        }
        return true;
    }

    private static HashSet<string> ParseTags(string? raw) =>
        new((raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Set merge: keep everything in the base, add what either side added, drop what either side removed.</summary>
    public static bool TryMergeTags(string? baseTags, string? localTags, string? remoteTags, out string merged)
    {
        var b = ParseTags(baseTags);
        var l = ParseTags(localTags);
        var r = ParseTags(remoteTags);

        var removedLocal = b.Where(t => !l.Contains(t)).ToList();
        var removedRemote = b.Where(t => !r.Contains(t)).ToList();
        var addedLocal = l.Where(t => !b.Contains(t)).ToList();
        var addedRemote = r.Where(t => !b.Contains(t)).ToList();

        // Added on one side while removed on the other is ambiguous.
        if (addedLocal.Any(removedRemote.Contains) || addedRemote.Any(removedLocal.Contains))
        {
            merged = "";
            return false;
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string t)
        {
            if (seen.Add(t)) result.Add(t);
        }

        foreach (var t in b) Add(t);   // keeps the familiar order
        foreach (var t in addedLocal) Add(t);
        foreach (var t in addedRemote) Add(t);

        var removed = new HashSet<string>(removedLocal, StringComparer.OrdinalIgnoreCase);
        removed.UnionWith(removedRemote);
        result.RemoveAll(removed.Contains);

        merged = NoteItem.NormalizeTags(string.Join(",", result));
        return true;
    }

    private readonly record struct Hunk(int Start, int End, string[] Replacement, int Side);

    /// <summary>Line-based three-way merge. Returns false when both sides changed the same lines differently.</summary>
    public static bool TryMergeContent(string baseContent, string localContent, string remoteContent, out string merged)
    {
        if (localContent == remoteContent)
        {
            merged = localContent;
            return true;
        }
        if (localContent == baseContent)
        {
            merged = remoteContent;
            return true;
        }
        if (remoteContent == baseContent)
        {
            merged = localContent;
            return true;
        }

        var newline = baseContent.Contains("\r\n") ? "\r\n" : "\n";
        var baseLines = SplitLines(Normalize(baseContent));
        var localLines = SplitLines(Normalize(localContent));
        var remoteLines = SplitLines(Normalize(remoteContent));

        var localDiff = Diff(baseLines, localLines);
        var remoteDiff = Diff(baseLines, remoteLines);
        if (localDiff == null || remoteDiff == null)
        {
            merged = "";
            return false;
        }

        var hunks = new List<Hunk>();
        foreach (var h in localDiff) hunks.Add(new Hunk(h.Start, h.End, h.Replacement, Side: 0));
        foreach (var h in remoteDiff) hunks.Add(new Hunk(h.Start, h.End, h.Replacement, Side: 1));
        hunks.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));

        var output = new List<string>();
        int cursor = 0;
        int i = 0;
        while (i < hunks.Count)
        {
            var group = new List<Hunk> { hunks[i] };
            int groupStart = hunks[i].Start;
            int groupEnd = hunks[i].End;
            i++;
            while (i < hunks.Count && Overlaps(hunks[i].Start, hunks[i].End, groupStart, groupEnd))
            {
                group.Add(hunks[i]);
                groupStart = Math.Min(groupStart, hunks[i].Start);
                groupEnd = Math.Max(groupEnd, hunks[i].End);
                i++;
            }

            for (int k = cursor; k < groupStart && k < baseLines.Length; k++)
                output.Add(baseLines[k]);

            var localHunks = group.Where(h => h.Side == 0).ToList();
            var remoteHunks = group.Where(h => h.Side == 1).ToList();

            if (localHunks.Count == 0)
            {
                foreach (var h in remoteHunks) output.AddRange(h.Replacement);
            }
            else if (remoteHunks.Count == 0)
            {
                foreach (var h in localHunks) output.AddRange(h.Replacement);
            }
            else
            {
                // Both sides touched this region: only acceptable if they made the exact same edit.
                bool sameEdit = localHunks.Count == 1 && remoteHunks.Count == 1 &&
                                localHunks[0].Start == remoteHunks[0].Start &&
                                localHunks[0].End == remoteHunks[0].End &&
                                localHunks[0].Replacement.SequenceEqual(remoteHunks[0].Replacement);
                if (!sameEdit)
                {
                    merged = "";
                    return false;
                }
                output.AddRange(localHunks[0].Replacement);
            }

            cursor = Math.Max(cursor, groupEnd);
        }

        for (int k = cursor; k < baseLines.Length; k++)
            output.Add(baseLines[k]);

        merged = string.Join("\n", output);
        if (newline == "\r\n") merged = merged.Replace("\n", "\r\n");
        return true;
    }

    /// <summary>Half-open ranges overlap; two zero-length insertions at the same point also collide.</summary>
    private static bool Overlaps(int start, int end, int groupStart, int groupEnd)
    {
        if (start < groupEnd && groupStart < end) return true;
        if (start == end && groupStart == groupEnd && start == groupStart) return true;
        return false;
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string[] SplitLines(string text) => text.Split('\n');

    private static List<Hunk>? Diff(string[] a, string[] b)
    {
        int n = a.Length, m = b.Length;
        if ((long)(n + 1) * (m + 1) > MaxDiffCells) return null;

        var dp = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var hunks = new List<Hunk>();
        int x = 0, y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && a[x] == b[y])
            {
                x++;
                y++;
                continue;
            }

            int startX = x, startY = y;
            while (x < n || y < m)
            {
                if (x < n && y < m && a[x] == b[y]) break;
                if (y >= m || (x < n && dp[x + 1, y] >= dp[x, y + 1])) x++;
                else y++;
            }

            var replacement = new string[y - startY];
            Array.Copy(b, startY, replacement, 0, y - startY);
            hunks.Add(new Hunk(startX, x, replacement, Side: 0));
        }

        return hunks;
    }
}
