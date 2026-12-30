using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplCommandsUnknownCommandTests
{
    [Fact]
    public void UnknownCommand_NamedLikeASkill_SuggestsTheSkill()
    {
        var markup = ReplCommands.UnknownCommandMarkup("/commit", ["review-pr", "commit"]);

        Assert.Contains("Unknown command:", markup);
        Assert.Contains("did you mean $commit?", markup);
    }

    [Fact]
    public void UnknownCommand_MatchesTheSkillIgnoringCase_AndNamesItAsWritten()
    {
        var markup = ReplCommands.UnknownCommandMarkup("/commit", ["Commit"]);

        Assert.Contains("$Commit?", markup);
    }

    [Fact]
    public void UnknownCommand_WithNoSuchSkill_PointsAtHelp()
    {
        var markup = ReplCommands.UnknownCommandMarkup("/nope", ["commit"]);

        Assert.Contains("type /help for commands", markup);
        Assert.DoesNotContain("did you mean", markup);
    }

    [Fact]
    public void UnknownCommand_EscapesMarkupInWhatWasTyped()
    {
        var markup = ReplCommands.UnknownCommandMarkup("/[red]x", []);

        Assert.Contains("[[red]]x", markup);
    }
}
