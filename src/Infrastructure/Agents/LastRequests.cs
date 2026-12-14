using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Agents;

/// <summary>
/// The last request an agent's model accepted, so a compaction summary can start with the prefix the provider has just
/// cached instead of being billed whole.
/// </summary>
public sealed class LastRequests
{
    /// <summary>
    /// A request as it was sent: through <paramref name="Client"/>, the provider client below the agent's middleware.
    /// <paramref name="SeesHistory"/> is true when the agent sees the whole shared conversation, so the request holds it.
    /// <paramref name="CacheReadTokens"/> is how much of it the provider said it served from its cache.
    /// </summary>
    public sealed record Request(
        string Agent, IChatClient Client, IReadOnlyList<ChatMessage> Messages, ChatOptions? Options, string ModelId,
        bool SeesHistory, long CacheReadTokens);

    private Request? _latest;

    /// <summary>The most recent request of any agent, or null.</summary>
    public Request? Latest => Volatile.Read(ref _latest);

    public void Record(Request request) => Volatile.Write(ref _latest, request);

    /// <summary>Forgets the last request: the history it was built from has been replaced.</summary>
    public void Clear() => Volatile.Write(ref _latest, null);

    /// <summary>Whether one of the request's messages contains the first 200 characters of <paramref name="text"/>.</summary>
    public static bool Holds(Request request, string text)
    {
        var needle = text.Trim();
        needle = needle[..Math.Min(needle.Length, 200)];
        return request.Messages.Any(m => m.Text.Contains(needle, StringComparison.Ordinal));
    }

    /// <summary>
    /// Sends <paramref name="request"/> again with <paramref name="prompt"/> after it, so the provider reads the request
    /// from its cache and bills only the prompt in full. Returns the reply's text, empty when the model answered with a
    /// tool call instead.
    /// </summary>
    public static async Task<ChatResponse> ResendAsync(Request request, string prompt, CancellationToken cancellationToken)
    {
        List<ChatMessage> messages = [.. request.Messages, new ChatMessage(ChatRole.User, prompt)];
        return await request.Client.GetResponseAsync(messages, ResendOptions(request.Options), cancellationToken);
    }

    // The request's own options, so it matches what the provider cached: the same tools, as declarations only so nothing
    // can run one, and the same tool_choice (changing it drops Anthropic's message cache), except that a forced tool
    // call is relaxed so the model can reply with text.
    internal static ChatOptions? ResendOptions(ChatOptions? options)
    {
        if (options is null) return null;
        var resend = options.Clone();
        if (resend.Tools is { Count: > 0 } tools)
            resend.Tools = [.. tools.Select(t => t is AIFunction f ? f.AsDeclarationOnly() : t)];
        if (resend.ToolMode is RequiredChatToolMode)
            resend.ToolMode = null;
        return resend;
    }
}
