using Microsoft.Extensions.AI;

namespace fuseraft.Core.Models.Context;

/// <summary>
/// The fully assembled context produced by <see cref="fuseraft.Core.Interfaces.IContextAssemblyPipeline"/>
/// for a single agent invocation.
///
/// <para>
/// <see cref="Messages"/> is the ready-to-use message list to pass to <c>agent.RunAsync()</c>.
/// The system prompt is always the first message when non-empty.
/// </para>
/// </summary>
public sealed record AssembledContext(
    string SystemPrompt,
    IReadOnlyList<ChatMessage>     Messages,
    TokenBudget                    Budget,
    ContextAssemblyMetrics         Metrics);
