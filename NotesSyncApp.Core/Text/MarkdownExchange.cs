using System.IO;
using System.Text;

namespace NotesSyncApp;

/// <summary>
/// Plain-Markdown export/import. Exported notes carry a small front-matter block (title, tags,
/// updated) so they can be imported again without losing metadata; files without front matter
/// import happily too (title comes from the first heading or the file name).
/// </summary>
public static class MarkdownExchange
{
    private const string Delimiter = "---";

    public static string ToMarkdown(NoteItem note)
    {
        var sb = new StringBuilder();
        sb.Append(Delimiter).Append('\n');
        sb.Append("title: ").Append(OneLine(note.Title)).Append('\n');
        sb.Append("tags: ").Append(OneLine(note.Tags)).Append('\n');
        sb.Append("updated: ").Append(OneLine(note.UpdatedAtUtc)).Append('\n');
        sb.Append(Delimiter).Append('\n');
        sb.Append('\n');
        sb.Append((note.Content ?? "").Replace("\r\n", "\n"));
        return sb.ToString();
    }

    /// <param name="fileNameWithoutExtension">Used as the title when the file has neither front matter nor a heading.</param>
    public static NoteItem FromMarkdown(string fileNameWithoutExtension, string? markdown)
    {
        var text = (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        var title = "";
        var tags = "";
        var body = text;

        if (text.StartsWith(Delimiter + "\n", StringComparison.Ordinal))
        {
            int end = text.IndexOf("\n" + Delimiter + "\n", 4, StringComparison.Ordinal);
            bool atEof = false;
            if (end < 0 && text.EndsWith("\n" + Delimiter, StringComparison.Ordinal) && text.Length > 7)
            {
                end = text.Length - Delimiter.Length - 1;
                atEof = true;
            }

            if (end > 0)
            {
                var header = text[4..end];
                body = atEof ? "" : text[(end + 5)..];

                foreach (var rawLine in header.Split('\n'))
                {
                    var line = rawLine.Trim();
                    int colon = line.IndexOf(':');
                    if (colon <= 0) continue;

                    var key = line[..colon].Trim().ToLowerInvariant();
                    var value = Unquote(line[(colon + 1)..].Trim());
                    switch (key)
                    {
                        case "title": title = value; break;
                        case "tags":
                        case "tag": tags = value; break;
                    }
                }
            }
        }

        body = body.TrimStart('\n').TrimEnd('\n');

        if (string.IsNullOrWhiteSpace(title))
        {
            foreach (var line in body.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                if (trimmed.StartsWith("# ", StringComparison.Ordinal)) title = trimmed[2..].Trim();
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(title)) title = (fileNameWithoutExtension ?? "").Trim();
        if (string.IsNullOrWhiteSpace(title)) title = "Untitled Note";

        return new NoteItem
        {
            Title = title,
            Content = body,
            Tags = NoteItem.NormalizeTags(tags)
        };
    }

    public static string FileNameFor(NoteItem note)
    {
        var baseName = string.IsNullOrWhiteSpace(note.Title) ? "Untitled Note" : note.Title.Trim();
        var safe = LocalStore.SanitizeFileName(baseName).Trim().TrimEnd('.');
        if (safe.Length == 0) safe = "Untitled Note";
        if (safe.Length > 80) safe = safe[..80].Trim();
        return safe + ".md";
    }

    public static string MakeUnique(string fileName, ISet<string> taken)
    {
        if (!taken.Contains(fileName)) return fileName;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 2; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    private static string OneLine(string? value) =>
        (value ?? "").Replace("\r", " ").Replace("\n", " ").Trim();

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1];
        return value;
    }
}
