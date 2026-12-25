using NotesSyncApp;

namespace NotesSyncApp.Tests;

public class MarkdownExchangeTests
{
    [Fact]
    public void ExportThenImport_RoundTripsTitleTagsAndContent()
    {
        var note = new NoteItem
        {
            Title = "Meeting notes",
            Tags = "work, ideas",
            Content = "# Agenda\n\n- discuss [[Roadmap]]\n- ship it"
        };

        var markdown = MarkdownExchange.ToMarkdown(note);
        Assert.StartsWith("---\ntitle: Meeting notes\ntags: work, ideas\nupdated: ", markdown);
        Assert.Contains("\n---\n\n# Agenda", markdown);

        var back = MarkdownExchange.FromMarkdown("ignored-file-name", markdown);
        Assert.Equal("Meeting notes", back.Title);
        Assert.Equal("work, ideas", back.Tags);
        Assert.Equal(note.Content, back.Content);
        Assert.True(back.IsDirty);
    }

    [Fact]
    public void FrontMatter_ParsesQuotedValuesAndUnknownKeys()
    {
        var md = "---\ntitle: \"Quoted: a title\"\nauthor: someone\ntags: alpha, beta\n---\n\nBody text";

        var note = MarkdownExchange.FromMarkdown("file", md);

        Assert.Equal("Quoted: a title", note.Title);
        Assert.Equal("alpha, beta", note.Tags);
        Assert.Equal("Body text", note.Content);
    }

    [Fact]
    public void FrontMatter_AtEndOfFileWithoutBody()
    {
        var note = MarkdownExchange.FromMarkdown("file", "---\ntitle: Only header\ntags: one\n---");

        Assert.Equal("Only header", note.Title);
        Assert.Equal("one", note.Tags);
        Assert.Equal("", note.Content);
    }

    [Fact]
    public void FrontMatter_WithoutBlankLineAfterIt()
    {
        var note = MarkdownExchange.FromMarkdown("file", "---\ntitle: Tight\n---\nBody");

        Assert.Equal("Tight", note.Title);
        Assert.Equal("Body", note.Content);
    }

    [Fact]
    public void NoFrontMatter_UsesFirstMarkdownHeadingAsTitle()
    {
        var note = MarkdownExchange.FromMarkdown("my-file", "\n# Roadmap\n\nSome text");

        Assert.Equal("Roadmap", note.Title);
        Assert.Equal("# Roadmap\n\nSome text", note.Content);
    }

    [Fact]
    public void NoFrontMatterAndNoHeading_UsesFileName()
    {
        var note = MarkdownExchange.FromMarkdown("Ideas for Q3", "just plain text\nsecond line");

        Assert.Equal("Ideas for Q3", note.Title);
        Assert.Equal("", note.Tags);
        Assert.Equal("just plain text\nsecond line", note.Content);
    }

    [Fact]
    public void UnclosedLeadingRule_IsTreatedAsContentWithFileNameTitle()
    {
        // A document that starts with a horizontal rule and has no second '---' line:
        // there is no front matter, so the whole text is the note body.
        var note = MarkdownExchange.FromMarkdown("Doc", "---\n\n# Title\n\nText");

        Assert.Equal("Doc", note.Title);
        Assert.Equal("---\n\n# Title\n\nText", note.Content);
    }

    [Fact]
    public void ToMarkdown_FlattensNewlinesInTitleAndTags()
    {
        var md = MarkdownExchange.ToMarkdown(new NoteItem { Title = "Line1\nLine2", Tags = "a\nb" });
        Assert.Contains("\ntitle: Line1 Line2\n", md);
        Assert.Contains("\ntags: a b\n", md);
    }

    [Fact]
    public void FileNameFor_ProducesSafeMarkdownFileName()
    {
        var name = MarkdownExchange.FileNameFor(new NoteItem { Title = "Project/Plan: what? *" });
        Assert.EndsWith(".md", name);
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain('\\', name);

        Assert.Equal("Untitled Note.md", MarkdownExchange.FileNameFor(new NoteItem { Title = "   " }));
        Assert.Equal("Untitled Note.md", MarkdownExchange.FileNameFor(new NoteItem { Title = "..." }));
    }

    [Fact]
    public void FileNameFor_CapsVeryLongTitles()
    {
        var name = MarkdownExchange.FileNameFor(new NoteItem { Title = new string('x', 200) });
        Assert.Equal(83, name.Length);
        Assert.EndsWith(".md", name);
    }

    [Fact]
    public void MakeUnique_AppendsCounterWhenNameIsTaken()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Note.md", "Note (2).md" };

        Assert.Equal("Note.md", MarkdownExchange.MakeUnique("Note.md", new HashSet<string>()));
        Assert.Equal("Note (2).md", MarkdownExchange.MakeUnique("Note.md", new HashSet<string> { "Note.md" }));
        Assert.Equal("Note (3).md", MarkdownExchange.MakeUnique("Note.md", taken));
    }
}
