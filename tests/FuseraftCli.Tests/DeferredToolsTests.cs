using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using fuseraft.Infrastructure.Tools;

namespace FuseraftCli.Tests;

public sealed class DeferredToolsTests
{
    private static AIFunction Fake(string name, string description = "", string result = "ok") =>
        AIFunctionFactory.Create(() => result, name, description.Length > 0 ? description : $"Fake {name}.");

    private static List<string> Names(IEnumerable<AIFunction> tools) => [.. tools.Select(t => t.Name)];

    private static List<(AIFunction Tool, string? Source)> Tools(int mcpCount, string server = "github")
    {
        List<(AIFunction, string?)> tools = [(Fake("read_file"), null), (Fake("shell_run"), null)];
        for (var i = 0; i < mcpCount; i++)
            tools.Add((Fake($"tool_{i}", $"Does thing number {i}."), server));
        return tools;
    }

    [Fact]
    public void AtOrUnderThreshold_SendsEveryTool()
    {
        var deferred = new DeferredTools { Threshold = 3 };

        var result = deferred.Select(Tools(3));

        Assert.Equal(["read_file", "shell_run", "tool_0", "tool_1", "tool_2"], Names(result));
        Assert.False(deferred.Active);
    }

    [Fact]
    public void OverThreshold_SendsBuiltInsAndFinderOnly()
    {
        var deferred = new DeferredTools { Threshold = 3 };

        var result = deferred.Select(Tools(4));

        Assert.Equal(["read_file", "shell_run", DeferredTools.FinderName], Names(result));
        Assert.True(deferred.Active);
        Assert.Equal(4, deferred.Unloaded.Count);
        Assert.Contains("4 more tools", result[^1].Description);
        Assert.Contains("github", result[^1].Description);
    }

    [Fact]
    public void ZeroThreshold_NeverDefers()
    {
        var deferred = new DeferredTools { Threshold = 0 };

        Assert.Equal(52, deferred.Select(Tools(50)).Count);
    }

    [Fact]
    public void Find_ByKeyword_LoadsMatchesAfterTheFinder()
    {
        var deferred = new DeferredTools { Threshold = 1 };
        List<(AIFunction, string?)> tools =
        [
            (Fake("read_file"), null),
            (Fake("list_issues", "List issues in a repository."), "github"),
            (Fake("create_issue", "Open a new issue."), "github"),
            (Fake("query", "Run SQL."), "postgres"),
        ];
        deferred.Select(tools);

        var text = deferred.Find("issue");

        Assert.Contains("Loaded 2 tools", text);
        Assert.Equal(["read_file", DeferredTools.FinderName, "list_issues", "create_issue"], Names(deferred.Select(tools)));
        Assert.Equal(["list_issues", "create_issue"], deferred.Loaded);
    }

    [Fact]
    public void Find_RanksNameMatchesAboveDescriptionMatches()
    {
        var deferred = new DeferredTools { Threshold = 1 };
        List<(AIFunction, string?)> tools =
        [
            (Fake("send_message", "Mentions a pull request in passing."), "slack"),
            (Fake("merge_pull_request", "Merge it."), "github"),
        ];
        deferred.Select(tools);

        deferred.Find("pull request", maxResults: 1);

        Assert.Equal(["merge_pull_request"], deferred.Loaded);
    }

    [Fact]
    public void Find_Select_LoadsExactNamesAndReportsMissingOnes()
    {
        var deferred = new DeferredTools { Threshold = 1 };
        deferred.Select(Tools(5));

        var text = deferred.Find("select:tool_3, TOOL_1, nope");

        Assert.Equal(["tool_3", "tool_1"], deferred.Loaded);
        Assert.Contains("No deferred tool is named: nope", text);
    }

    [Fact]
    public void Find_NoMatch_ListsTheDeferredTools()
    {
        var deferred = new DeferredTools { Threshold = 1 };
        deferred.Select(Tools(3));

        var text = deferred.Find("kubernetes");

        Assert.Contains("No deferred tool matches", text);
        Assert.Contains("github: tool_0, tool_1, tool_2", text);
        Assert.Empty(deferred.Loaded);
    }

    [Fact]
    public void OnLoaded_RunsOnlyWhenSomethingNewLoads()
    {
        var deferred = new DeferredTools { Threshold = 1 };
        var calls = 0;
        deferred.OnLoaded = () => calls++;
        deferred.Select(Tools(3));

        deferred.Find("select:tool_0");
        deferred.Find("select:tool_0");

        Assert.Equal(1, calls);
    }

    [Fact]
    public void Finder_IsTheSameInstanceWhileTheDeferredSetIsUnchanged()
    {
        var deferred = new DeferredTools { Threshold = 1 };
        var tools = Tools(3);

        var first = deferred.Select(tools)[^1];
        deferred.Find("select:tool_0");
        var second = deferred.Select(tools).Single(t => t.Name == DeferredTools.FinderName);

        Assert.Same(first, second);
    }

    [Fact]
    public void MarkLoaded_And_Reset()
    {
        var deferred = new DeferredTools { Threshold = 1 };
        var tools = Tools(3);

        deferred.MarkLoaded(["tool_2", "read_file"]);
        Assert.Contains("tool_2", Names(deferred.Select(tools)));

        deferred.Reset();
        Assert.DoesNotContain("tool_2", Names(deferred.Select(tools)));
    }

    [Fact]
    public void WrapFinder_WrapsTheFinder()
    {
        var deferred = new DeferredTools(f => new RenamedForTest(f)) { Threshold = 1 };

        var finder = deferred.Select(Tools(2))[^1];

        Assert.IsType<RenamedForTest>(finder);
    }

    [Fact]
    public async Task LoadedTool_CanBeCalledInTheSameTurn()
    {
        var deferred = new DeferredTools { Threshold = 1 };
        List<(AIFunction, string?)> tools = [(Fake("late_tool", result: "late ran"), "srv"), (Fake("other"), "srv")];
        var options = new ChatOptions { Tools = [.. deferred.Select(tools)] };
        List<List<string>> seen = [];
        var inner = new ScriptedClient(seen,
        [
            new FunctionCallContent("c1", DeferredTools.FinderName, new Dictionary<string, object?> { ["query"] = "select:late_tool" }),
            new FunctionCallContent("c2", "late_tool"),
            new TextContent("done"),
        ]);
        using var client = new FunctionInvokingChatClient(inner);

        List<FunctionResultContent> results = [];
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")], options))
            results.AddRange(update.Contents.OfType<FunctionResultContent>());

        Assert.Equal([DeferredTools.FinderName], seen[0]);
        Assert.Equal([DeferredTools.FinderName, "late_tool"], seen[1]);
        Assert.Equal("late ran", results.Single(r => r.CallId == "c2").Result?.ToString());
    }

    private sealed class RenamedForTest(AIFunction inner) : DelegatingAIFunction(inner);

    private sealed class ScriptedClient(List<List<string>> seen, AIContent[] script) : IChatClient
    {
        private int _call;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            seen.Add([.. options!.Tools!.Select(t => t.Name)]);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [script[_call++]]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
