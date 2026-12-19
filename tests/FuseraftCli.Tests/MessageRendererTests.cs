using Spectre.Console;
using fuseraft.Cli.Display;

namespace FuseraftCli.Tests;

public sealed class MessageRendererTests
{
    private static string[] Header(int width, IReadOnlyList<string>? included = null, IEnumerable<string>? plugins = null)
    {
        var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(output),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
        });
        console.Profile.Width = width;
        console.Write(MessageRenderer.BuildReplHeader(
            "grok-4.7", "/w/fuseraft-cli", plugins ?? ["Search", "Shell"], "906d9aed", 0, 0, branch: "main", includedRoots: included));
        return [.. output.ToString().ReplaceLineEndings("\n").TrimEnd().Split('\n').Select(l => l.TrimEnd())];
    }

    private static int ValueColumn(string[] lines) =>
        lines.Single(l => l.Contains("Model:")).IndexOf("grok-4.7", StringComparison.Ordinal);

    [Fact]
    public void Each_included_directory_gets_its_own_line_under_the_first()
    {
        var lines = Header(80, ["/w/fuseraft-web", "/w/fuseraft-vscode/"]);

        var first  = Array.FindIndex(lines, l => l.Contains("Included:"));
        Assert.Contains("/w/fuseraft-web", lines[first]);
        Assert.DoesNotContain("vscode", lines[first]);
        Assert.Equal(ValueColumn(lines), lines[first + 1].IndexOf("/w/fuseraft-vscode/", StringComparison.Ordinal));
        Assert.DoesNotContain("Included:", lines[first + 1]);
    }

    [Fact]
    public void A_value_too_long_for_the_width_wraps_under_its_own_column()
    {
        var lines = Header(40, plugins: ["Search", "Todo", "Ask", "FileSystem", "Shell", "Git", "Session", "Subagent"]);

        var at = Array.FindIndex(lines, l => l.Contains("Plugins:"));
        var continuation = lines[at + 1];
        Assert.DoesNotContain("Session:", continuation);
        Assert.Equal(ValueColumn(lines), continuation.TakeWhile(c => c is ' ' or '│').Count());
    }

    [Fact]
    public void Without_included_directories_there_is_no_included_line() =>
        Assert.DoesNotContain(Header(80), l => l.Contains("Included:"));
}
