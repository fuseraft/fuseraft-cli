using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Infrastructure.Context;

namespace FuseraftCli.Tests;

public sealed class ContextOverviewTests
{
    private static ChatMessage Read(string id, string path) =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, "read_file", new Dictionary<string, object?> { ["path"] = path })]);

    private static ChatMessage Result(string id, int chars) =>
        new(ChatRole.Tool, [new FunctionResultContent(id, new string('x', chars))]);

    // Big.cs read first and never named again; Used.cs named in a later reply; Young.cs read last.
    private static List<ChatMessage> Chat() =>
    [
        new(ChatRole.User, "go"),
        Read("c1", "src/Big.cs"), Result("c1", 40_000),
        Read("c2", "src/Used.cs"), Result("c2", 12_000),
        new(ChatRole.Assistant, "Used.cs has the bug."),
        new(ChatRole.Assistant, "Still looking."),
        new(ChatRole.Assistant, "Almost there."),
        Read("c3", "src/Young.cs"), Result("c3", 9_000),
    ];

    [Fact]
    public void Items_BiggestFirst_WithUse()
    {
        var items = ContextOverview.Items(Chat(), new ContextPins());

        Assert.Equal(["read_file(src/Big.cs)", "read_file(src/Used.cs)", "read_file(src/Young.cs)"], items.Select(i => i.Label));
        Assert.True(items[0].Unused);
        Assert.False(items[1].Unused);
        Assert.False(items[2].Unused);
        Assert.Equal("Big.cs", items[0].Target);
    }

    [Fact]
    public void Items_TargetStaysSpecificWhenTwoPathsShareAName()
    {
        var chat = new List<ChatMessage>
        {
            Read("c1", "src/a/Big.cs"), Result("c1", 8_000),
            Read("c2", "src/b/Big.cs"), Result("c2", 8_000),
        };
        Assert.All(ContextOverview.Items(chat, new ContextPins()), i => Assert.StartsWith("src/", i.Target));
    }

    [Fact]
    public void Items_NoTarget_WhenItsPathIsInsideOthers()
    {
        var chat = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "list_directory", new Dictionary<string, object?> { ["path"] = "src" })]),
            Result("c1", 8_000),
            Read("c2", "src/Foo.cs"), Result("c2", 1_000),
        };
        Assert.Equal("", ContextOverview.Items(chat, new ContextPins())[0].Target);
    }

    [Fact]
    public void Items_UseIsPerResult_InAParallelBatch()
    {
        var chat = new List<ChatMessage>
        {
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "src/A.cs" }),
                new FunctionCallContent("c2", "read_file", new Dictionary<string, object?> { ["path"] = "src/B.cs" }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('a', 40_000)), new FunctionResultContent("c2", new string('b', 4_000))]),
            new(ChatRole.Assistant, "B.cs has it."),
            new(ChatRole.Assistant, "Yes."),
            new(ChatRole.Assistant, "Done."),
        };
        var items = ContextOverview.Items(chat, new ContextPins());
        Assert.True(items[0].Unused);
        Assert.False(items[1].Unused);
    }

    [Fact]
    public void Suggest_DropsBigUnusedResults_WhenTheContextIsFilling()
    {
        var items = ContextOverview.Items(Chat(), new ContextPins());

        var full = ContextOverview.Suggest(items, used: 0.5, compactAt: 0.75, budget: 200_000, new Dictionary<string, int>(), new ContextPins(), new ContextEfficiency());
        Assert.Equal("/context drop Big.cs", Assert.Single(full).Command);
        Assert.Contains("frees ~10K tokens", full[0].Why);

        var roomy = ContextOverview.Suggest(items, used: 0.1, compactAt: 0.75, budget: 200_000, new Dictionary<string, int>(), new ContextPins(), new ContextEfficiency());
        Assert.Empty(roomy);
    }

    [Fact]
    public void Suggest_SkipsResultsAlreadyCutFromRequests()
    {
        var items = ContextOverview.Items(Chat(), new ContextPins(), outOfRequest: new HashSet<string> { "c1" });
        Assert.True(items[0].Shortened);
        Assert.Contains("shortened in requests", new ContextOverview { Budget = 1, Largest = items }.ToMarkdown());
        Assert.Empty(ContextOverview.Suggest(items, used: 0.5, compactAt: 0.75, budget: 200_000,
            new Dictionary<string, int>(), new ContextPins(), new ContextEfficiency()));
    }

    [Fact]
    public void Suggest_PinsWhatKeepsBeingRefetched_UnlessPinned()
    {
        var pins = new ContextPins();
        var refetched = new Dictionary<string, int> { ["src/Hot.cs"] = 2 };

        var s = ContextOverview.Suggest([], 0.1, 0.75, 200_000, refetched, pins, new ContextEfficiency());
        Assert.Equal("/context pin src/Hot.cs", Assert.Single(s).Command);
        Assert.Contains("twice", s[0].Why);

        pins.Pin("Hot.cs");
        Assert.Empty(ContextOverview.Suggest([], 0.1, 0.75, 200_000, refetched, pins, new ContextEfficiency()));
    }

    [Fact]
    public void Suggest_CompactOnlyWhenAutoCompactionIsOff() =>
        Assert.Equal("/compact", Assert.Single(
            ContextOverview.Suggest([], 0.8, compactAt: null, 200_000, new Dictionary<string, int>(), new ContextPins(), new ContextEfficiency())).Command);

    [Fact]
    public void Suggest_PointsAtTheCacheReport_WhenOneCauseDominatesMisses()
    {
        var e = new ContextEfficiency
        {
            Requests = 10, PromptTokens = 100_000, CachedTokens = 20_000,
            PrefixBreaks = new Dictionary<string, int> { ["in_turn_trim"] = 6, ["tools"] = 1 },
        };
        var s = Assert.Single(ContextOverview.Suggest([], 0.2, 0.75, 200_000, new Dictionary<string, int>(), new ContextPins(), e));
        Assert.Equal("fuseraft log cache", s.Command);
        Assert.Contains("trimming within a turn (6)", s.Why);
    }

    [Fact]
    public void TurnsLeft_CountsToAutoCompaction()
    {
        var o = new ContextOverview { Tokens = 50_000, Budget = 100_000, CompactAt = 0.75, TokensPerTurn = 5_000 };
        Assert.Equal(5, o.TurnsLeft);
        Assert.Equal(10, (o with { CompactAt = null }).TurnsLeft);
        Assert.Contains("likely reached next turn", (o with { Tokens = 72_000 }).ToMarkdown());
    }

    [Fact]
    public void ToMarkdown_HasEverySection()
    {
        var o = new ContextOverview
        {
            Tokens = 50_000, Budget = 100_000, IsActual = true, BudgetSource = "provider", CompactAt = 0.75, Turns = 3, Messages = 12,
            Composition = [("system prompt", 6_000, null), ("tool results", 30_000, null)],
            Largest = [new ContextResult("read_file(src/Big.cs)", "Big.cs", 10_000, Pinned: false, Dropped: false, Unused: true)],
            Efficiency = ["53% of 90K prompt tokens served from cache over 5 requests", "~17K tool-result tokens resent"],
            Cache = new CacheLifetime { WarmAfter = TimeSpan.FromMinutes(40) },
            Suggestions = [new ContextSuggestion("/context drop Big.cs", "frees ~10K tokens")],
        };
        var md = o.ToMarkdown();

        Assert.Contains("### Context — 50% full", md);
        Assert.Contains("|", md.Split('\n')[2]);
        Assert.Contains("auto-compacts at 75%", md);
        Assert.Contains("- `/context drop Big.cs` — frees ~10K tokens", md);
        Assert.Contains("| `read_file(src/Big.cs)` | ~10K | not named since |", md);
        Assert.Contains("stays warm ~40 min (learned)", md);
        Assert.Contains("- ~17K tool-result tokens resent", md);
    }
}
