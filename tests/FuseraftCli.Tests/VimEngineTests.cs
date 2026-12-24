using fuseraft.Cli.Tui;

namespace FuseraftCli.Tests;

public sealed class VimEngineTests
{
    // Types keys in normal mode, starting with the caret at the given offset.
    private static (string Text, int Caret, VimEngine Vim, VimEngine.Result Last) Run(string text, int caret, string keys)
    {
        var vim = new VimEngine();
        vim.Normal();
        var last = VimEngine.Result.Handled;
        foreach (var k in keys)
            last = vim.Key(k.ToString(), ref text, ref caret);
        return (text, caret, vim, last);
    }

    [Fact]
    public void Escape_EntersNormalMode_AndStepsBack()
    {
        var vim = new VimEngine();
        var changed = VimEngine.Mode.Insert;
        vim.ModeChanged += m => changed = m;
        var caret = 3;
        vim.Escape("abc", ref caret);
        Assert.Equal(VimEngine.Mode.Normal, vim.Current);
        Assert.Equal(VimEngine.Mode.Normal, changed);
        Assert.Equal(2, caret);
        var text = "abc";
        Assert.Equal(VimEngine.Result.PassThrough, new VimEngine().Key("x", ref text, ref caret));
    }

    [Theory]
    [InlineData("hello world", 0, "w", 6)]
    [InlineData("hello world", 6, "b", 0)]
    [InlineData("hello world", 0, "e", 4)]
    [InlineData("hello world", 0, "$", 10)]
    [InlineData("  hello", 6, "^", 2)]
    [InlineData("  hello", 6, "0", 0)]
    [InlineData("abcdef", 0, "3l", 3)]
    [InlineData("one two three", 0, "2w", 8)]
    [InlineData("ab\ncd", 4, "gg", 0)]
    [InlineData("ab\ncd", 0, "G", 3)]
    [InlineData("abc\nxyz", 1, "j", 5)]
    public void Motions_MoveTheCaret(string text, int caret, string keys, int expected) =>
        Assert.Equal(expected, Run(text, caret, keys).Caret);

    [Theory]
    [InlineData("hello world", 0, "x", "ello world")]
    [InlineData("hello world", 0, "3x", "lo world")]
    [InlineData("hello world", 0, "dw", "world")]
    [InlineData("hello world", 6, "diw", "hello ")]
    [InlineData("hello world", 2, "D", "he")]
    [InlineData("hello world", 0, "de", " world")]
    [InlineData("one\ntwo\nthree", 4, "dd", "one\nthree")]
    [InlineData("one\ntwo\nthree", 0, "2dd", "three")]
    [InlineData("abc", 1, "rZ", "aZc")]
    [InlineData("hello world", 4, "X", "helo world")]
    public void Deletes_ChangeTheText(string text, int caret, string keys, string expected) =>
        Assert.Equal(expected, Run(text, caret, keys).Text);

    [Fact]
    public void Change_DeletesAndEntersInsertMode()
    {
        var (text, caret, vim, _) = Run("hello world", 0, "cw");
        Assert.Equal(" world", text);
        Assert.Equal(0, caret);
        Assert.Equal(VimEngine.Mode.Insert, vim.Current);

        var ciw = Run("say hello now", 5, "ciw");
        Assert.Equal("say  now", ciw.Text);
        Assert.Equal(4, ciw.Caret);

        var cc = Run("a\nbcd\ne", 3, "cc");
        Assert.Equal("a\n\ne", cc.Text);
        Assert.Equal(2, cc.Caret);
    }

    [Fact]
    public void YankAndPut_CharacterwiseAndLinewise()
    {
        Assert.Equal("hello hello world", Run("hello world", 0, "yeP").Text.Replace("hellohello", "hello hello"));
        Assert.Equal("one\none\ntwo", Run("one\ntwo", 0, "yyp").Text);
        Assert.Equal("two\none", Run("one\ntwo", 0, "ddp").Text);
    }

    [Fact]
    public void Undo_RestoresTheLastEdit()
    {
        Assert.Equal("hello world", Run("hello world", 0, "dwu").Text);
        Assert.Equal("hello world", Run("hello world", 0, "xxuu").Text);
    }

    [Fact]
    public void InsertCommands_PlaceTheCaret()
    {
        Assert.Equal((2, VimEngine.Mode.Insert), Pick(Run("  ab", 3, "I")));
        Assert.Equal((4, VimEngine.Mode.Insert), Pick(Run("  ab", 0, "A")));
        Assert.Equal((2, VimEngine.Mode.Insert), Pick(Run("abc", 1, "a")));
        var o = Run("ab\ncd", 0, "o");
        Assert.Equal("ab\n\ncd", o.Text);
        Assert.Equal(3, o.Caret);
        Assert.Equal("\nab", Run("ab", 1, "O").Text);

        static (int, VimEngine.Mode) Pick((string, int Caret, VimEngine Vim, VimEngine.Result) r) => (r.Caret, r.Vim.Current);
    }

    [Fact]
    public void EnterSubmits_AndJkAtTheEdgesWalkHistory()
    {
        var text = "ab";
        var caret = 0;
        var vim = new VimEngine();
        vim.Escape(text, ref caret);
        Assert.Equal(VimEngine.Result.Submit, vim.Key("enter", ref text, ref caret));
        Assert.Equal(VimEngine.Result.HistoryPrevious, vim.Key("k", ref text, ref caret));
        Assert.Equal(VimEngine.Result.HistoryNext, vim.Key("j", ref text, ref caret));
    }

    [Fact]
    public void UnknownKeysAndEmptyText_DoNothingHarmful()
    {
        Assert.Equal("", Run("", 0, "xddDwbe$pu").Text);
        Assert.Equal("abc", Run("abc", 0, "Q").Text);
    }
}
