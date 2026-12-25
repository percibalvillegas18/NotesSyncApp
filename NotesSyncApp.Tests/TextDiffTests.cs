using NotesSyncApp;

namespace NotesSyncApp.Tests;

public class TextDiffTests
{
    [Fact]
    public void IdenticalText_ReturnsEmptyDiff()
    {
        Assert.Empty(TextDiff.Unified("a\nb\nc", "a\nb\nc"));
        Assert.Empty(TextDiff.Unified(null, ""));
    }

    [Fact]
    public void CSharpLineEndings_AreIgnored()
    {
        Assert.Empty(TextDiff.Unified("a\r\nb\r\n", "a\nb\n"));
    }

    [Fact]
    public void ChangedLine_ShowsRemovedAndAddedLineWithContext()
    {
        var lines = TextDiff.Unified("a\nb\nc", "a\nB\nc");

        Assert.Equal(new[]
        {
            new TextDiff.DiffLine(' ', "a"),
            new TextDiff.DiffLine('-', "b"),
            new TextDiff.DiffLine('+', "B"),
            new TextDiff.DiffLine(' ', "c")
        }, lines);
    }

    [Fact]
    public void AddedAndRemovedLines_AreMarked()
    {
        var lines = TextDiff.Unified("one\ntwo", "one\ntwo\nthree");
        Assert.Contains(new TextDiff.DiffLine('+', "three"), lines);
        Assert.DoesNotContain(lines, l => l.Kind == '-');

        var removed = TextDiff.Unified("one\ntwo\nthree", "one\ntwo");
        Assert.Contains(new TextDiff.DiffLine('-', "three"), removed);
        Assert.DoesNotContain(removed, l => l.Kind == '+');
    }

    [Fact]
    public void UnchangedLinesFarFromChanges_AreElided()
    {
        var oldLines = Enumerable.Range(1, 20).Select(i => "line" + i).ToArray();
        var newLines = (string[])oldLines.Clone();
        newLines[9] = "CHANGED line10";

        var diff = TextDiff.Unified(string.Join("\n", oldLines), string.Join("\n", newLines));

        // 3 context lines before, the -/+ pair, 3 context lines after, then an elision marker.
        Assert.DoesNotContain(diff, l => l.Text == "line1");
        Assert.Contains(diff, l => l.Text == "line7");
        Assert.Contains(diff, l => l.Text == "line13");
        Assert.DoesNotContain(diff, l => l.Text == "line14");
        Assert.Equal('~', diff[^1].Kind);
        Assert.Equal(9, diff.Count);
    }

    [Fact]
    public void ToText_FormatsEachLineKind()
    {
        var text = TextDiff.ToText(new[]
        {
            new TextDiff.DiffLine(' ', "same"),
            new TextDiff.DiffLine('-', "old"),
            new TextDiff.DiffLine('+', "new"),
            new TextDiff.DiffLine('~', "...")
        });

        Assert.Equal("  same\n- old\n+ new\n  ...", text);
        // Always '\n', also when the tests run on Windows (no \r\n from Environment.NewLine).
        Assert.DoesNotContain("\r", text);
    }

    [Fact]
    public void VeryLargeText_FallsBackWithoutThrowing()
    {
        var oldText = string.Join("\n", Enumerable.Range(0, 2000).Select(i => "old " + i));
        var newText = string.Join("\n", Enumerable.Range(0, 2000).Select(i => "new " + i));

        var diff = TextDiff.Unified(oldText, newText);

        Assert.NotEmpty(diff);
        Assert.Contains(diff, l => l.Kind == '~');
        Assert.True(diff.Count <= 402);
    }
}
