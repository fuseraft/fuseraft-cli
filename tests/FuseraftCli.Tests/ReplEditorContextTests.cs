using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

// The messages here are what fuseraft-vscode's withContext (media/repl.js) writes.
public sealed class ReplEditorContextTests
{
    [Fact]
    public void A_message_without_context_is_left_alone()
    {
        var (message, context) = ReplEditorContext.Split("Why does this fail?");

        Assert.Equal("Why does this fail?", message);
        Assert.Empty(context);
    }

    [Fact]
    public void Every_kind_of_block_before_a_message_is_taken_off_in_order()
    {
        var text = "The file open in the user's editor: src/a.cs (lines 3-4 selected).\n\n"
                 + "The user referenced the following files which may be of interest in this message:\n1. /w/b.cs\n2. @\"/w/c.png\"\n\n"
                 + "The user selected src/big.cs (lines 1-900); it is too long to include here, so read those lines.\n\n"
                 + "The user selected this code from src/a.cs (lines 3-4):\n````csharp\nvar s = \"```\";\n\nreturn s;\n````\n\n"
                 + "Why does this fail?";

        var (message, context) = ReplEditorContext.Split(text);

        Assert.Equal("Why does this fail?", message);
        Assert.Equal(4, context.Count);
        Assert.StartsWith("The file open", context[0]);
        Assert.EndsWith("2. @\"/w/c.png\"", context[1]);
        Assert.StartsWith("The user selected src/big.cs", context[2]);
        Assert.EndsWith("return s;\n````", context[3]);
    }

    [Fact]
    public void A_skill_message_keeps_its_context_after_it()
    {
        var text = "$review check this \n\nThe file open in the user's editor: src/a.cs.";

        var (message, context) = ReplEditorContext.Split(text);

        Assert.Equal("$review check this", message);
        Assert.Equal(["The file open in the user's editor: src/a.cs."], context);
    }

    [Theory]
    [InlineData("The file open in the user's editor: src/a.cs.")] // no blank line, so no message follows a block
    [InlineData("The user selected this code from a.cs (lines 1-2):\n```\nx\n\nWhy?")] // the code block never closes
    [InlineData("$review \n\nnot context at all")]
    public void Text_that_only_looks_like_context_is_left_alone(string text)
    {
        var (message, context) = ReplEditorContext.Split(text);

        Assert.Equal(text, message);
        Assert.Empty(context);
    }

    [Fact]
    public void Windows_line_endings_read_the_same()
    {
        var (message, context) = ReplEditorContext.Split("The file open in the user's editor: a.cs.\r\n\r\nWhy?");

        Assert.Equal("Why?", message);
        Assert.Single(context);
    }
}
