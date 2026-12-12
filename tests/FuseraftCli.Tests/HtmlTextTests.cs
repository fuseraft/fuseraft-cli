using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class HtmlTextTests
{
    private const string Page = """
        <!DOCTYPE html>
        <html><head><title>Install &amp; setup | Docs</title>
        <style>body { color: red }</style><script>var tracking = "script-marker";</script></head>
        <body>
          <nav><a href="/">Home</a> <a href="/menu">menu-marker</a></nav>
          <main>
            <h1>Install</h1>
            <p>Run   the
               installer, then <b>restart</b>.</p>
            <!-- comment-marker -->
            <ul><li>Linux</li><li>macOS &lt;14&gt;</li></ul>
            <pre><code><span class="k">if</span> (x)
            {
                go();
            }</code></pre>
            <table><tr><th>Key</th><th>Value</th></tr><tr><td>a</td><td>1</td></tr></table>
          </main>
          <footer>footer-marker</footer>
        </body></html>
        """;

    [Fact]
    public void KeepsTheContent_InReadingOrder()
    {
        var (title, text) = HtmlText.Convert(Page);

        Assert.Equal("Install & setup | Docs", title);
        Assert.Contains("# Install", text);
        Assert.Contains("Run the installer, then restart.", text);
        Assert.Contains("- Linux", text);
        Assert.Contains("- macOS <14>", text);
        Assert.Contains("Key | Value |", text);
        Assert.True(text.IndexOf("# Install", StringComparison.Ordinal) < text.IndexOf("- Linux", StringComparison.Ordinal));
    }

    [Fact]
    public void DropsScriptsStylesMenusFootersAndComments()
    {
        var (_, text) = HtmlText.Convert(Page);

        foreach (var marker in new[] { "script-marker", "color: red", "menu-marker", "footer-marker", "comment-marker", "<" + "span" })
            Assert.DoesNotContain(marker, text);
    }

    [Fact]
    public void Code_KeepsItsLinesAndIndentation()
    {
        var (_, text) = HtmlText.Convert(Page);

        Assert.Contains("```\nif (x)\n", text);
        Assert.Contains("\n        go();\n", text);
    }

    [Fact]
    public void WithoutMain_UsesTheBody()
    {
        var (title, text) = HtmlText.Convert("<html><body><div>Just a page</div></body></html>");

        Assert.Equal(string.Empty, title);
        Assert.Equal("Just a page", text);
    }

    [Theory]
    [InlineData("text/html", true)]
    [InlineData("application/xhtml+xml", true)]
    [InlineData("application/json", false)]
    [InlineData(null, false)]
    public void IsHtml_KnowsAPage(string? mediaType, bool expected) =>
        Assert.Equal(expected, HtmlText.IsHtml(mediaType));
}
