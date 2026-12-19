using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Core.Models.Agents;
using fuseraft.Infrastructure.Agents;
using fuseraft.Infrastructure.Chat;

namespace FuseraftCli.Tests;

/// <summary>Each agent call keeps its request, as sent, for a compaction summary to start from.</summary>
public sealed class AgentMiddlewareBuilderLastRequestTests
{
    private sealed class CachingClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                Usage = new UsageDetails
                {
                    InputTokenCount = 1_000,
                    AdditionalCounts = new() { [CacheUsageBackfillChatClient.CacheReadInputTokensKey] = 800 },
                },
            });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    private static IChatClient Chain(AdaptiveTrimTracker tracker, AgentConfig config, IChatClient inner) =>
        new AgentMiddlewareBuilder(NullLogger.Instance, changeTracker: null, securityConfig: null, governanceKernel: null, tracker)
            .BuildMiddlewareChain(
                chatClient: inner, config: config, chatOptions: null,
                maxContextChars: 0, maxInTurnChars: 0, maxInTurnToolPairs: 0,
                toolSchemaChars: 0, maxPayloadBytes: 0, hasHandoff: true);

    [Theory]
    [InlineData(AgentIsolation.Shared, true)]
    [InlineData(AgentIsolation.Fork, true)]
    [InlineData(AgentIsolation.Fresh, false)]
    public async Task ACall_KeepsItsRequest_AndWhetherItHoldsTheConversation(AgentIsolation isolation, bool seesHistory)
    {
        var tracker = new AdaptiveTrimTracker();
        var inner = new CachingClient();
        var config = new AgentConfig { Name = "Tester", Model = new() { ModelId = "m" }, Isolation = isolation };

        await Chain(tracker, config, inner).GetResponseAsync([new(ChatRole.System, "sys"), new(ChatRole.User, "go")]);

        var last = tracker.LastRequests.Latest!;
        Assert.Equal("Tester", last.Agent);
        Assert.Same(inner, last.Client);
        Assert.Equal(["sys", "go"], last.Messages.Select(m => m.Text));
        Assert.Equal(seesHistory, last.SeesHistory);
        Assert.Equal(800, last.CacheReadTokens);
    }

    [Fact]
    public async Task AnAgentThatFiltersTheConversation_DoesntHoldAllOfIt()
    {
        var tracker = new AdaptiveTrimTracker();
        var config = new AgentConfig
        {
            Name = "Tester", Model = new() { ModelId = "m" }, Isolation = AgentIsolation.Shared,
            ContextWindow = new() { MaxTurnAge = 2 },
        };

        await Chain(tracker, config, new CachingClient()).GetResponseAsync([new(ChatRole.User, "go")]);

        Assert.False(tracker.LastRequests.Latest!.SeesHistory);
    }
}
