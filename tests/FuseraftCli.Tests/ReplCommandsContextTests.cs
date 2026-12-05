using fuseraft.Cli.Commands.Repl;
using Microsoft.Extensions.AI;
using fuseraft.Infrastructure.Context;

namespace FuseraftCli.Tests;

public sealed class ReplCommandsContextTests
{
    [Fact]
    public void EfficiencyLines_NoRequests_IsEmpty() =>
        Assert.Empty(ReplCommands.EfficiencyLines(new ContextEfficiency()));

    [Fact]
    public void EfficiencyLines_NamesEachCost()
    {
        var lines = ReplCommands.EfficiencyLines(new ContextEfficiency
        {
            Requests = 12, PromptTokens = 1_200_000, CachedTokens = 960_000,
            ResentTokens = 40_000, UnreferencedResentTokens = 12_000,
            Offloads = 2, OffloadedTokens = 30_000, Retrievals = 1, RetrievalTokens = 1_500,
            Evictions = 3, EvictedTokens = 9_000,
            EvictionsByKind = new Dictionary<string, int> { [ContextCutKind.Shortened] = 2, [ContextCutKind.Dropped] = 1 },
            Refetches = 1, RefetchTokens = 2_000,
        });

        var all = string.Join("\n", lines);
        Assert.Equal(5, lines.Count);
        Assert.Contains("of 1.2M prompt tokens served from cache over 12 requests", all);
        Assert.Contains("~12K of them for results never named again", all);
        Assert.Contains("~1.5K read back in 1 read", all);
        Assert.Contains("2 shortened, 1 dropped", all);
        Assert.Contains("1 re-fetch of a cut result", all);
    }

    [Fact]
    public void EfficiencyLines_ReadBacksWithoutOffloads_AreShown()
    {
        var lines = ReplCommands.EfficiencyLines(new ContextEfficiency { Requests = 2, Retrievals = 2, RetrievalTokens = 5_000 });
        Assert.Contains("~5K tokens read back from saved tool output in 2 reads", string.Join("\n", lines));
    }

    [Fact]
    public void EfficiencyLines_NoCacheReported_SaysSo()
    {
        var lines = ReplCommands.EfficiencyLines(new ContextEfficiency { Requests = 1 });
        Assert.Contains("no cache usage reported", Assert.Single(lines));
    }

    private static List<ChatMessage> Chat() =>
    [
        new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "src/Big.cs" })]),
        new(ChatRole.Tool, [new FunctionResultContent("c1", new string('b', 8_000))]),
        new(ChatRole.Assistant, [new FunctionCallContent("c2", "shell_run", new Dictionary<string, object?> { ["command"] = "dotnet test" })]),
        new(ChatRole.Tool, [new FunctionResultContent("c2", new string('t', 4_000))]),
        new(ChatRole.Assistant, [new FunctionCallContent("c3", "read_file", new Dictionary<string, object?> { ["path"] = "src/Tiny.cs" })]),
        new(ChatRole.Tool, [new FunctionResultContent("c3", "tiny")]),
    ];

    [Fact]
    public void ContextSteer_PinListUnpin()
    {
        var pins = new ContextPins();
        Assert.Contains("Nothing is pinned", ReplCommands.ContextSteer(pins, Chat(), "pin", ""));
        Assert.Contains("Pinned 'Big.cs'", ReplCommands.ContextSteer(pins, Chat(), "pin", "Big.cs"));
        Assert.Contains("already pinned", ReplCommands.ContextSteer(pins, Chat(), "pin", "Big.cs"));
        Assert.Contains("Pinned: Big.cs", ReplCommands.ContextSteer(pins, Chat(), "pin", ""));
        Assert.Contains("Unpinned", ReplCommands.ContextSteer(pins, Chat(), "unpin", "Big.cs"));
        Assert.Contains("isn't pinned", ReplCommands.ContextSteer(pins, Chat(), "unpin", "Big.cs"));
    }

    [Fact]
    public void ContextSteer_Drop_DropsMatchingResultsOnce()
    {
        var pins = new ContextPins();
        Assert.Contains("Dropped 1 tool result for 'Big.cs'", ReplCommands.ContextSteer(pins, Chat(), "drop", "Big.cs"));
        Assert.True(pins.IsDropped("c1"));
        Assert.False(pins.IsDropped("c2"));
        Assert.Contains("already dropped", ReplCommands.ContextSteer(pins, Chat(), "drop", "Big.cs"));
        Assert.Contains("No tool results", ReplCommands.ContextSteer(pins, Chat(), "drop", "Nope.cs"));
        Assert.Contains("Usage", ReplCommands.ContextSteer(pins, Chat(), "drop", ""));
    }
}
