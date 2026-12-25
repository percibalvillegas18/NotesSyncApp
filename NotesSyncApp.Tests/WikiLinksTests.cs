using NotesSyncApp;

namespace NotesSyncApp.Tests;

public class WikiLinksTests
{
    [Fact]
    public void ExtractTargets_ReturnsDistinctTargetsInOrderOfAppearance()
    {
        var targets = WikiLinks.ExtractTargets("See [[Alpha]] and [[Beta|the beta]] and [[Alpha|again]].");
        Assert.Equal(new[] { "Alpha", "Beta" }, targets);
    }

    [Fact]
    public void ExtractTargets_IgnoresFencedCodeBlocksAndInlineCode()
    {
        var md = "```\n[[Hidden fence]]\n```\n\nUse `[[Inline]]` sparingly.\n\nReal: [[Shown]]";
        Assert.Equal(new[] { "Shown" }, WikiLinks.ExtractTargets(md));
    }

    [Fact]
    public void ExtractTargets_TrimsWhitespaceAndSkipsEmptyTargets()
    {
        var targets = WikiLinks.ExtractTargets("[[  Spaced Title  ]] [[|only label]] [[]]");
        Assert.Equal(new[] { "Spaced Title" }, targets);
    }

    [Theory]
    [InlineData("Alpha", "Alpha", "Alpha")]
    [InlineData("Alpha|the label", "Alpha", "the label")]
    [InlineData("  Alpha | label  ", "Alpha", "label")]
    [InlineData("Alpha|", "Alpha", "Alpha")]
    public void TryParseInner_SplitsTargetAndLabel(string inner, string expectedTarget, string expectedLabel)
    {
        Assert.True(WikiLinks.TryParseInner(inner, out var target, out var label));
        Assert.Equal(expectedTarget, target);
        Assert.Equal(expectedLabel, label);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("|label")]
    public void TryParseInner_RejectsEmptyTargets(string inner)
    {
        Assert.False(WikiLinks.TryParseInner(inner, out _, out _));
    }

    [Fact]
    public void ToMarkdownLinks_RewritesWikiLinksToNoteUris()
    {
        var rewritten = WikiLinks.ToMarkdownLinks("See [[Alpha]] and [[Beta|the beta]] and [[My Note]].");
        Assert.Equal(
            "See [Alpha](notesync://note/Alpha) and [the beta](notesync://note/Beta) and [My Note](notesync://note/My%20Note).",
            rewritten);
    }

    [Fact]
    public void ToMarkdownLinks_LeavesCodeAlone()
    {
        var md = "```\n[[Inside fence]]\n```\n\nInline `[[Inside code]]` stays. Outside [[Real]] links.";
        var rewritten = WikiLinks.ToMarkdownLinks(md);
        Assert.Contains("[[Inside fence]]", rewritten);
        Assert.Contains("`[[Inside code]]`", rewritten);
        Assert.Contains("[Real](notesync://note/Real)", rewritten);
    }

    [Theory]
    [InlineData("Alpha")]
    [InlineData("My Note (draft) & more")]
    [InlineData("100% #1: notes?")]
    public void ToUri_AndTargetFromUri_RoundTrip(string title)
    {
        var uri = WikiLinks.ToUri(title);
        Assert.StartsWith(WikiLinks.UriPrefix, uri);
        Assert.Equal(title, WikiLinks.TargetFromUri(uri));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com/")]
    [InlineData("notesync://other/Alpha")]
    public void TargetFromUri_ReturnsNullForNonNoteUris(string? uri)
    {
        Assert.Null(WikiLinks.TargetFromUri(uri));
    }

    [Fact]
    public void FindBacklinks_ReturnsOtherNotesThatReferenceTheTitle()
    {
        var target = new NoteItem { Id = "t", Title = "Project Plan", Content = "self [[Project Plan]]" };
        var a = new NoteItem { Id = "a", Title = "A", Content = "see [[project plan]] for details" };
        var b = new NoteItem { Id = "b", Title = "B", Content = "no links here" };
        var deleted = new NoteItem { Id = "d", Title = "D", Content = "[[Project Plan]]", IsDeleted = true };
        var codeOnly = new NoteItem { Id = "c", Title = "C", Content = "`[[Project Plan]]`" };

        var links = WikiLinks.FindBacklinks(new[] { target, a, b, deleted, codeOnly }, target);

        Assert.Equal(new[] { "a" }, links.Select(n => n.Id).ToArray());
    }

    [Fact]
    public void FindBacklinks_ReturnsEmptyWhenTargetHasNoTitle()
    {
        var target = new NoteItem { Id = "t", Title = "  ", Content = "" };
        var a = new NoteItem { Id = "a", Title = "A", Content = "[[t]]" };
        Assert.Empty(WikiLinks.FindBacklinks(new[] { target, a }, target));
    }
}
