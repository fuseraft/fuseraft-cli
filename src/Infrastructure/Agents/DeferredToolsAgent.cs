using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using fuseraft.Infrastructure.Tools;

namespace fuseraft.Infrastructure.Agents;

/// <summary>
/// Gives each run of an agent the deferred tools it has loaded so far. <see cref="ChatClientAgent"/> rebuilds its tool
/// list every run, so a tool <c>find_tools</c> added mid-turn would otherwise be gone on the agent's next turn.
/// </summary>
/// <remarks>
/// Must wrap the agent outermost, outside <c>ChangeTracker</c> and the sandbox filter. MAF's function middleware attaches
/// itself through the run options (a chat-client factory that wraps every tool in the request, including ones added
/// mid-turn), so a layer under it that built fresh options, or a chat-client layer that replaced the tool list, would let
/// those calls run without the middleware. This only adds tools to the options it is given.
/// <para>
/// <paramref name="builtWith"/> names the tools the agent was constructed with (loaded ones among them, when its
/// instructions named them): MAF sends those itself, and adding one again would fail the run on a duplicate name.
/// </para>
/// </remarks>
internal sealed class DeferredToolsAgent(AIAgent inner, DeferredTools deferred, IEnumerable<string> builtWith) : DelegatingAIAgent(inner)
{
    private readonly HashSet<string> _builtWith = new(builtWith, StringComparer.OrdinalIgnoreCase);

    protected override Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages, AgentSession? session = null, AgentRunOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.RunCoreAsync(messages, session, WithLoaded(options), cancellationToken);

    protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages, AgentSession? session = null, AgentRunOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.RunCoreStreamingAsync(messages, session, WithLoaded(options), cancellationToken);

    internal AgentRunOptions? WithLoaded(AgentRunOptions? options)
    {
        var loaded = deferred.LoadedTools().Where(t => !_builtWith.Contains(t.Name)).ToList();
        if (loaded.Count == 0) return options;

        ChatClientAgentRunOptions run;
        if (options is null) run = new ChatClientAgentRunOptions();
        else if (options is ChatClientAgentRunOptions given) run = (ChatClientAgentRunOptions)given.Clone();
        else return options;

        var chat = run.ChatOptions?.Clone() ?? new ChatOptions();
        List<AITool> tools = [.. chat.Tools ?? []];
        tools.AddRange(loaded.Where(t => !tools.Any(existing => existing.Name == t.Name)));
        chat.Tools = tools;
        run.ChatOptions = chat;
        return run;
    }
}
