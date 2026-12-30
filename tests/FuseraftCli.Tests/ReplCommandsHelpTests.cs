using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplCommandsHelpTests
{
    [Fact]
    public void ShortHelp_NamesOnlyCommandsThatExist()
    {
        var all = ReplCommands.HostCommands.Select(c => c.Usage.Split(' ')[0]).ToHashSet();
        Assert.All(ReplCommands.EverydayCommands, c => Assert.Contains(c, all));
    }

    [Fact]
    public void EveryBuiltInCommand_IsInTheFullHelp()
    {
        var documented = ReplCommands.HostCommands.Select(c => c.Usage.Split(' ')[0])
            .Concat(["/theme", "/dock", "/paste", "/exit"]).ToHashSet();
        Assert.All(ReplLineReader.SlashCommands, c => Assert.Contains(c, documented));
    }

    [Fact]
    public void HelpTopics_AreTheOnesCompletionOffers()
    {
        var completed = ReplLineReader.SubCommands["/help"].Where(t => t != "all");
        Assert.Equal(ReplCommands.HelpTopics.Where(t => t != "yours").Order(), completed.Where(t => t != "yours").Order());
    }

    [Fact]
    public void UnknownTopic_SuggestsTheClosest() =>
        Assert.Contains("Did you mean /help safety?", ReplCommands.UnknownHelpTopic("saftey"));

    [Fact]
    public void UnknownTopic_ListsTheTopics() =>
        Assert.Contains("Topics: chats, work", ReplCommands.UnknownHelpTopic("banana"));
}
