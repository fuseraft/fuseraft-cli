using System.Text;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class UserAgentHandlerTests : IAsyncLifetime
{
    private const string Completion = """
        {"id":"c1","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
        """;

    private readonly LoopbackHttpServer _server = new((_, res) =>
    {
        var body = Encoding.UTF8.GetBytes(Completion);
        res.ContentType = "application/json";
        return res.OutputStream.WriteAsync(body, 0, body.Length);
    });

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private string SentUserAgent => Assert.Single(_server.Requests).Headers["User-Agent"];

    [Fact]
    public void It_names_fuseraft_and_its_release_without_the_commit_or_platform()
    {
        Assert.StartsWith("fuseraft/", UserAgentHandler.Value);
        Assert.DoesNotContain("+", UserAgentHandler.Value);
        Assert.DoesNotContain(" ", UserAgentHandler.Value);
    }

    [Theory]
    [InlineData("openai", "m", "/v1")]
    [InlineData("anthropic", "claude-x", "")]
    [InlineData("ollama", "llama3:8b", "")]
    public async Task Every_provider_sends_it_in_place_of_its_sdks(string provider, string modelId, string path)
    {
        using var factory = new ChatClientFactory();
        var model = new ModelConfig { ModelId = modelId, Provider = provider, ApiKey = "k", Endpoint = _server.BaseUrl + path };

        try { await factory.Create(model).GetResponseAsync("hi"); } catch { /* only OpenAI's reply shape is served */ }

        Assert.Equal(UserAgentHandler.Value, _server.Requests.Last(r => r.Method == "POST").Headers["User-Agent"]);
    }

    [Fact]
    public async Task A_user_agent_set_in_a_models_headers_wins()
    {
        using var factory = new ChatClientFactory();
        var model = new ModelConfig
        {
            ModelId = "m", Provider = "openai", ApiKey = "k", Endpoint = _server.BaseUrl + "/v1",
            Headers = new() { ["User-Agent"] = "my-team/2" },
        };

        await factory.Create(model).GetResponseAsync("hi");

        Assert.Equal("my-team/2", SentUserAgent);
    }

    [Fact]
    public async Task Listing_models_sends_it()
    {
        try { await ProviderModelsClient.FetchAsync(_server.BaseUrl + "/v1", "k", isOllama: false); } catch { /* not a models list */ }

        Assert.Equal(UserAgentHandler.Value, SentUserAgent);
    }

    [Fact]
    public async Task Asking_a_gateway_for_a_models_limits_sends_it()
    {
        await ModelLimitsClient.FetchAsync("openai", _server.BaseUrl + "/v1", "m", "k", CancellationToken.None);

        Assert.All(_server.Requests, r => Assert.Equal(UserAgentHandler.Value, r.Headers["User-Agent"]));
        Assert.NotEmpty(_server.Requests);
    }
}
