using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Agents;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;

namespace FuseraftCli.Tests;

/// <summary>
/// The REPL's summary call sent the summarized part rebuilt from the history, which shared only the system prompt and
/// tools with anything the provider still had cached. When the session's last request is warm in the provider's cache,
/// the summary is that request again with the prompt after it, and the prompt names where the summary stops.
/// </summary>
[Collection("FuseraftHomeEnv")]
public sealed class ReplCompactionCachedRequestTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _tempHome = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");
    private readonly List<ReplSessionContext> _contexts = [];

    public ReplCompactionCachedRequestTests() =>
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _tempHome);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true);
        foreach (var ctx in _contexts)
        {
            ctx.Emitter.Dispose();
            ctx.Factory.Dispose();
        }
    }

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

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private ReplSessionContext NewContext(IChatClient client, AdaptiveTrimTracker tracker)
    {
        var eventsPath = Path.Combine(_tempHome, $"events-{Guid.NewGuid():N}.jsonl");
        var ctx = new ReplSessionContext(
            cwd: "/tmp", sessionId: "cached-compact-session", startedAt: DateTime.UtcNow,
            modelId: "test-model", modelConfig: new() { ModelId = "test-model" },
            userCfg: null, client: client, factory: new ChatClientFactory(),
            keyStore: new UnavailableKeyStore(),
            emitter: new EventEmitter(eventsPath),
            eventsPath: eventsPath,
            memoryStore: MemoryStore.CreateForTest(Path.Combine(_tempHome, $"mem-{Guid.NewGuid():N}")),
            toolsByCategory: [], systemPrompt: "test system prompt", pendingSave: false,
            adaptiveTrimTracker: tracker);
        ctx.JsonMode = true;
        _contexts.Add(ctx);
        for (var i = 0; i < 10; i++)
        {
            ctx.History.Add(new ChatMessage(ChatRole.User, $"request-{i}-" + new string('a', 25_000)));
            ctx.History.Add(new ChatMessage(ChatRole.Assistant, $"reply-{i}-" + new string('b', 25_000)));
        }
        return ctx;
    }

    // What the session sent last: the system prompt and the whole history but the last reply, as a turn's request is.
    private static LastRequests.Request SentLast(ReplSessionContext ctx, IChatClient client, long cacheRead = 30_000, string model = "test-model") =>
        new("fuseraft", client, [new(ChatRole.System, "test system prompt"), .. ctx.History.SkipLast(1)],
            new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "read_file")] },
            model, SeesHistory: true, CacheReadTokens: cacheRead);

    [Fact]
    public async Task AWarmCachedRequest_IsResent_WithAPromptThatSaysWhereToStop()
    {
        var history = new RecordingClient("summary from the history");
        var tracker = new AdaptiveTrimTracker();
        var ctx = NewContext(history, tracker);
        var cached = new RecordingClient("summary from the cache");
        var request = SentLast(ctx, cached);
        tracker.LastRequests.Record(request);

        var (success, error, _, _) = await ReplCommands.CompactHistoryAsync(ctx, focus: null, CancellationToken.None);

        Assert.True(success, error);
        Assert.Empty(history.Calls);
        var (messages, options) = Assert.Single(cached.Calls);
        Assert.Equal(request.Messages, messages.Take(request.Messages.Count));
        Assert.Contains("up to the message that begins \"request-", messages[^1].Text);
        Assert.False(Assert.Single(options!.Tools!) is AIFunction, "a tool the summary call could run");
        Assert.Contains(ctx.History, m => m.Text.Contains("summary from the cache"));
        Assert.Null(tracker.LastRequests.Latest); // it holds the conversation the summary replaced
    }

    [Theory]
    [InlineData(0, "test-model")]   // the provider served none of it from cache
    [InlineData(30_000, "other")]   // sent to another model before a /model switch
    public async Task WithoutAUsableRequest_TheHistoryIsSummarized(long cacheRead, string model)
    {
        var history = new RecordingClient("summary from the history");
        var tracker = new AdaptiveTrimTracker();
        var ctx = NewContext(history, tracker);
        var cached = new RecordingClient("summary from the cache");
        tracker.LastRequests.Record(SentLast(ctx, cached, cacheRead, model));

        var (success, error, _, _) = await ReplCommands.CompactHistoryAsync(ctx, focus: null, CancellationToken.None);

        Assert.True(success, error);
        Assert.Empty(cached.Calls);
        Assert.Single(history.Calls);
    }

    [Fact]
    public async Task AnEmptyReplyFromTheCachedRequest_FallsBackToTheHistory()
    {
        var history = new RecordingClient("summary from the history");
        var tracker = new AdaptiveTrimTracker();
        var ctx = NewContext(history, tracker);
        tracker.LastRequests.Record(SentLast(ctx, new RecordingClient("")));

        var (success, error, _, _) = await ReplCommands.CompactHistoryAsync(ctx, focus: null, CancellationToken.None);

        Assert.True(success, error);
        Assert.Contains(ctx.History, m => m.Text.Contains("summary from the history"));
    }

    [Fact]
    public void ARequestIsWarm_OnlyWithinTheCacheLifetime()
    {
        var time = new ManualTime();
        var tracker = new AdaptiveTrimTracker(time);
        Assert.Null(tracker.WarmLastRequest());

        tracker.LastRequests.Record(new("a", new RecordingClient(""), [], null, "m", true, 1));
        tracker.Meter.ObserveSent("a", [new ChatMessage(ChatRole.User, "hi")]);
        time.Now += TimeSpan.FromMinutes(4);
        Assert.NotNull(tracker.WarmLastRequest());

        time.Now += TimeSpan.FromMinutes(2);
        Assert.Null(tracker.WarmLastRequest());
    }
}
