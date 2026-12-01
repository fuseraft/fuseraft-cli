using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Chat;

/// <summary>
/// An OpenAI-compatible client for a local server that may be Ollama's <c>/v1</c>, which takes no <c>num_ctx</c>:
/// once the server answers as Ollama, chats go through <paramref name="createOllama"/>'s native client instead.
/// </summary>
internal sealed class LocalOllamaRoutingChatClient(
    IChatClient openAi, Func<IChatClient> createOllama, Func<CancellationToken, Task<bool>> isOllama) : IChatClient
{
    private readonly Lazy<IChatClient> _ollama = new(createOllama);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        await (await TargetAsync(cancellationToken)).GetResponseAsync(messages, options, cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var target = await TargetAsync(cancellationToken);
        await foreach (var update in target.GetStreamingResponseAsync(messages, options, cancellationToken))
            yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : openAi.GetService(serviceType, serviceKey);

    public void Dispose()
    {
        openAi.Dispose();
        if (_ollama.IsValueCreated) _ollama.Value.Dispose();
    }

    private async Task<IChatClient> TargetAsync(CancellationToken ct) =>
        await isOllama(ct) ? _ollama.Value : openAi;
}
