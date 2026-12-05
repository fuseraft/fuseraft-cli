using Microsoft.Extensions.AI;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Agents;
using fuseraft.Infrastructure.Context;
using fuseraft.Orchestration.Context;

namespace FuseraftCli.Tests;

public sealed class ContextUseTests
{
    // Rounds of: a read of a file, its result, then the model's reply. Each reply names the files in `mentions`.
    private static List<ChatMessage> Rounds(params (string Path, string? Mentions)[] rounds)
    {
        var list = new List<ChatMessage> { new(ChatRole.User, "go") };
        for (var i = 0; i < rounds.Length; i++)
        {
            list.Add(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"c{i}", "read_file", new Dictionary<string, object?> { ["path"] = rounds[i].Path })]));
            list.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", $"body of {rounds[i].Path}\n" + new string('x', 2_000))]));
            list.Add(new ChatMessage(ChatRole.Assistant, rounds[i].Mentions ?? "noted"));
        }
        return list;
    }

    private static List<int> ResultIndices(List<ChatMessage> list) =>
        [.. Enumerable.Range(0, list.Count).Where(i => list[i].Role == ChatRole.Tool)];

    private static string CallIdAt(List<ChatMessage> list, int index) =>
        list[index].Contents.OfType<FunctionResultContent>().Single().CallId;

    [Fact]
    public void CutOrder_UnusedFirst_RecentlyNamedLast_YoungAtTheEnd()
    {
        var list = Rounds(
            ("src/Used.cs", null),    // c0, named again by the last old reply
            ("src/Unused.cs", null),  // c1, never named
            ("src/Other.cs", "Used.cs needs the fix"),  // c2, never named
            ("src/Young1.cs", null), ("src/Young2.cs", null), ("src/Young3.cs", null));

        var order = ContextUse.CutOrder(list, ResultIndices(list)).Select(i => CallIdAt(list, i)).ToList();

        // Each round here is two assistant messages (the call and the reply), so only c5 is young.
        Assert.Equal(["c1", "c2", "c3", "c4", "c0", "c5"], order);
    }

    [Fact]
    public void CutOrder_Pinned_IsLeftOut()
    {
        var list = Rounds(("src/Keep.cs", null), ("src/Drop.cs", null), ("a.cs", null), ("b.cs", null), ("c.cs", null));
        var pins = new ContextPins();
        pins.Pin("Keep.cs");

        var order = ContextUse.CutOrder(list, ResultIndices(list), pins).Select(i => CallIdAt(list, i));
        Assert.DoesNotContain("c0", order);
    }

    [Fact]
    public void CutOrder_NotByUse_KeepsOldestFirst()
    {
        var list = Rounds(("src/Used.cs", null), ("src/Unused.cs", "Used.cs"), ("a.cs", null), ("b.cs", null), ("c.cs", null));
        var order = ContextUse.CutOrder(list, ResultIndices(list), byUse: false);
        Assert.Equal(ResultIndices(list), order);
    }

    [Fact]
    public void TrimInTurnContext_ByUse_KeepsTheResultStillInUse()
    {
        var list = Rounds(("src/Used.cs", null), ("src/Unused.cs", null), ("a.cs", "Used.cs again"), ("b.cs", null), ("c.cs", null), ("d.cs", null));
        var budget = AgentContextCompactionFilters.EstimateTotalChars(list) - 1_000;

        var byAge = AgentContextCompactionFilters.TrimInTurnContext(list, budget).ToList();
        var byUse = AgentContextCompactionFilters.TrimInTurnContext(list, budget, byUse: true).ToList();

        static string Result(List<ChatMessage> l, int i) => l[i].Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Assert.Contains("ELIDED", Result(byAge, 2));       // oldest first cut src/Used.cs
        Assert.Contains("body of src/Used.cs", Result(byUse, 2));
        Assert.Contains("ELIDED", Result(byUse, 5));       // src/Unused.cs went instead
    }

    [Fact]
    public void TrimInTurnContext_Pinned_IsNeverShortened()
    {
        var list = Rounds(("src/Keep.cs", null), ("b.cs", null));
        var pins = new ContextPins();
        pins.Pin("Keep.cs");

        var trimmed = AgentContextCompactionFilters.TrimInTurnContext(list, 300, pins: pins).ToList();
        Assert.Contains("body of src/Keep.cs", trimmed[2].Contents.OfType<FunctionResultContent>().Single().Result!.ToString());
    }

    [Fact]
    public void WindowTrimmer_ByUse_EvictsTheUnusedResult()
    {
        var list = Rounds(("src/Used.cs", null), ("src/Unused.cs", null), ("a.cs", "Used.cs again"), ("b.cs", null), ("c.cs", null), ("d.cs", null));
        var budget = new ContextBudgetConfig { MaxToolResultTokens = 2_500, InTurnToolWindow = 2 };

        var (byAge, _) = ToolResultWindowTrimmer.ApplyWithManifest(list, budget);
        var (byUse, _) = ToolResultWindowTrimmer.ApplyWithManifest(list, budget, byUse: true);

        static string Result(IList<ChatMessage> l, int i) => l[i].Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Assert.StartsWith(ToolResultWindowTrimmer.TombstonePrefix, Result(byAge, 2));
        Assert.Contains("body of src/Used.cs", Result(byUse, 2));
        Assert.StartsWith(ToolResultWindowTrimmer.TombstonePrefix, Result(byUse, 5));
    }

    [Fact]
    public void WithoutDropped_ReplacesOnlyDroppedResults()
    {
        var list = Rounds(("a.cs", null), ("b.cs", null));
        var pins = new ContextPins();
        pins.Drop(["c0"]);

        var sent = AgentMiddlewareBuilder.WithoutDropped(list, pins);
        Assert.Equal(ContextPins.DroppedNote, sent[2].Contents.OfType<FunctionResultContent>().Single().Result);
        Assert.Same(list[5], sent[5]);
        Assert.Matches(ElisionMarkers.PlaceholderTail, ContextPins.DroppedNote);
    }

    // Many rounds of small results with long calls: the char trim can only shorten results, so the call frames alone stay
    // over the budget unless the tool-pair window folds old rounds.
    private static List<ChatMessage> CallHeavyTurn(int rounds)
    {
        var list = new List<ChatMessage> { new(ChatRole.User, "go") };
        for (var i = 0; i < rounds; i++)
        {
            list.Add(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"c{i}", "shell_run", new Dictionary<string, object?> { ["command"] = $"step {i} " + new string('a', 400) })]));
            list.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", "ok")]));
        }
        return list;
    }

    [Fact]
    public async Task TrimNearBudget_ByUse_StillFoldsOldRoundsWhenCallsAloneAreOverBudget()
    {
        var list = CallHeavyTurn(100);
        var budget = AgentContextCompactionFilters.EstimateTotalChars(list) / 4;

        var trimmed = (await AgentContextCompactionFilters.TrimNearBudget(list, maxInTurnToolPairs: 12, budget, byUse: true)).ToList();
        Assert.True(AgentContextCompactionFilters.EstimateTotalChars(trimmed) <= budget);
    }

    [Fact]
    public async Task TrimNearBudget_Fixed_WithAPin_KeepsThePinnedResult()
    {
        var list = Rounds(("src/Keep.cs", null), ("a.cs", null), ("b.cs", null), ("c.cs", null), ("d.cs", null), ("e.cs", null));
        var pins = new ContextPins();
        pins.Pin("Keep.cs");
        var budget = AgentContextCompactionFilters.EstimateTotalChars(list) / 2;

        var trimmed = (await AgentContextCompactionFilters.TrimNearBudget(list, maxInTurnToolPairs: 2, budget, pins: pins)).ToList();
        Assert.Contains(trimmed.SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            r => r.Result?.ToString()?.StartsWith("body of src/Keep.cs") == true);
    }
}
