using System.Text;
using System.Text.RegularExpressions;

namespace NotesSyncApp;

/// <summary>
/// Wiki-style links inside note text: <c>[[Note title]]</c> or <c>[[Note title|label]]</c>.
/// They are ignored inside fenced code blocks and inline code spans.
/// </summary>
public static class WikiLinks
{
    private static readonly Regex LinkPattern = new(@"\[\[([^\[\]\r\n]+)\]\]", RegexOptions.Compiled);

    /// <summary>URI prefix used for wiki links in the Markdown preview.</summary>
    public const string UriPrefix = "notesync://note/";

    public static string ToUri(string target) => UriPrefix + Uri.EscapeDataString(target);

    public static string? TargetFromUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri) || !uri.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var raw = uri[UriPrefix.Length..];
        try { return Uri.UnescapeDataString(raw); }
        catch { return raw; }
    }

    public static bool TryParseInner(string? inner, out string target, out string label)
    {
        target = "";
        label = "";
        if (string.IsNullOrWhiteSpace(inner)) return false;

        var bar = inner.IndexOf('|');
        var rawTarget = bar >= 0 ? inner[..bar] : inner;
        var rawLabel = bar >= 0 ? inner[(bar + 1)..] : inner;

        target = rawTarget.Trim();
        label = rawLabel.Trim();
        if (label.Length == 0) label = target;
        return target.Length > 0;
    }

    /// <summary>Distinct link targets in <paramref name="content"/>, in order of first appearance.</summary>
    public static List<string> ExtractTargets(string? content)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var m in MatchesOutsideCode(content))
        {
            if (TryParseInner(m.Groups[1].Value, out var target, out _) && seen.Add(target))
                result.Add(target);
        }
        return result;
    }

    public static bool References(string? content, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        return ExtractTargets(content).Contains(title.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Notes (other than the target) whose body links to it by title.</summary>
    public static List<NoteItem> FindBacklinks(IEnumerable<NoteItem> notes, NoteItem target)
    {
        var result = new List<NoteItem>();
        if (target == null || target.IsDeleted || string.IsNullOrWhiteSpace(target.Title)) return result;

        foreach (var n in notes)
        {
            if (n.Id == target.Id || n.IsDeleted) continue;
            if (References(n.Content, target.Title)) result.Add(n);
        }
        return result;
    }

    /// <summary>Rewrites [[wiki links]] as Markdown links to a notesync:// URI (for the preview).</summary>
    public static string ToMarkdownLinks(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown ?? "";

        var sb = new StringBuilder();
        bool inFence = false;
        var lines = markdown.Split('\n');

        for (int li = 0; li < lines.Length; li++)
        {
            var line = lines[li];
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                sb.Append(line);
            }
            else if (inFence)
            {
                sb.Append(line);
            }
            else
            {
                var parts = line.Split('`');
                for (int p = 0; p < parts.Length; p++)
                {
                    if (p > 0) sb.Append('`');
                    sb.Append(p % 2 == 0 ? LinkPattern.Replace(parts[p], ConvertMatch) : parts[p]);
                }
            }

            if (li < lines.Length - 1) sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string ConvertMatch(Match m)
    {
        if (!TryParseInner(m.Groups[1].Value, out var target, out var label)) return m.Value;
        var escapedLabel = label.Replace("[", "\\[").Replace("]", "\\]");
        return $"[{escapedLabel}]({ToUri(target)})";
    }

    private static IEnumerable<Match> MatchesOutsideCode(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) yield break;

        bool inFence = false;
        foreach (var line in markdown.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;

            var parts = line.Split('`');
            for (int p = 0; p < parts.Length; p += 2)
            {
                foreach (Match m in LinkPattern.Matches(parts[p]))
                    yield return m;
            }
        }
    }
}
