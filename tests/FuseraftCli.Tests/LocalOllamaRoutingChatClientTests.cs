using fuseraft.Core.Models;
using fuseraft.Infrastructure.Chat;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class LocalOllamaRoutingChatClientTests
{
    private sealed class Named(string name) : IChatClient
    {
        public bool Disposed { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, name)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, name);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => Disposed = true;
    }

    private static readonly ChatMessage[] Hi = [new(ChatRole.User, "hi")];

    [Fact]
    public async Task Ollama_GoesNative()
    {
        var ollama = new Named("native");
        using var client = new LocalOllamaRoutingChatClient(new Named("openai"), () => ollama, _ => Task.FromResult(true));

        Assert.Equal("native", (await client.GetResponseAsync(Hi)).Text);
        var streamed = "";
        await foreach (var u in client.GetStreamingResponseAsync(Hi)) streamed += u.Text;
        Assert.Equal("native", streamed);
    }

    [Fact]
    public async Task AnotherLocalServer_StaysOpenAiCompatible()
    {
        var created = false;
        using var client = new LocalOllamaRoutingChatClient(new Named("openai"), () => { created = true; return new Named("native"); }, _ => Task.FromResult(false));

        Assert.Equal("openai", (await client.GetResponseAsync(Hi)).Text);
        Assert.False(created);
    }

    [Fact]
    public async Task Dispose_ReleasesBoth()
    {
        var openAi = new Named("openai");
        var ollama = new Named("native");
        var client = new LocalOllamaRoutingChatClient(openAi, () => ollama, _ => Task.FromResult(true));
        await client.GetResponseAsync(Hi);

        client.Dispose();

        Assert.True(openAi.Disposed);
        Assert.True(ollama.Disposed);
    }

    [Theory]
    [InlineData("http://localhost:11434/v1", "", true)]
    [InlineData("http://localhost:11434/v1", "sk-proxy", false)]
    [InlineData("https://api.openai.com/v1", "sk-test", false)]
    public void Factory_WrapsOnlyAKeylessLocalOpenAiEndpoint(string endpoint, string key, bool wrapped)
    {
        using var factory = new ChatClientFactory();

        using var client = factory.Create(new ModelConfig { ModelId = "qwen3:8b", Provider = "openai", Endpoint = endpoint, ApiKey = key });

        Assert.Equal(wrapped, client.GetService<LocalOllamaRoutingChatClient>() is not null);
    }
}
