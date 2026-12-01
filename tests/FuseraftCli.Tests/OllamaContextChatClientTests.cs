using System.Net;
using System.Text;
using fuseraft.Infrastructure.Chat;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class OllamaContextChatClientTests
{
    private sealed class Recorder : IChatClient
    {
        public List<ChatOptions?> Options { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Options.Add(options);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Options.Add(options);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class Show(string? body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            body is null
                ? throw new HttpRequestException("connection refused")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static readonly ChatMessage[] Hi = [new(ChatRole.User, "hi")];

    private static (OllamaContextChatClient Client, Recorder Inner) Build(string? showBody, int? configured = null)
    {
        var inner = new Recorder();
        var http = new HttpMessageInvoker(new Show(showBody));
        return (new OllamaContextChatClient(inner, $"http://ollama-{Guid.NewGuid():N}:11434", "qwen3:8b", configured, http), inner);
    }

    [Fact]
    public async Task EveryCall_RequestsTheModelsWindow()
    {
        var (client, inner) = Build("""{"model_info":{"qwen3.context_length":40960}}""");

        await client.GetResponseAsync(Hi);
        await foreach (var _ in client.GetStreamingResponseAsync(Hi, new ChatOptions { Temperature = 0.2f })) { }

        Assert.All(inner.Options, o => Assert.Equal(32_768, o!.AdditionalProperties![OllamaContextChatClient.NumCtx]));
        Assert.Equal(0.2f, inner.Options[1]!.Temperature);
    }

    [Fact]
    public async Task CallersOptions_AreNotChanged()
    {
        var (client, _) = Build(null, configured: 8192);
        var options = new ChatOptions { AdditionalProperties = new() { ["seed"] = 1 } };

        await client.GetResponseAsync(Hi, options);

        Assert.False(options.AdditionalProperties.ContainsKey(OllamaContextChatClient.NumCtx));
    }

    [Fact]
    public async Task ACallsOwnNumCtx_IsKept()
    {
        var (client, inner) = Build(null, configured: 8192);

        await client.GetResponseAsync(Hi, new ChatOptions { AdditionalProperties = new() { [OllamaContextChatClient.NumCtx] = 4096 } });

        Assert.Equal(4096, inner.Options[0]!.AdditionalProperties![OllamaContextChatClient.NumCtx]);
    }

    [Fact]
    public async Task UnknownWindow_LeavesOllamasDefault()
    {
        var (client, inner) = Build(null);

        await client.GetResponseAsync(Hi);

        Assert.Null(inner.Options[0]);
    }
}
