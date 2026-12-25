using System.Text;

namespace NotesSyncApp;

/// <summary>A minimal line-based diff used to show what differs between two versions of a note.</summary>
public static class TextDiff
{
    public const long MaxCells = 2_000_000;
    private const int MaxFallbackLines = 200;

    /// <summary>
    /// One line of diff output. Kind: ' ' unchanged context, '-' only in the old text,
    /// '+' only in the new text, '~' lines were skipped.
    /// </summary>
    public sealed record DiffLine(char Kind, string Text);

    /// <summary>
    /// Returns the changed lines plus <paramref name="context"/> unchanged lines around them.
    /// Empty list means the two texts are identical.
    /// </summary>
    public static List<DiffLine> Unified(string? oldText, string? newText, int context = 3)
    {
        var a = SplitLines(oldText);
        var b = SplitLines(newText);

        if (a.SequenceEqual(b)) return new List<DiffLine>();

        List<DiffLine> ops;
        if ((long)(a.Length + 1) * (b.Length + 1) > MaxCells)
        {
            // Too large for a full diff: show the start of both versions instead.
            ops = new List<DiffLine>();
            for (int i = 0; i < a.Length && i < MaxFallbackLines; i++) ops.Add(new DiffLine('-', a[i]));
            if (a.Length > MaxFallbackLines) ops.Add(new DiffLine('~', "..."));
            for (int i = 0; i < b.Length && i < MaxFallbackLines; i++) ops.Add(new DiffLine('+', b[i]));
            if (b.Length > MaxFallbackLines) ops.Add(new DiffLine('~', "..."));
            return ops;
        }

        ops = BuildOps(a, b);

        // Keep only changed lines with a little context around them.
        var keep = new bool[ops.Count];
        for (int i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind == ' ') continue;
            for (int j = Math.Max(0, i - context); j <= Math.Min(ops.Count - 1, i + context); j++)
                keep[j] = true;
        }

        var result = new List<DiffLine>();
        for (int i = 0; i < ops.Count; i++)
        {
            if (keep[i])
            {
                result.Add(ops[i]);
            }
            else if (result.Count > 0 && result[^1].Kind != '~')
            {
                result.Add(new DiffLine('~', "..."));
            }
        }

        return result;
    }

    public static string ToText(IEnumerable<DiffLine> lines)
    {
        // Always '\n' (never Environment.NewLine): the diff text is identical on every OS,
        // so it can be compared, copied and tested deterministically on Windows too.
        var sb = new StringBuilder();
        foreach (var line in lines)
            sb.Append(line.Kind == '~' ? "  ..." : line.Kind + " " + line.Text).Append('\n');
        return sb.ToString().TrimEnd();
    }

    private static List<DiffLine> BuildOps(string[] a, string[] b)
    {
        int n = a.Length, m = b.Length;
        var dp = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var ops = new List<DiffLine>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y])
            {
                ops.Add(new DiffLine(' ', a[x]));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                ops.Add(new DiffLine('-', a[x]));
                x++;
            }
            else
            {
                ops.Add(new DiffLine('+', b[y]));
                y++;
            }
        }
        while (x < n) ops.Add(new DiffLine('-', a[x++]));
        while (y < m) ops.Add(new DiffLine('+', b[y++]));
        return ops;
    }

    private static string[] SplitLines(string? text) =>
        (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
}
