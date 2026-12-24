using Markdig;

namespace NotesSyncApp;

public static class MarkdownRenderer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    public static string ToHtmlDocument(string markdown, bool dark)
    {
        var body = Markdown.ToHtml(markdown ?? "", Pipeline);

        var (bg, fg, muted, border, codeBg, link) = dark
            ? ("#2B2B2B", "#EDEDED", "#A0A0A0", "#4A4A4A", "#1E1E1E", "#6CB4FF")
            : ("#FFFFFF", "#1F1F1F", "#666666", "#C8C8C8", "#F3F3F3", "#0066CC");

        return $$"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8" />
            <style>
              body { font-family: 'Segoe UI', sans-serif; font-size: 15px; line-height: 1.55;
                     padding: 16px 20px; background: {{bg}}; color: {{fg}}; }
              a { color: {{link}}; }
              h1, h2, h3 { border-bottom: 1px solid {{border}}; padding-bottom: 4px; }
              code { font-family: Consolas, monospace; background: {{codeBg}}; padding: 1px 4px; border-radius: 3px; }
              pre { background: {{codeBg}}; padding: 10px; border-radius: 4px; overflow-x: auto; }
              pre code { padding: 0; }
              blockquote { border-left: 4px solid {{border}}; margin-left: 0; padding-left: 12px; color: {{muted}}; }
              table { border-collapse: collapse; }
              th, td { border: 1px solid {{border}}; padding: 4px 8px; }
              img { max-width: 100%; }
            </style>
            </head>
            <body>
            {{body}}
            </body>
            </html>
            """;
    }
}