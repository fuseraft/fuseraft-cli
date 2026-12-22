using ReplPrompt = fuseraft.Cli.Commands.Repl.SystemPromptBuilder;

namespace FuseraftCli.Tests;

/// <summary>The work profile swaps the REPL prompt's coding identity and guidance for one about documents and files.</summary>
public sealed class ReplSystemPromptProfileTests
{
    private static string Prompt(string? profile) => new ReplPrompt()
        .AddIdentity("test-model", toolCount: 10, profile: profile)
        .AddToolGuidance(toolCount: 10, profile)
        .Build();

    [Fact]
    public void Work_TalksAboutDocuments_NotCode()
    {
        var prompt = Prompt("work");

        Assert.Contains("documents, spreadsheets, presentations", prompt);
        Assert.Contains("write_xlsx", prompt);
        Assert.Contains("todo_write", prompt);
        Assert.Contains("may not be technical", prompt);
        Assert.Contains("not with a skill, a script or the shell", prompt);
        Assert.DoesNotContain("coding", prompt);
        Assert.DoesNotContain("search_symbol", prompt);
        Assert.DoesNotContain("git", prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Coding_KeepsTheCodingPrompt()
    {
        Assert.Contains("precise coding and research assistant", Prompt(null));
        Assert.Contains("search_symbol", Prompt(null));
    }

    [Fact]
    public void ACustomPrompt_StillWins()
    {
        var prompt = new ReplPrompt().AddIdentity("test-model", toolCount: 10, customPrompt: "Be a pirate.", profile: "work").Build();

        Assert.Equal("Be a pirate.", prompt);
    }

    [Fact]
    public void Coding_AsksWhichThingWasMeant_InsteadOfExploringOrDelegatingToGuess()
    {
        var prompt = Prompt(null);

        Assert.Contains("could reasonably mean several different things", prompt);
        Assert.Contains("this machine or the desktop session as well as this project", prompt);
        Assert.Contains("a subagent can't ask them", prompt);
        Assert.DoesNotContain("this machine or the desktop session as well as this project", Prompt("work"));
    }
}
