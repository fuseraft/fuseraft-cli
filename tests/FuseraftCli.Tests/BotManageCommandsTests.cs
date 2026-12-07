using fuseraft.Cli.Commands.Bot;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

public sealed class BotManageCommandsTests
{
    [Fact]
    public void New_bot_file_parses_back_to_what_was_asked()
    {
        var settings = new BotNewSettings
        {
            Name    = "medic",
            Model   = "grok-4.7",
            Tools   = "read_file, write_file",
            Cron    = ["0 9 * * 1-5"],
            Event   = ["ciFailed"],
            Allow   = ["shell: dotnet test", "git_commit"],
            Worktree = true,
        };
        var content = BotNewCommand.Render("medic", "Keeps main: green", "main's CI passes", settings);

        var problems = new List<string>();
        Assert.True(BotDefinitionLoader.TryParse("/p/.fuseraft/bots/medic.md", content, out var bot, problems), string.Join("\n", problems));
        Assert.Equal("Keeps main: green", bot!.Description);
        Assert.Equal("main's CI passes", bot.Goal);
        Assert.Equal("grok-4.7", bot.Model);
        Assert.Equal(["read_file", "write_file"], bot.Tools);
        Assert.Equal(["0 9 * * 1-5", null], bot.Triggers.Select(t => t.Cron));
        Assert.Equal(BotEvents.CiFailed, bot.Triggers[1].Event);
        Assert.Equal(["shell: dotnet test", "git_commit"], bot.Allow);
        Assert.Equal(BotWorkspace.Worktree, bot.Workspace);
        Assert.Equal(BotBudget.Default, bot.Budget);
        Assert.Contains("You are medic, a bot.", bot.Instructions);
    }

    [Fact]
    public void Minimal_new_bot_has_no_tools_or_triggers()
    {
        var content = BotNewCommand.Render("tidy", "d", "g", new BotNewSettings { Name = "tidy" });
        var problems = new List<string>();
        Assert.True(BotDefinitionLoader.TryParse("/p/tidy.md", content, out var bot, problems), string.Join("\n", problems));
        Assert.Null(bot!.Tools);
        Assert.Empty(bot.Triggers);
    }

    [Theory]
    [InlineData("tools: ['*']\ntriggers:\n  - event: issueOpened", true)]
    [InlineData("tools: [write_file]\ntriggers:\n  - event: ciFailed", true)]
    [InlineData("triggers:\n  - event: issueOpened", false)]
    [InlineData("tools: ['*']\ntriggers:\n  - event: mail\n  - cron: '0 9 * * *'", false)]
    public void Changing_bots_woken_by_GitHub_get_a_warning(string frontmatter, bool warned)
    {
        var content = $"---\ndescription: d\ngoal: g\n{frontmatter}\n---\nBody";
        var problems = new List<string>();
        Assert.True(BotDefinitionLoader.TryParse("/p/.fuseraft/bots/b.md", content, out var bot, problems), string.Join("\n", problems));
        Assert.Equal(warned, BotCli.ExposureWarning(bot!) is not null);
    }
}
