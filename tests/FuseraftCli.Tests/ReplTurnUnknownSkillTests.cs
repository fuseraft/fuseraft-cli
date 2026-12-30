using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplTurnUnknownSkillTests
{
    [Fact]
    public void UnknownSkill_Misspelt_SuggestsTheSkill() =>
        Assert.Contains("Did you mean $commit?", ReplTurn.UnknownSkillMessage("comit", ["commit", "review"], "Available: commit, review"));

    [Fact]
    public void UnknownSkill_NothingClose_ListsTheSkills() =>
        Assert.Contains("Available: commit", ReplTurn.UnknownSkillMessage("banana", ["commit"], "Available: commit"));

    [Fact]
    public void NoName_ShowsUsage() =>
        Assert.Contains("Usage: $<skill-name>", ReplTurn.UnknownSkillMessage("", ["commit"], "Available: commit"));
}
