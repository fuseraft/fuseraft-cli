using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>Turns an HTML page into the readable text a model needs: its title, headings, paragraphs, lists and code.</summary>
internal static class HtmlText
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    private static readonly Regex Comments = new(@"<!--.*?-->", Options);
    private static readonly Regex Invisible = new(
        @"<(script|style|noscript|template|svg|iframe|canvas)\b[^>]*>.*?</(script|style|noscript|template|svg|iframe|canvas)\s*>", Options);
    private static readonly Regex Chrome = new(@"<(nav|footer)\b[^>]*>.*?</(nav|footer)\s*>", Options);
    private static readonly Regex Title = new(@"<title\b[^>]*>(?<t>.*?)</title\s*>", Options);
    // Tags only, and the content between them cut out by position: with NonBacktracking, a trailing (?<b>.*) capture
    // comes back empty when the page ends in a newline.
    private static readonly Regex MainOpen = new(@"<main\b[^>]*>", Options);
    private static readonly Regex MainClose = new(@"</main\s*>", Options);
    private static readonly Regex ArticleOpen = new(@"<article\b[^>]*>", Options);
    private static readonly Regex ArticleClose = new(@"</article\s*>", Options);
    private static readonly Regex BodyOpen = new(@"<body\b[^>]*>", Options);
    private static readonly Regex Pre = new(@"<pre\b[^>]*>(?<b>.*?)</pre\s*>", Options);
    private static readonly Regex Heading = new(@"<h(?<n>[1-6])\b[^>]*>", Options);
    private static readonly Regex ListItem = new(@"<li\b[^>]*>", Options);
    // A list item and a table row start their own line, so their closing tags add none: no blank line between them.
    private static readonly Regex Row = new(@"<tr\b[^>]*>", Options);
    private static readonly Regex Break = new(@"<br\b[^>]*>", Options);
    private static readonly Regex Cell = new(@"</t[dh]\s*>", Options);
    private static readonly Regex Block = new(
        @"</?(p|div|section|article|header|aside|main|ul|ol|dl|dt|dd|table|thead|tbody|blockquote|figure|figcaption|form|h[1-6]|hr|details|summary)\b[^>]*>", Options);
    private static readonly Regex Tag = new(@"<[^>]*>", Options);
    private static readonly Regex Spaces = new(@"[ \t\f\v\r\u00A0]+", RegexOptions.NonBacktracking);
    private static readonly Regex SourceWhitespace = new(@"\s+", RegexOptions.NonBacktracking);
    private static readonly Regex Placeholder = new(@"\u0001\d+\u0001", RegexOptions.NonBacktracking);
    private static readonly Regex BlankLines = new(@"\n{3,}", RegexOptions.NonBacktracking);

    /// <summary>Whether a Content-Type names an HTML page.</summary>
    public static bool IsHtml(string? mediaType) =>
        mediaType is not null
        && (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase));

    /// <summary>The page's title (empty when it has none) and its readable text.</summary>
    public static (string Title, string Text) Convert(string html)
    {
        html = Comments.Replace(html, string.Empty);
        html = Invisible.Replace(html, string.Empty);

        var title = Title.Match(html) is { Success: true } t ? Inline(t.Groups["t"].Value) : string.Empty;

        // The page's own content, without the site's menus, when it marks it out.
        var content = Between(html, MainOpen, MainClose)
                    ?? Between(html, ArticleOpen, ArticleClose)
                    ?? Between(html, BodyOpen, null)
                    ?? html;
        content = Chrome.Replace(content, string.Empty);

        // Code keeps its line breaks and indentation, so it's set aside before whitespace is collapsed.
        var blocks = new List<string>();
        content = Pre.Replace(content, match =>
        {
            blocks.Add(WebUtility.HtmlDecode(Tag.Replace(Break.Replace(match.Groups["b"].Value, "\n"), string.Empty)).Trim('\n'));
            return $"\u0001{blocks.Count - 1}\u0001";
        });

        // Outside <pre>, a line break in the source is only a space: the page's own breaks come from its tags.
        content = SourceWhitespace.Replace(content, " ");
        content = Placeholder.Replace(content, "\n$0\n");

        content = Heading.Replace(content, h => "\n\n" + new string('#', h.Groups["n"].Value[0] - '0') + " ");
        content = ListItem.Replace(content, "\n- ");
        content = Row.Replace(content, "\n");
        content = Break.Replace(content, "\n");
        content = Cell.Replace(content, " | ");
        content = Block.Replace(content, "\n");
        content = WebUtility.HtmlDecode(Tag.Replace(content, string.Empty));

        var sb = new StringBuilder();
        foreach (var raw in content.Split('\n'))
        {
            var line = Spaces.Replace(raw, " ").Trim();
            if (line.Length > 2 && line[0] == '\u0001' && line[^1] == '\u0001'
                && int.TryParse(line.AsSpan(1, line.Length - 2), out var i) && i < blocks.Count)
                sb.Append("```\n").Append(blocks[i]).Append("\n```\n");
            else
                sb.Append(line.EndsWith(" |", StringComparison.Ordinal) ? line[..^2] : line).Append('\n');
        }

        var text = BlankLines.Replace(sb.ToString(), "\n\n").Trim();
        return (title, text);
    }

    /// <summary>From the end of the first opening tag to the last closing tag after it, or to the end without one.</summary>
    private static string? Between(string html, Regex open, Regex? close)
    {
        var start = open.Match(html);
        if (!start.Success) return null;
        var from = start.Index + start.Length;
        if (close is null) return html[from..];
        var end = close.Matches(html, from).LastOrDefault();
        return end is null ? null : html[from..end.Index];
    }

    private static string Inline(string html) =>
        Spaces.Replace(WebUtility.HtmlDecode(Tag.Replace(html, string.Empty)).Replace('\n', ' '), " ").Trim();
}
