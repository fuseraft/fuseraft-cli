using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Core.Models.Agents;
using fuseraft.Infrastructure.Agents;
using fuseraft.Infrastructure.Chat;

namespace FuseraftCli.Tests;

/// <summary>Every request the middleware sends, streaming or not, reaches the session's context meter.</summary>
public sealed class AgentMiddlewareBuilderContextMeterTests
{
    private sealed class UsageClient : IChatClient
    {
        private static UsageDetails Usage() => new()
        {
            InputTokenCount  = 1000,
            AdditionalCounts = new() { [CacheUsageBackfillChatClient.CacheReadInputTokensKey] = 750 },
        };

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = Usage() });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok"), new UsageContent(Usage())] };
        }

        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requests_TrimsAndUsage_ReachTheMeter(bool streaming)
    {
        var tracker = new AdaptiveTrimTracker();
        var client = new AgentMiddlewareBuilder(NullLogger.Instance, changeTracker: null, securityConfig: null,
                governanceKernel: null, adaptiveTrimTracker: tracker)
            .BuildMiddlewareChain(
                chatClient: new UsageClient(), config: new AgentConfig { Name = "a", Model = new() { ModelId = "m" } },
                chatOptions: null, maxContextChars: 100_000, maxInTurnChars: 100_000, maxInTurnToolPairs: 0,
                toolSchemaChars: 0, maxPayloadBytes: 0, hasHandoff: false);

        var history = new List<ChatMessage> { new(ChatRole.System, "sys"), new(ChatRole.User, "go") };
        for (var round = 0; round < 20; round++)
        {
            history.Add(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"c{round}", "read_file", new Dictionary<string, object?> { ["path"] = $"src/F{round}.cs" })]));
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{round}", new string('x', 7_000))]));
            if (streaming)
                await foreach (var _ in client.GetStreamingResponseAsync(history)) { }
            else
                await client.GetResponseAsync(history);
        }

        var e = tracker.Meter.Snapshot();
        Assert.Equal(20, e.Requests);
        Assert.True(e.Evictions > 0, "the request passed the budget, so something was cut");
        Assert.True(e.ResentTokens > 0);
        Assert.Equal(0, e.Refetches);
        Assert.Equal(20_000, e.PromptTokens);
        Assert.Equal(0.75, e.CacheHitRate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryModelCall_ReportsItsUsage_ByAgent(bool streaming)
    {
        var tracker = new AdaptiveTrimTracker();
        var calls = new List<(string Agent, long Prompt, long Cached)>();
        tracker.ModelCallCompleted += (agent, usage) => calls.Add((agent, usage.PromptTokens(), usage.CacheReadTokens()));
        var client = new AgentMiddlewareBuilder(NullLogger.Instance, changeTracker: null, securityConfig: null,
                governanceKernel: null, adaptiveTrimTracker: tracker)
            .BuildMiddlewareChain(
                chatClient: new UsageClient(), config: new AgentConfig { Name = "Builder", Model = new() { ModelId = "m" } },
                chatOptions: null, maxContextChars: 100_000, maxInTurnChars: 100_000, maxInTurnToolPairs: 0,
                toolSchemaChars: 0, maxPayloadBytes: 0, hasHandoff: false);

        for (var i = 0; i < 2; i++)
        {
            var history = new List<ChatMessage> { new(ChatRole.System, "sys"), new(ChatRole.User, $"go {i}") };
            if (streaming)
                await foreach (var _ in client.GetStreamingResponseAsync(history)) { }
            else
                await client.GetResponseAsync(history);
        }

        Assert.Equal([("Builder", 1000L, 750L), ("Builder", 1000L, 750L)], calls);
    }
}
