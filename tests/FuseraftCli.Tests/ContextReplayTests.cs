using Microsoft.Extensions.AI;
using fuseraft.Infrastructure.Context;

namespace FuseraftCli.Tests;

public sealed class ContextReplayTests
{
    // A recorded chat: the agent reads Core.cs and keeps coming back to it while it reads one-off logs.
    private static List<ChatMessage> Recording()
    {
        var list = new List<ChatMessage> { new(ChatRole.System, "sys"), new(ChatRole.User, "fix Core") };
        list.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("core", "read_file", new Dictionary<string, object?> { ["path"] = "src/Core.cs" })]));
        list.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("core", "class Core\n" + new string('c', 6_000))]));
        for (var i = 0; i < 12; i++)
        {
            list.Add(new ChatMessage(ChatRole.Assistant,
                [new TextContent($"Core.cs line {i} looks wrong; checking log {i}."),
                 new FunctionCallContent($"log{i}", "read_file", new Dictionary<string, object?> { ["path"] = $"logs/run{i}.log" })]));
            list.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"log{i}", new string('l', 3_000))]));
        }
        list.Add(new ChatMessage(ChatRole.Assistant, "Fixed Core.cs."));
        return list;
    }

    [Fact]
    public async Task Replay_IsDeterministic()
    {
        var a = await ContextReplay.RunAsync(Recording(), budgetTokens: 8_000, ContextPolicyMode.Adaptive);
        var b = await ContextReplay.RunAsync(Recording(), budgetTokens: 8_000, ContextPolicyMode.Adaptive);
        Assert.Equal(a, b);
    }

    [Fact]
    public async Task Replay_CountsRequestsAndCuts()
    {
        var r = await ContextReplay.RunAsync(Recording(), budgetTokens: 8_000, ContextPolicyMode.Fixed);
        Assert.Equal(14, r.Requests);
        Assert.True(r.CutResults > 0);
        Assert.InRange(r.CacheableShare, 0.01, 1);
    }

    [Fact]
    public async Task Replay_ByUse_KeepsTheFileStillInUse()
    {
        var byAge = await ContextReplay.RunAsync(Recording(), budgetTokens: 8_000, ContextPolicyMode.Fixed);
        var byUse = await ContextReplay.RunAsync(Recording(), budgetTokens: 8_000, ContextPolicyMode.Adaptive);

        Assert.True(byAge.NeededAfterCut > 0, "oldest-first cuts Core.cs, which the replies keep naming");
        Assert.True(byUse.NeededAfterCut < byAge.NeededAfterCut);
    }

    [Fact]
    public async Task Replay_LargeBudget_CutsNothing()
    {
        var r = await ContextReplay.RunAsync(Recording(), budgetTokens: 1_000_000, ContextPolicyMode.Adaptive);
        Assert.Equal(0, r.CutResults);
    }

    [Fact]
    public async Task Replay_RepeatedCallIds_DoNotThrow()
    {
        // Some providers number calls per response, so call_0 comes back every round.
        var list = new List<ChatMessage> { new(ChatRole.User, "go") };
        for (var i = 0; i < 4; i++)
        {
            list.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call_0", "read_file", new Dictionary<string, object?> { ["path"] = $"f{i}.cs" })]));
            list.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_0", new string('x', 2_000))]));
        }
        list.Add(new ChatMessage(ChatRole.Assistant, "done"));

        var r = await ContextReplay.RunAsync(list, budgetTokens: 1_000, ContextPolicyMode.Adaptive);
        Assert.Equal(5, r.Requests);
    }
}
