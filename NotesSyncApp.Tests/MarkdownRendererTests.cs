using NotesSyncApp;

namespace NotesSyncApp.Tests;

public class MarkdownRendererTests
{
    [Fact]
    public void RendersBasicMarkdown()
    {
        var html = MarkdownRenderer.ToHtmlDocument("# Title\n\nSome **bold** text", dark: false);
        Assert.Contains("<!DOCTYPE html>", html);
        Assert.Contains("<h1", html);
        Assert.Contains("<strong>bold</strong>", html);
    }

    [Fact]
    public void RawHtmlScript_IsNotEmitted()
    {
        var html = MarkdownRenderer.ToHtmlDocument("<script>alert('xss')</script>", dark: false);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("[click](javascript:alert(1))")]
    [InlineData("[click](JaVaScRiPt:alert(1))")]
    [InlineData("[click](vbscript:msgbox(1))")]
    [InlineData("![pic](data:text/html;base64,PHNjcmlwdD4=)")]
    public void ActiveContentLinks_AreNeutralised(string markdown)
    {
        var html = MarkdownRenderer.ToHtmlDocument(markdown, dark: false);
        var body = html[html.IndexOf("<body>", StringComparison.Ordinal)..];

        Assert.DoesNotContain("javascript:", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vbscript:", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("src=\"data:", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"data:", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NormalLinks_AreKept()
    {
        var html = MarkdownRenderer.ToHtmlDocument("[site](https://example.com/page) and <https://example.org>", dark: false);
        Assert.Contains("href=\"https://example.com/page\"", html);
        Assert.Contains("href=\"https://example.org\"", html);
    }
}
