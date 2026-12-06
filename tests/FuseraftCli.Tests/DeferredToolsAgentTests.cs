using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using fuseraft.Infrastructure.Agents;
using fuseraft.Infrastructure.Tools;

namespace FuseraftCli.Tests;

public sealed class DeferredToolsAgentTests
{
    private static AIFunction Fake(string name, Action? onRun = null) =>
        AIFunctionFactory.Create(() => { onRun?.Invoke(); return $"{name} ran"; }, name, $"Fake {name}.");

    private static (DeferredTools Deferred, List<AIFunction> Request) Deferred(params (AIFunction Tool, string? Server)[] tools)
    {
        var deferred = new DeferredTools { Threshold = 1 };
        return (deferred, deferred.Select(tools));
    }

    [Fact]
    public void WithLoaded_NothingLoaded_PassesOptionsThrough()
    {
        var (deferred, _) = Deferred((Fake("a"), "srv"), (Fake("b"), "srv"));
        var agent = new DeferredToolsAgent(new ChatClientAgent(new ScriptedClient([], []), name: "x"), deferred, []);

        Assert.Null(agent.WithLoaded(null));
    }

    [Fact]
    public void WithLoaded_KeepsTheGivenOptionsAndAddsLoadedTools()
    {
        var (deferred, _) = Deferred((Fake("a"), "srv"), (Fake("b"), "srv"));
        deferred.MarkLoaded(["b"]);
        Func<IChatClient, IChatClient> factory = c => c;
        var given = new ChatClientAgentRunOptions(new ChatOptions { Tools = [Fake("own")] }) { ChatClientFactory = factory };
        var agent = new DeferredToolsAgent(new ChatClientAgent(new ScriptedClient([], []), name: "x"), deferred, []);

        var run = Assert.IsType<ChatClientAgentRunOptions>(agent.WithLoaded(given));

        Assert.Same(factory, run.ChatClientFactory);
        Assert.Equal(["own", "b"], run.ChatOptions!.Tools!.Select(t => t.Name));
        Assert.Single(given.ChatOptions!.Tools!);
    }

    // The point of DeferredToolsAgent: a tool loaded in one run is sent on the next, and calls to it still pass through
    // the agent's function middleware (where ChangeTracker and the sandbox filter attach).
    [Fact]
    public async Task LoadedTool_IsSentNextRun_AndStillPassesFunctionMiddleware()
    {
        var bodyRuns = 0;
        var (deferred, request) = Deferred((Fake("built_in"), null), (Fake("late_tool", () => bodyRuns++), "srv"), (Fake("other"), "srv"));
        List<List<string>> seen = [];
        var client = new ScriptedClient(seen,
        [
            new FunctionCallContent("c1", DeferredTools.FinderName, new Dictionary<string, object?> { ["query"] = "select:late_tool" }),
            new TextContent("run one done"),
            new FunctionCallContent("c2", "late_tool"),
            new TextContent("run two done"),
        ]);
        List<string> middlewareSaw = [];
        AIAgent agent = new ChatClientAgent(new FunctionInvokingChatClient(client), name: "dev", tools: [.. request.Cast<AITool>()]);
        agent = agent.AsBuilder()
            .Use(async (a, ctx, next, ct) => { middlewareSaw.Add(ctx.Function.Name); return await next(ctx, ct); })
            .Build();
        agent = new DeferredToolsAgent(agent, deferred, request.Select(t => t.Name));
        var session = await agent.CreateSessionAsync();

        await agent.RunAsync("one", session);
        await agent.RunAsync("two", session);

        Assert.DoesNotContain("late_tool", seen[0]);
        Assert.Contains("late_tool", seen[2]);
        Assert.Equal(1, bodyRuns);
        Assert.Equal([DeferredTools.FinderName, "late_tool"], middlewareSaw);
        Assert.Equal("dev", agent.Name);
    }

    // A tool preloaded because the instructions name it is already one of the agent's own tools; sending it again in the
    // run options failed the run with "Duplicate tool name" (found live).
    [Fact]
    public async Task PreloadedTool_IsNotSentTwice()
    {
        var config = new fuseraft.Core.Models.Agents.AgentConfig { Name = "dev", DeferTools = 1, Instructions = "Call late_tool." };
        List<(AIFunction, string?)> withServers = [(Fake("built_in"), null), (Fake("late_tool"), "srv"), (Fake("other"), "srv")];
        List<AIFunction> tools = [.. withServers.Select(t => t.Item1)];
        var deferred = AgentFactory.BuildDeferredTools(config, tools, withServers, null, out var request)!;
        List<List<string>> seen = [];
        var client = new ScriptedClient(seen, [new TextContent("done")]);
        AIAgent agent = new ChatClientAgent(new FunctionInvokingChatClient(client), name: "dev", tools: [.. request.Cast<AITool>()]);
        agent = new DeferredToolsAgent(agent, deferred, request.Select(t => t.Name));

        await agent.RunAsync("go");

        Assert.Single(seen[0], "late_tool");
    }

    [Fact]
    public void BuildDeferredTools_UnderThreshold_ReturnsNullAndEveryTool()
    {
        var config = new fuseraft.Core.Models.Agents.AgentConfig { Name = "dev", DeferTools = 5 };
        List<(AIFunction, string?)> withServers = [(Fake("read_file"), null), (Fake("q1"), "db"), (Fake("q2"), "db")];
        List<AIFunction> tools = [.. withServers.Select(t => t.Item1)];

        var deferred = AgentFactory.BuildDeferredTools(config, tools, withServers, null, out var request);

        Assert.Null(deferred);
        Assert.Equal(3, request.Count);
    }

    [Fact]
    public void BuildDeferredTools_LoadsToolsTheInstructionsName()
    {
        var config = new fuseraft.Core.Models.Agents.AgentConfig
        {
            Name = "dev", DeferTools = 1,
            Instructions = "File each bug with create_issue. Never call delete_issue_comment.",
        };
        List<(AIFunction, string?)> withServers =
            [(Fake("read_file"), null), (Fake("create_issue"), "gh"), (Fake("delete_issue"), "gh"), (Fake("list_issues"), "gh")];
        // Self's tools come after the resolved ones and have no server entry.
        List<AIFunction> tools = [.. withServers.Select(t => t.Item1), Fake("self_tools")];

        var deferred = AgentFactory.BuildDeferredTools(config, tools, withServers, null, out var request);

        Assert.NotNull(deferred);
        Assert.Equal(["read_file", "self_tools", DeferredTools.FinderName, "create_issue"], request.Select(t => t.Name));
    }

    private sealed class ScriptedClient(List<List<string>> seen, AIContent[] script) : IChatClient
    {
        private int _call;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            seen.Add([.. options?.Tools?.Select(t => t.Name) ?? []]);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [script[_call++]])));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            seen.Add([.. options?.Tools?.Select(t => t.Name) ?? []]);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [script[_call++]]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
