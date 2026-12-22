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
/// execution, which can run concurrently across agents (parallel and fan-out branches)
/// — unlike <c>ContextBudgetManager</c>'s per-turn state, which is only ever
/// touched from the session runner's single-threaded post-turn recording.
/// </para>
/// </summary>
public sealed class AdaptiveTrimTracker(TimeProvider? time = null)
{
    private readonly ConcurrentDictionary<string, byte> _trimmedAgents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The session's context meter; carried here because this tracker already reaches every client the session builds.</summary>
    public fuseraft.Infrastructure.Context.ContextMeter Meter { get; } = new(time);

    /// <summary>The session's context policy: offload threshold, trim depth, cold-cache trims.</summary>
    public fuseraft.Infrastructure.Context.ContextPolicy Policy { get; } = new();

    /// <summary>What the person pinned to or dropped from the context.</summary>
    public fuseraft.Infrastructure.Context.ContextPins Pins { get; } = new();

    /// <summary>
    /// One model call's usage, by agent, as soon as the provider reports it: lets a host hold a run to a token budget
    /// inside one long turn (<c>run --bridge</c> sends it as <c>usage</c>).
    /// </summary>
    public event Action<string, Microsoft.Extensions.AI.UsageDetails>? ModelCallCompleted;

    internal void RecordModelCall(string agent, Microsoft.Extensions.AI.UsageDetails? usage)
    {
        if (usage is null || ModelCallCompleted is not { } handler) return;
        try { handler(agent, usage); } catch (Exception) { }
    }

    /// <summary>The last request an agent's model accepted, for a compaction summary to start from.</summary>
    public LastRequests LastRequests { get; } = new();

    /// <summary>
    /// The last request, while the provider's cache of it should still be warm: no longer idle than the model's cache
    /// lifetime. Null otherwise, since resending a whole conversation the cache has dropped costs more than it saves.
    /// </summary>
    public LastRequests.Request? WarmLastRequest()
    {
        if (LastRequests.Latest is not { } last) return null;
        var ttl = Meter.Lifetimes?.TtlFor(last.ModelId) ?? fuseraft.Infrastructure.Context.ContextPolicy.DefaultCacheTtl;
        return Meter.Idle is { } idle && idle >= ttl ? null : last;
    }

    /// <summary>Starts the context bookkeeping over for a new chat or run; the policy's mode stays.</summary>
    public void ResetContext()
    {
        Meter.Reset();
        Policy.Reset();
        Pins.Clear();
        LastRequests.Clear();
    }

    /// <summary>Marks that <paramref name="agentName"/> needed adaptive trim to complete a call.</summary>
    public void RecordTrim(string agentName) => _trimmedAgents[agentName] = 0;

    /// <summary>
    /// Returns <c>true</c> and clears the flag if <paramref name="agentName"/> needed adaptive
    /// trim since the last check; returns <c>false</c> without side effects otherwise.
    /// </summary>
    public bool ConsumeTrim(string agentName) => _trimmedAgents.TryRemove(agentName, out _);
}
