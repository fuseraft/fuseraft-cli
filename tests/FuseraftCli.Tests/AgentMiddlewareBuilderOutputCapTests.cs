using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Agents;

namespace FuseraftCli.Tests;

/// <summary>
/// With no <c>maxTokens</c>, a model could repeat itself to its full output limit (grok: 128K tokens, ~20 minutes).
/// Orchestration agents now get a default cap, dropped for good if a model with a smaller limit refuses it.
/// </summary>
public sealed class AgentMiddlewareBuilderOutputCapTests
{
    private const string Rejection =
        "{\"error\":{\"message\":\"max_tokens is too large: 32000. This model supports at most 16384 completion tokens.\",\"type\":\"invalid_request_error\"}}";

    private sealed class SmallOutputLimit : IChatClient
    {
        public readonly List<int?> Caps = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Caps.Add(options?.MaxOutputTokens);
            if (options?.MaxOutputTokens > 16_384) throw new InvalidOperationException(Rejection);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Caps.Add(options?.MaxOutputTokens);
            await Task.Yield();
            if (options?.MaxOutputTokens > 16_384) throw new InvalidOperationException(Rejection);
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok")] };
        }

        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    private static readonly AgentConfig Agent = new() { Name = "a", Model = new() { ModelId = "m" } };

    [Fact]
    public void NoMaxTokens_GetsTheDefaultCap()
    {
        var options = AgentMiddlewareBuilder.BuildChatOptions(Agent, new ModelConfig { ModelId = "m" }, []);

        Assert.Equal(AgentMiddlewareBuilder.DefaultMaxOutputTokens, options!.MaxOutputTokens);
    }

    [Fact]
    public void ExplicitMaxTokens_Wins()
    {
        var options = AgentMiddlewareBuilder.BuildChatOptions(Agent, new ModelConfig { ModelId = "m", MaxTokens = 100_000 }, []);

        Assert.Equal(100_000, options!.MaxOutputTokens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedDefaultCap_IsAskedAgainWithout_AndStaysWithout(bool streaming)
    {
        var inner = new SmallOutputLimit();
        var defaults = AgentMiddlewareBuilder.BuildChatOptions(Agent, new ModelConfig { ModelId = "m" }, [])!;
        var tracker = new AdaptiveTrimTracker();
        var client = new AgentMiddlewareBuilder(NullLogger.Instance, changeTracker: null, securityConfig: null, governanceKernel: null, tracker)
            .BuildMiddlewareChain(
                chatClient: inner, config: Agent, chatOptions: defaults,
                maxContextChars: 0, maxInTurnChars: 0, maxInTurnToolPairs: 0,
                toolSchemaChars: 0, maxPayloadBytes: 0, hasHandoff: false);

        for (var turn = 0; turn < 2; turn++)
        {
            List<ChatMessage> request = [new(ChatRole.User, $"turn {turn}")];
            var text = streaming
                ? string.Concat(await client.GetStreamingResponseAsync(request).Select(u => u.Text).ToListAsync())
                : (await client.GetResponseAsync(request)).Text;
            Assert.Equal("ok", text);
        }

        Assert.Equal([AgentMiddlewareBuilder.DefaultMaxOutputTokens, null, null], inner.Caps);
        Assert.False(tracker.ConsumeTrim("a"));
    }

    [Fact]
    public async Task AnExplicitCap_IsNeverDropped()
    {
        var inner = new SmallOutputLimit();
        var defaults = AgentMiddlewareBuilder.BuildChatOptions(Agent, new ModelConfig { ModelId = "m", MaxTokens = 50_000 }, [])!;
        var client = new AgentMiddlewareBuilder(NullLogger.Instance, changeTracker: null, securityConfig: null, governanceKernel: null, new AdaptiveTrimTracker())
            .BuildMiddlewareChain(
                chatClient: inner, config: Agent, chatOptions: defaults,
                maxContextChars: 0, maxInTurnChars: 0, maxInTurnToolPairs: 0,
                toolSchemaChars: 0, maxPayloadBytes: 0, hasHandoff: false);

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync([new(ChatRole.User, "hi")]));
        Assert.All(inner.Caps, c => Assert.Equal(50_000, c));
    }
}
