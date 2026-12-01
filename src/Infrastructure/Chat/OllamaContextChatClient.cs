using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Chat;

/// <summary>
/// Sends every Ollama chat the context window from <see cref="OllamaServer.ContextLengthAsync"/> as <c>num_ctx</c>,
/// the same one for each call so Ollama never reloads the model between them. A call that sets its own keeps it.
/// </summary>
internal sealed class OllamaContextChatClient(
    IChatClient inner, string root, string model, int? configured, HttpMessageInvoker? http = null)
    : DelegatingChatClient(inner)
{
    internal const string NumCtx = "num_ctx";

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        await base.GetResponseAsync(messages, await WithContextAsync(options, cancellationToken), cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        options = await WithContextAsync(options, cancellationToken);
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            yield return update;
    }

    private async Task<ChatOptions?> WithContextAsync(ChatOptions? options, CancellationToken ct)
    {
        if (options?.AdditionalProperties?.ContainsKey(NumCtx) == true) return options;
        if (await OllamaServer.ContextLengthAsync(http, root, model, configured, ct) is not { } length) return options;
        var copy = options?.Clone() ?? new ChatOptions();
        copy.AdditionalProperties = copy.AdditionalProperties?.Clone() ?? [];
        copy.AdditionalProperties[NumCtx] = length;
        return copy;
    }
}
