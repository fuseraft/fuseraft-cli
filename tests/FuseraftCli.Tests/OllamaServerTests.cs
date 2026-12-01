using System.Net;
using System.Text;
using System.Text.Json;
using fuseraft.Infrastructure.Chat;

namespace FuseraftCli.Tests;

public sealed class OllamaServerTests
{
    private sealed class Routes(Dictionary<string, (HttpStatusCode Status, string Body)> answers) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add(request);
            Bodies.Add(request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult() ?? "");
            if (!answers.TryGetValue(request.RequestUri!.ToString(), out var a))
                throw new HttpRequestException("connection refused");
            return Task.FromResult(new HttpResponseMessage(a.Status) { Content = new StringContent(a.Body, Encoding.UTF8, "application/json") });
        }
    }

    // OllamaServer keeps each server's answers for the life of the process, so every test gets its own host.
    private static string Host() => $"http://ollama-{Guid.NewGuid():N}:11434";

    private static int? FromShow(string json) => OllamaServer.FromShow(JsonDocument.Parse(json).RootElement);

    [Theory]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434")]
    [InlineData("http://localhost:11434/v1/", "http://localhost:11434")]
    [InlineData("http://localhost:11434/", "http://localhost:11434")]
    [InlineData("http://192.168.1.5:11434", "http://192.168.1.5:11434")]
    public void RootOf_DropsTheOpenAiPath(string endpoint, string root) =>
        Assert.Equal(root, OllamaServer.RootOf(endpoint));

    [Theory]
    [InlineData("http://localhost:11434/v1", "", true)]
    [InlineData("http://192.168.1.5:11434", "", true)]
    [InlineData("localhost:11434/v1", "", true)]
    [InlineData("http://localhost:11434/v1", "sk-proxy", false)]
    [InlineData("https://api.openai.com/v1", "", false)]
    [InlineData("http://localhost:3000/api/openai/v1", "", false)]
    public void MayBeOllama_OnlyForAKeylessLocalServerAtV1OrItsRoot(string endpoint, string key, bool expected) =>
        Assert.Equal(expected, OllamaServer.MayBeOllama(endpoint, key));

    [Fact]
    public void FromShow_ModelsOwnNumCtx_Wins() =>
        Assert.Equal(65_536, FromShow("""{"parameters":"stop \"<|im_end|>\"\nnum_ctx                        65536","model_info":{"qwen3.context_length":40960}}"""));

    [Fact]
    public void FromShow_TrainedWindow_IsCapped() =>
        Assert.Equal(OllamaServer.DefaultMaxContextLength, FromShow("""{"model_info":{"general.architecture":"llama","llama.context_length":131072}}"""));

    [Fact]
    public void FromShow_SmallTrainedWindow_IsKept() =>
        Assert.Equal(8192, FromShow("""{"model_info":{"gemma.context_length":8192}}"""));

    [Fact]
    public void FromShow_NothingStated_IsNull() =>
        Assert.Null(FromShow("""{"parameters":"temperature 0.7","model_info":{}}"""));

    [Fact]
    public async Task IsOllama_WhenItAnswersVersion()
    {
        var host = Host();
        using var http = new HttpMessageInvoker(new Routes(new() { [$"{host}/api/version"] = (HttpStatusCode.OK, """{"version":"0.13.0"}""") }));

        Assert.True(await OllamaServer.IsOllamaAsync(http, host, CancellationToken.None));
    }

    [Fact]
    public async Task IsNotOllama_WhenVersionIsMissingOrNotOllamas()
    {
        var notFound = Host();
        var other    = Host();
        using var http = new HttpMessageInvoker(new Routes(new()
        {
            [$"{notFound}/api/version"] = (HttpStatusCode.NotFound, "{}"),
            [$"{other}/api/version"]    = (HttpStatusCode.OK, """{"error":"Unexpected endpoint or method."}"""),
        }));

        Assert.False(await OllamaServer.IsOllamaAsync(http, notFound, CancellationToken.None));
        Assert.False(await OllamaServer.IsOllamaAsync(http, other, CancellationToken.None));
    }

    [Fact]
    public async Task IsOllama_ServerThatWasDown_IsAskedAgain()
    {
        var host = Host();
        var answers = new Dictionary<string, (HttpStatusCode, string)>();
        var routes = new Routes(answers);
        using var http = new HttpMessageInvoker(routes);

        Assert.False(await OllamaServer.IsOllamaAsync(http, host, CancellationToken.None));
        answers[$"{host}/api/version"] = (HttpStatusCode.OK, """{"version":"0.13.0"}""");

        Assert.True(await OllamaServer.IsOllamaAsync(http, host, CancellationToken.None));
        Assert.True(await OllamaServer.IsOllamaAsync(http, host, CancellationToken.None));
        Assert.Equal(2, routes.Seen.Count);
    }

    [Fact]
    public async Task ContextLength_IsAskedOncePerModel()
    {
        var host = Host();
        var routes = new Routes(new() { [$"{host}/api/show"] = (HttpStatusCode.OK, """{"model_info":{"qwen3.context_length":40960}}""") });
        using var http = new HttpMessageInvoker(routes);

        Assert.Equal(32_768, await OllamaServer.ContextLengthAsync(http, host, "qwen3:8b", null, CancellationToken.None));
        Assert.Equal(32_768, await OllamaServer.ContextLengthAsync(http, host, "qwen3:8b", null, CancellationToken.None));

        var request = Assert.Single(routes.Seen);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Contains("\"qwen3:8b\"", routes.Bodies[0]);
    }

    [Fact]
    public async Task ContextLength_Configured_IsNotAsked()
    {
        var routes = new Routes([]);
        using var http = new HttpMessageInvoker(routes);

        Assert.Equal(8192, await OllamaServer.ContextLengthAsync(http, Host(), "qwen3:8b", 8192, CancellationToken.None));
        Assert.Empty(routes.Seen);
    }

    [Fact]
    public async Task ContextLength_ServerDown_IsNull()
    {
        using var http = new HttpMessageInvoker(new Routes([]));

        Assert.Null(await OllamaServer.ContextLengthAsync(http, Host(), "qwen3:8b", null, CancellationToken.None));
    }
}
