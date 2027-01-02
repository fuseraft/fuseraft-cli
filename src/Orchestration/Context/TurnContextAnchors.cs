using Microsoft.Extensions.AI;

namespace fuseraft.Orchestration.Context;

/// <summary>
/// Keeps what an agent that sees the conversation was sent after it in earlier turns (its context sources, a fork
/// directive) at the place it was sent, so each turn's request extends the agent's previous one and the provider's
/// cached prefix holds. The shared history is never changed; this is one agent's view of it.
/// </summary>
internal sealed class TurnContextAnchors(int maxKeptChars = TurnContextAnchors.DefaultMaxKeptChars)
{
    /// <summary>Past this many characters of earlier tails, they are dropped all at once (one cache miss), not one by one.</summary>
    internal const int DefaultMaxKeptChars = 40_000;

    private readonly Dictionary<string, List<(ChatMessage After, List<ChatMessage> Tail)>> _byAgent = new(StringComparer.Ordinal);

    /// <summary>Forgets every agent's tails, for a run that moves to another session.</summary>
    public void Clear() => _byAgent.Clear();

    /// <summary>
    /// Returns <paramref name="context"/> with <paramref name="agent"/>'s earlier tails back where it saw them, and
    /// remembers this turn's tail: the messages after the last one that came from <paramref name="history"/>.
    /// </summary>
    public IList<ChatMessage> Apply(string agent, IList<ChatMessage> context, IEnumerable<ChatMessage> history)
    {
        var shared = new HashSet<ChatMessage>(history, ReferenceEqualityComparer.Instance);
        var last = -1;
        for (var i = context.Count - 1; i >= 0 && last < 0; i--)
            if (shared.Contains(context[i])) last = i;
        if (last < 0) return context;

        var earlier = _byAgent.GetValueOrDefault(agent) ?? [];
        if (earlier.Sum(a => a.Tail.Sum(m => m.Text?.Length ?? 0)) > maxKeptChars)
            earlier = [];

        // An earlier tail whose anchor is gone (compaction replaced it, or a window filter dropped it) goes with it.
        var kept = new List<(ChatMessage After, List<ChatMessage> Tail)>();
        var result = new List<ChatMessage>(context.Count);
        for (var i = 0; i <= last; i++)
        {
            result.Add(context[i]);
            foreach (var anchor in earlier)
                if (ReferenceEquals(anchor.After, context[i]))
                {
                    result.AddRange(anchor.Tail);
                    kept.Add(anchor);
                }
        }

        var tail = context.Skip(last + 1).ToList();
        result.AddRange(tail);
        kept.Add((context[last], tail));
        _byAgent[agent] = kept;
        return result;
    }

    /// <summary>Adds <paramref name="message"/>, appended to <paramref name="agent"/>'s request after <see cref="Apply"/>, to this turn's tail.</summary>
    public void AddToTail(string agent, ChatMessage message)
    {
        if (_byAgent.TryGetValue(agent, out var kept) && kept.Count > 0)
            kept[^1].Tail.Add(message);
    }
}
