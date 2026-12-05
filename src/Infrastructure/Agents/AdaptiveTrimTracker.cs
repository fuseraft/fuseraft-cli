using System.Collections.Concurrent;

namespace fuseraft.Infrastructure.Agents;

/// <summary>
/// Records which agents needed <see cref="AgentMiddlewareBuilder"/>'s adaptive context-trim
/// retry to survive a provider call this cycle. A hit means that agent's context was already
/// too large for a single request — not just approaching a budget — so
/// <c>CompactionCoordinator</c> forces a real compaction before the next turn instead of
/// letting the same oversized history recur.
///
/// <para>
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> because this is written from inside agent
/// execution, which can run concurrently across agents (graph parallel fan-out, map-reduce,
/// scatter-gather) — unlike <c>ContextBudgetManager</c>'s per-turn state, which is only ever
/// touched from the session runner's single-threaded post-turn recording.
/// </para>
/// </summary>
public sealed class AdaptiveTrimTracker
{
    private readonly ConcurrentDictionary<string, byte> _trimmedAgents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The session's context meter; carried here because this tracker already reaches every client the session builds.</summary>
    public fuseraft.Infrastructure.Context.ContextMeter Meter { get; } = new();

    /// <summary>The session's context policy: offload threshold, trim depth, cold-cache trims.</summary>
    public fuseraft.Infrastructure.Context.ContextPolicy Policy { get; } = new();

    /// <summary>What the person pinned to or dropped from the context.</summary>
    public fuseraft.Infrastructure.Context.ContextPins Pins { get; } = new();

    /// <summary>Starts the context bookkeeping over for a new chat or run; the policy's mode stays.</summary>
    public void ResetContext()
    {
        Meter.Reset();
        Policy.Reset();
        Pins.Clear();
    }

    /// <summary>Marks that <paramref name="agentName"/> needed adaptive trim to complete a call.</summary>
    public void RecordTrim(string agentName) => _trimmedAgents[agentName] = 0;

    /// <summary>
    /// Returns <c>true</c> and clears the flag if <paramref name="agentName"/> needed adaptive
    /// trim since the last check; returns <c>false</c> without side effects otherwise.
    /// </summary>
    public bool ConsumeTrim(string agentName) => _trimmedAgents.TryRemove(agentName, out _);
}
