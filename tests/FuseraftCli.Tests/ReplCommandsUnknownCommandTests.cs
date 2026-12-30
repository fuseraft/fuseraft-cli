using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplCommandsUnknownCommandTests
{
    private static readonly string[] Commands = ["/help", "/hitl", "/sessions", "/switch", "/tools disable <category>"];

    [Fact]
    public void UnknownCommand_NamedLikeASkill_SuggestsTheSkill()
    {
        var markup = ReplCommands.UnknownCommandMarkup("/commit", Commands, ["review-pr", "commit"]);

        Assert.Contains("Unknown command:", markup);
        Assert.Contains("did you mean $commit?", markup);
    }

    [Fact]
    public void UnknownCommand_MatchesTheSkillIgnoringCase_AndNamesItAsWritten() =>
        Assert.Contains("$Commit?", ReplCommands.UnknownCommandMarkup("/commit", Commands, ["Commit"]));

    [Fact]
    public void UnknownCommand_Misspelt_SuggestsTheCommand() =>
        Assert.Contains("did you mean /help?", ReplCommands.UnknownCommandMarkup("/hlep", Commands, []));

    [Fact]
    public void UnknownCommand_ASkillMisspelt_SuggestsTheSkill() =>
        Assert.Contains("did you mean $commit?", ReplCommands.UnknownCommandMarkup("/comit", Commands, ["commit"]));

    [Fact]
    public void UnknownCommand_WithNothingClose_PointsAtHelp()
    {
        var markup = ReplCommands.UnknownCommandMarkup("/banana", Commands, ["commit"]);

        Assert.Contains("type /help for commands", markup);
        Assert.DoesNotContain("did you mean", markup);
    }

    [Fact]
    public void UnknownCommand_EscapesMarkupInWhatWasTyped() =>
        Assert.Contains("[[red]]x", ReplCommands.UnknownCommandMarkup("/[red]x", Commands, []));
}
