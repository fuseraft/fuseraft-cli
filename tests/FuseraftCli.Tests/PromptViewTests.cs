using fuseraft.Cli.Tui;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;

namespace FuseraftCli.Tests;

public sealed class PromptViewTests
{
    [Theory]
    [InlineData(KeyCode.Enter | KeyCode.CtrlMask)]
    [InlineData(KeyCode.J | KeyCode.CtrlMask)]
    [InlineData(KeyCode.Enter | KeyCode.AltMask)]
    [InlineData(KeyCode.Enter | KeyCode.ShiftMask)]
    public void New_line_keys_start_a_line_instead_of_sending(KeyCode key)
    {
        var prompt = new PromptView();
        string? sent = null;
        prompt.Sent += text => sent = text;
        prompt.Insert("first");

        prompt.NewKeyDownEvent(new Key(key));
        prompt.Insert("second");

        Assert.Null(sent);
        Assert.Equal("first\nsecond", prompt.Text.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Enter_sends()
    {
        var prompt = new PromptView();
        string? sent = null;
        prompt.Sent += text => sent = text;
        prompt.Insert("hello");

        prompt.NewKeyDownEvent(Key.Enter);

        Assert.Equal("hello", sent);
    }

    private static PromptView WithCompletion()
    {
        var prompt = new PromptView { Completion = new PromptCompletion { Skills = () => ["review", "release-notes"] } };
        return prompt;
    }

    private static void Type(PromptView prompt, string text)
    {
        prompt.Insert(text);
        prompt.Suggest();
    }

    [Fact]
    public void A_completed_skill_is_followed_by_a_space_so_its_arguments_can_be_typed()
    {
        var prompt = WithCompletion();
        string? sent = null;
        prompt.Sent += text => sent = text;

        Type(prompt, "$rev");
        prompt.NewKeyDownEvent(Key.Tab);
        Type(prompt, "check @a.py");
        prompt.NewKeyDownEvent(Key.Enter);

        Assert.Equal("$review check @a.py", sent);
    }

    [Fact]
    public void Enter_after_a_completed_skill_sends_it()
    {
        var prompt = WithCompletion();
        string? sent = null;
        prompt.Sent += text => sent = text;

        Type(prompt, "$rev");
        prompt.NewKeyDownEvent(Key.Enter);
        prompt.NewKeyDownEvent(Key.Enter);

        Assert.Equal("$review", sent?.Trim());
    }

    [Fact]
    public void A_completed_command_gets_no_space_so_Enter_still_sends_it()
    {
        var prompt = WithCompletion();
        string? sent = null;
        prompt.Sent += text => sent = text;

        Type(prompt, "/hit");
        prompt.NewKeyDownEvent(Key.Tab);
        prompt.NewKeyDownEvent(Key.Enter);

        Assert.Equal("/hitl", sent);
    }
}
