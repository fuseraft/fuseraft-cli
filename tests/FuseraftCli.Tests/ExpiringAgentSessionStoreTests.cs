using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using fuseraft.Cli.Serve;

#pragma warning disable MAAI001

namespace FuseraftCli.Tests;

public sealed class ExpiringAgentSessionStoreTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NoopChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static readonly AIAgent Agent = new ChatClientAgent(new NoopChatClient(), name: "dev");

    private static AgentSessionStoreKey Key(string id) => new(id);

    private static async Task SaveAsync(ExpiringAgentSessionStore store, string id) =>
        await store.SaveSessionAsync(Agent, Key(id), await Agent.CreateSessionAsync());

    [Fact]
    public async Task Get_ReturnsASavedSession()
    {
        var store = new ExpiringAgentSessionStore(TimeSpan.FromHours(1), 10, new ManualTime());
        await SaveAsync(store, "a");

        Assert.NotNull(await store.GetSessionAsync(Agent, Key("a")));
        Assert.Null(await store.GetSessionAsync(Agent, Key("b")));
    }

    [Fact]
    public async Task Get_ForgetsASessionIdlePastTheTimeout()
    {
        var time = new ManualTime();
        var store = new ExpiringAgentSessionStore(TimeSpan.FromHours(1), 10, time);
        await SaveAsync(store, "a");

        time.Now += TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1);

        Assert.Null(await store.GetSessionAsync(Agent, Key("a")));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task Get_KeepsASessionInUse()
    {
        var time = new ManualTime();
        var store = new ExpiringAgentSessionStore(TimeSpan.FromHours(1), 10, time);
        await SaveAsync(store, "a");

        for (var i = 0; i < 5; i++)
        {
            time.Now += TimeSpan.FromMinutes(50);
            Assert.NotNull(await store.GetSessionAsync(Agent, Key("a")));
        }
    }

    [Fact]
    public async Task Save_PastTheCap_ForgetsTheLeastRecentlyUsed()
    {
        var time = new ManualTime();
        var store = new ExpiringAgentSessionStore(TimeSpan.FromHours(1), 2, time);
        await SaveAsync(store, "a");
        time.Now += TimeSpan.FromSeconds(1);
        await SaveAsync(store, "b");
        time.Now += TimeSpan.FromSeconds(1);
        await store.GetSessionAsync(Agent, Key("a"));
        time.Now += TimeSpan.FromSeconds(1);

        await SaveAsync(store, "c");

        Assert.Equal(2, store.Count);
        Assert.Null(await store.GetSessionAsync(Agent, Key("b")));
        Assert.NotNull(await store.GetSessionAsync(Agent, Key("a")));
        Assert.NotNull(await store.GetSessionAsync(Agent, Key("c")));
    }

    [Fact]
    public async Task Save_SweepsExpiredSessions()
    {
        var time = new ManualTime();
        var store = new ExpiringAgentSessionStore(TimeSpan.FromHours(1), 10, time);
        await SaveAsync(store, "a");
        await SaveAsync(store, "b");

        time.Now += TimeSpan.FromHours(2);
        await SaveAsync(store, "c");

        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task Delete_RemovesTheSession()
    {
        var store = new ExpiringAgentSessionStore(TimeSpan.FromHours(1), 10, new ManualTime());
        await SaveAsync(store, "a");

        await store.DeleteSessionAsync(Agent, Key("a"));

        Assert.Null(await store.GetSessionAsync(Agent, Key("a")));
    }
}
