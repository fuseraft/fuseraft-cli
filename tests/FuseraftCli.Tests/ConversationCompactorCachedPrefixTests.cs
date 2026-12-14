using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Agents;
using fuseraft.Orchestration.Context;

namespace FuseraftCli.Tests;

/// <summary>
/// The compaction summary pasted the history into one new message, so it shared no prefix with anything the provider
/// had cached and was billed whole. When the last agent's request holds the conversation and the provider is caching
/// it, the summary is that request again with the summary prompt after it.
/// </summary>
public sealed class ConversationCompactorCachedPrefixTests
{
    private sealed class RecordingClient(string reply) : IChatClient
    {
        public List<(List<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(([.. messages], options));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    private static List<AgentMessage> History() =>
    [
        new() { AgentName = "user",      Role = "user",      Content = "Add pagination to the users API.", TurnIndex = 0 },
        new() { AgentName = "Developer", Role = "assistant", Content = "Implemented cursor pagination in UsersController.", TurnIndex = 1 },
        new() { AgentName = "Tester",    Role = "assistant", Content = "All twelve pagination tests pass.", TurnIndex = 2 },
    ];

    private static LastRequests.Request AgentRequest(IChatClient client, bool seesHistory = true, long cacheRead = 900,
        string model = "m", ChatToolMode? toolMode = null) => new(
            "Tester", client,
            [
                new(ChatRole.System, "You are the Tester."),
                new(ChatRole.User, "Add pagination to the users API."),
                new(ChatRole.Assistant, "Implemented cursor pagination in UsersController."),
                new(ChatRole.User, "[fuseraft: Developer → Tester]"),
            ],
            new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "read_file")], ToolMode = toolMode },
            model, seesHistory, cacheRead);

    private static ConversationCompactor Compactor(IChatClient own, string? summaryModel = "m") =>
        new(own, new CompactionConfig { Mode = "llm", KeepRecentTurns = 1 }, NullLogger<ConversationCompactor>.Instance,
            summaryModelId: summaryModel);

    [Fact]
    public async Task ACachedAgentRequest_IsResentWithThePromptAfterIt()
    {
        var own = new RecordingClient("from the history text");
        var agent = new RecordingClient("from the cached prefix");
        var request = AgentRequest(agent, toolMode: ChatToolMode.RequireAny);

        var (summary, _) = await Compactor(own).CompactAsync("task", History(), lastRequest: request);

        Assert.Contains("from the cached prefix", summary.Content);
        Assert.Empty(own.Calls);
        var (messages, options) = Assert.Single(agent.Calls);
        Assert.Equal(request.Messages, messages.Take(request.Messages.Count));
        Assert.Contains("You are compacting", messages[^1].Text);
        Assert.False(Assert.Single(options!.Tools!) is AIFunction, "a tool the summary call could run");
        Assert.Null(options.ToolMode); // a forced tool call would leave no room for the summary
    }

    [Theory]
    [InlineData(false, 900, "m", "m")]  // the agent didn't see the whole conversation
    [InlineData(true, 0, "m", "m")]     // the provider served none of it from cache
    [InlineData(true, 900, "m", "other")] // a different model summarizes
    public async Task WithoutAUsableCachedRequest_TheHistoryTextIsSummarized(bool seesHistory, long cacheRead, string agentModel, string summaryModel)
    {
        var own = new RecordingClient("from the history text");
        var agent = new RecordingClient("from the cached prefix");

        var (summary, _) = await Compactor(own, summaryModel)
            .CompactAsync("task", History(), lastRequest: AgentRequest(agent, seesHistory, cacheRead, agentModel));

        Assert.Contains("from the history text", summary.Content);
        Assert.Empty(agent.Calls);
    }

    [Fact]
    public async Task ARequestThatDoesntHoldWhatsCompacted_IsNotUsed()
    {
        var own = new RecordingClient("from the history text");
        var agent = new RecordingClient("from the cached prefix");
        var request = AgentRequest(agent) with { Messages = [new(ChatRole.System, "You are the Tester."), new(ChatRole.User, "something else")] };

        var (summary, _) = await Compactor(own).CompactAsync("task", History(), lastRequest: request);

        Assert.Contains("from the history text", summary.Content);
    }

    [Fact]
    public async Task AnEmptyReplyFromTheCachedRequest_FallsBackToTheHistoryText()
    {
        var own = new RecordingClient("from the history text");
        var agent = new RecordingClient("");

        var (summary, _) = await Compactor(own).CompactAsync("task", History(), lastRequest: AgentRequest(agent));

        Assert.Contains("from the history text", summary.Content);
        Assert.Single(agent.Calls);
        Assert.Single(own.Calls);
    }
}
