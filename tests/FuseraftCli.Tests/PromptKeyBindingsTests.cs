using fuseraft.Cli.Tui;
using Terminal.Gui.Drivers;

namespace FuseraftCli.Tests;

public sealed class PromptKeyBindingsTests
{
    [Theory]
    [InlineData("enter", KeyCode.Enter)]
    [InlineData("ctrl+j", KeyCode.J | KeyCode.CtrlMask)]
    [InlineData("Alt+Enter", KeyCode.Enter | KeyCode.AltMask)]
    [InlineData("ctrl+shift+s", KeyCode.S | KeyCode.CtrlMask | KeyCode.ShiftMask)]
    [InlineData("f5", KeyCode.F5)]
    [InlineData("up", KeyCode.CursorUp)]
    [InlineData("7", KeyCode.D7)]
    public void Parse_ReadsKeyNames(string text, KeyCode expected) => Assert.Equal(expected, PromptKeyBindings.Parse(text, out _));

    [Theory]
    [InlineData("hyper+x", "isn't ctrl, alt or shift")]
    [InlineData("ctrl+", "isn't a key")]
    [InlineData("ctrl+banana", "isn't a key name")]
    public void Parse_ExplainsBadKeys(string text, string error)
    {
        Assert.Null(PromptKeyBindings.Parse(text, out var problem));
        Assert.Contains(error, problem);
    }

    [Fact]
    public void Defaults_MatchTheBuiltInKeys()
    {
        var keys = PromptKeyBindings.Default;
        Assert.True(keys.Is("submit", KeyCode.Enter));
        Assert.True(keys.Is("newline", KeyCode.J | KeyCode.CtrlMask));
        Assert.True(keys.Is("newline", KeyCode.Enter | KeyCode.AltMask));
        Assert.True(keys.Is("clearLine", KeyCode.U | KeyCode.CtrlMask));
        Assert.True(keys.Is("acceptSuggestion", KeyCode.Tab));
        Assert.Empty(keys.Problems);
    }

    [Fact]
    public void File_RebindsActions_AndReportsBadEntriesKeepingDefaults()
    {
        var keys = PromptKeyBindings.Load("""
            {
              // Enter makes a line; Ctrl+S sends.
              "submit": "ctrl+s",
              "newline": ["enter"],
              "clearLine": ["meta+banana"],
              "teleport": "ctrl+t"
            }
            """);
        Assert.True(keys.Is("submit", KeyCode.S | KeyCode.CtrlMask));
        Assert.False(keys.Is("submit", KeyCode.Enter));
        Assert.True(keys.Is("newline", KeyCode.Enter));
        Assert.True(keys.Is("clearLine", KeyCode.U | KeyCode.CtrlMask));
        Assert.Contains(keys.Problems, p => p.Contains("clearLine"));
        Assert.Contains(keys.Problems, p => p.Contains("unknown action 'teleport'"));
    }

    [Fact]
    public void InvalidJson_FallsBackToDefaults()
    {
        var keys = PromptKeyBindings.Load("{ nope");
        Assert.True(keys.Is("submit", KeyCode.Enter));
        Assert.Contains("isn't valid JSON", Assert.Single(keys.Problems));
    }
}
