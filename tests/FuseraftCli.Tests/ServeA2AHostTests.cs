using System.Net;
using A2A;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using fuseraft.Cli.Serve;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Agents;
using fuseraft.Infrastructure.Agents;

namespace FuseraftCli.Tests;

/// <summary>
/// <see cref="ServeA2AHost"/> — which agents are hosted, when a token is required, and a real
/// A2A round trip through fuseraft's own RemoteAgent client.
/// </summary>
public sealed class ServeA2AHostTests
{
    private const string Token = "s3cret-token";

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("192.168.1.20", false)]
    [InlineData("myhost.lan", false)]
    public void IsLoopback(string bind, bool expected) =>
        Assert.Equal(expected, ServeA2AHost.IsLoopback(bind));

    [Fact]
    public void Validate_BeyondLoopbackWithoutAToken_IsRefused()
    {
        var problem = ServeA2AHost.Validate(new ServeA2AOptions("0.0.0.0", 5000, null, []));

        Assert.NotNull(problem);
        Assert.Contains(ServeA2AHost.TokenVariable, problem);
    }

    [Theory]
    [InlineData("0.0.0.0", Token)]
    [InlineData("localhost", null)]
    public void Validate_AcceptsATokenOrLoopback(string bind, string? token) =>
        Assert.Null(ServeA2AHost.Validate(new ServeA2AOptions(bind, 5000, token, [])));

    [Fact]
    public void Validate_RejectsAnOutOfRangePort() =>
        Assert.Contains("--a2a-port", ServeA2AHost.Validate(new ServeA2AOptions("localhost", 70000, null, [])));

    [Fact]
    public void SelectAgents_DefaultsToEveryLocalAgent()
    {
        var selected = ServeA2AHost.SelectAgents([Agent("Dev"), Remote("Elsewhere"), Agent("Tester")], []);

        Assert.Equal(["Dev", "Tester"], selected.Select(a => a.Name));
    }

    [Fact]
    public void SelectAgents_NamedAgentsAreMatchedIgnoringCase()
    {
        var selected = ServeA2AHost.SelectAgents([Agent("Dev"), Agent("Tester")], ["tester"]);

        Assert.Equal("Tester", Assert.Single(selected).Name);
    }

    [Fact]
    public void SelectAgents_UnknownName_ListsTheConfigsAgents()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ServeA2AHost.SelectAgents([Agent("Dev")], ["Nobody"]));

        Assert.Contains("'Nobody' is not in the config", ex.Message);
        Assert.Contains("Dev", ex.Message);
    }

    [Fact]
    public void SelectAgents_ARemoteAgentCannotBeHosted() =>
        Assert.Contains("itself a RemoteAgent",
            Assert.Throws<InvalidOperationException>(() => ServeA2AHost.SelectAgents([Remote("Elsewhere")], ["Elsewhere"])).Message);

    [Theory]
    [InlineData("0.0.0.0", "http://localhost:5001/Code%20Reviewer")]
    [InlineData("localhost", "http://localhost:5001/Code%20Reviewer")]
    [InlineData("192.168.1.20", "http://192.168.1.20:5001/Code%20Reviewer")]
    public void AgentUrl_EscapesTheName(string bind, string expected) =>
        Assert.Equal(expected, ServeA2AHost.AgentUrl(new ServeA2AOptions(bind, 5001, Token, []), "Code Reviewer", 5001));

    [Fact]
    public async Task Build_WithAToken_RejectsACallerWithoutIt()
    {
        await using var app = await StartAsync(new ReplyingChatClient("pong"), (_, _) => Task.FromResult<IAsyncDisposable>(new Noop()));
        using var http = new HttpClient();

        var response = await http.GetAsync(BaseUrl(app) + "/Helper/.well-known/agent-card.json");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Build_CardNamesTheAddressALocalTlsProxyForwarded()
    {
        await using var app = await StartAsync(new ReplyingChatClient("pong"), (_, _) => Task.FromResult<IAsyncDisposable>(new Noop()));
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl(app) + "/Helper/.well-known/agent-card.json");
        request.Headers.Add("Authorization", "Bearer " + Token);
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "agents.example.com");

        var body = await (await http.SendAsync(request)).Content.ReadAsStringAsync();

        Assert.Contains("\"https://agents.example.com/Helper\"", body);
    }

    [Fact]
    public async Task Build_RemoteAgentClient_RunsTheHostedAgentInsideTheRunGate()
    {
        var gate = new RecordingGate();
        var chat = new ReplyingChatClient("pong") { WhileRunning = () => gate.Held };
        await using var app = await StartAsync(chat, gate.EnterAsync);
        var remote = new RemoteAgentConfig
        {
            Url     = BaseUrl(app) + "/Helper",
            Headers = new() { ["Authorization"] = "Bearer " + Token },
        };
        using var http = RemoteAgentHttpClient.Create(remote);
        var resolver = new A2ACardResolver(RemoteAgentHttpClient.CardBaseUri(remote.Url), http);

        var card = await resolver.GetAgentCardAsync();
#pragma warning disable MAAI001
        var options = new Microsoft.Agents.AI.A2A.A2AAgentOptions { Name = "Helper", AllowAgentCardHostsInsecureHttp = RemoteAgentHttpClient.CardMayUseHttp(remote) };
#pragma warning restore MAAI001
        var agent = await resolver.GetAIAgentAsync(RemoteAgentHttpClient.CardHosts(remote), options, http);
        var response = await agent.RunAsync("ping");

        Assert.Equal("Helper", card.Name);
        Assert.Equal(remote.Url, Assert.Single(card.SupportedInterfaces!).Url);
        Assert.Equal("pong", response.Text);
        Assert.True(chat.SawGateHeld);
        Assert.Equal(["Helper"], gate.Entered);
        Assert.False(gate.Held);
    }

    // A loopback daemon with no token is the setup a web page can reach: through DNS rebinding (its own
    // domain resolving to 127.0.0.1) or a plain cross-site form post.
    [Fact]
    public async Task Build_LoopbackWithoutAToken_RefusesAnotherHostName()
    {
        await using var app = await StartAsync(new ReplyingChatClient("pong"), NoGate, token: null);
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl(app) + "/Helper/.well-known/agent-card.json");
        request.Headers.Host = "rebind.evil.example:" + new Uri(BaseUrl(app)).Port;

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
    }

    [Fact]
    public async Task Build_LoopbackWithoutAToken_ACallFromAWebPageDoesNotRunTheAgent()
    {
        var chat = new ReplyingChatClient("pong");
        await using var app = await StartAsync(chat, NoGate, token: null);
        using var http = new HttpClient();
        using var request = SendMessageRequest(BaseUrl(app) + "/Helper", "application/json");
        request.Headers.Add("Origin", "https://evil.example");

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(chat.Called);
    }

    // A browser can't send the token unless it was given it, so with one a browser-based client is a real caller.
    [Fact]
    public async Task Build_WithAToken_ABrowserCallerHoldingItIsServed()
    {
        await using var app = await StartAsync(new ReplyingChatClient("pong"), NoGate);
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl(app) + "/Helper/.well-known/agent-card.json");
        request.Headers.Add("Authorization", "Bearer " + Token);
        request.Headers.Add("Origin", "https://inspector.example");

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Build_ACallThatIsNotJson_DoesNotRunTheAgent()
    {
        // text/plain is what a cross-site form or no-cors fetch can send without a preflight.
        var chat = new ReplyingChatClient("pong");
        await using var app = await StartAsync(chat, NoGate, token: null);
        using var http = new HttpClient();

        var response = await http.SendAsync(SendMessageRequest(BaseUrl(app) + "/Helper", "text/plain"));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.False(chat.Called);
    }

    [Fact]
    public async Task Build_LoopbackWithoutAToken_StillServesALocalClient()
    {
        await using var app = await StartAsync(new ReplyingChatClient("pong"), NoGate, token: null);
        var remote = new RemoteAgentConfig { Url = BaseUrl(app) + "/Helper" };
        using var http = RemoteAgentHttpClient.Create(remote);
        var resolver = new A2ACardResolver(RemoteAgentHttpClient.CardBaseUri(remote.Url), http);

#pragma warning disable MAAI001
        var options = new Microsoft.Agents.AI.A2A.A2AAgentOptions { Name = "Helper", AllowAgentCardHostsInsecureHttp = RemoteAgentHttpClient.CardMayUseHttp(remote) };
#pragma warning restore MAAI001
        var agent = await resolver.GetAIAgentAsync(RemoteAgentHttpClient.CardHosts(remote), options, http);

        Assert.Equal("pong", (await agent.RunAsync("ping")).Text);
    }

    private static Task<IAsyncDisposable> NoGate(string _, CancellationToken __) => Task.FromResult<IAsyncDisposable>(new Noop());

    private static HttpRequestMessage SendMessageRequest(string url, string contentType) => new(HttpMethod.Post, url)
    {
        Content = new StringContent(
            """{"jsonrpc":"2.0","id":1,"method":"SendMessage","params":{"message":{"role":"ROLE_USER","messageId":"m1","parts":[{"text":"hi"}]}}}""",
            System.Text.Encoding.UTF8, contentType),
    };

    private static async Task<Microsoft.AspNetCore.Builder.WebApplication> StartAsync(
        IChatClient chat, Func<string, CancellationToken, Task<IAsyncDisposable>> runGate, string? token = Token)
    {
        var config = Agent("Helper");
        AIAgent agent = new ChatClientAgent(chat, instructions: "help", name: config.Name);
        var app = ServeA2AHost.Build(new ServeA2AOptions("127.0.0.1", 0, token, []), [(config, agent)], runGate);
        await app.StartAsync();
        return app;
    }

    private static string BaseUrl(Microsoft.AspNetCore.Builder.WebApplication app) => app.Urls.First().TrimEnd('/');

    private static AgentConfig Agent(string name) => new() { Name = name, Instructions = "x", Model = new ModelConfig { ModelId = "m" } };

    private static AgentConfig Remote(string name) => Agent(name) with { RemoteAgent = new RemoteAgentConfig { Url = "http://elsewhere:1" } };

    private sealed class RecordingGate
    {
        private int _held;
        public List<string> Entered { get; } = [];
        public bool Held => Volatile.Read(ref _held) > 0;

        public Task<IAsyncDisposable> EnterAsync(string agent, CancellationToken _)
        {
            lock (Entered) Entered.Add(agent);
            Interlocked.Increment(ref _held);
            return Task.FromResult<IAsyncDisposable>(new Release(() => Interlocked.Decrement(ref _held)));
        }
    }

    private sealed class Release(Action onRelease) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { onRelease(); return ValueTask.CompletedTask; }
    }

    private sealed class Noop : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ReplyingChatClient(string reply) : IChatClient
    {
        public Func<bool>? WhileRunning { get; init; }
        public bool SawGateHeld { get; private set; }

        public bool Called { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Called = true;
            SawGateHeld = WhileRunning?.Invoke() ?? false;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates()) yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
