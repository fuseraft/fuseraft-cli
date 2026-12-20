using System.Text.Json;
using Microsoft.Agents.AI;

namespace fuseraft.Cli.Serve;

#pragma warning disable MAAI001
/// <summary>
/// An in-memory session store that forgets a session left idle past <c>idleTimeout</c>, and a caller's least recently
/// used past <c>maxSessionsPerCaller</c>, so a busy caller can't push out another's.
/// </summary>
// MAF's InMemoryAgentSessionStore is for development and testing and never forgets anything; MAF's A2A host never
// deletes a session either, so on a long-running serve every A2A conversation stayed in memory and loadable forever.
internal sealed class ExpiringAgentSessionStore(TimeSpan idleTimeout, int maxSessionsPerCaller, TimeProvider? time = null) : AgentSessionStore
{
    private sealed record Entry(JsonElement Session, DateTimeOffset LastUsed);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<AgentSessionStoreKey, Entry> _sessions = [];
    private readonly Lock _lock = new();

    internal int Count { get { lock (_lock) return _sessions.Count; } }

    public override async ValueTask SaveSessionAsync(
        AIAgent agent, AgentSessionStoreKey key, AgentSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(session);

        var serialized = await agent.SerializeSessionAsync(session, cancellationToken: cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            _sessions[key] = new Entry(serialized, now);
            RemoveExpired(now);
            var caller = CallerOf(key);
            var sessions = _sessions.Where(kv => CallerOf(kv.Key) == caller).ToList();
            foreach (var (oldest, _) in sessions.OrderBy(kv => kv.Value.LastUsed).Take(sessions.Count - maxSessionsPerCaller))
                _sessions.Remove(oldest);
        }
    }

    public override async ValueTask<AgentSession?> GetSessionAsync(
        AIAgent agent, AgentSessionStoreKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(key);

        JsonElement serialized;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            RemoveExpired(now);
            if (!_sessions.TryGetValue(key, out var entry)) return null;
            _sessions[key] = entry with { LastUsed = now };
            serialized = entry.Session;
        }
        return await agent.DeserializeSessionAsync(serialized, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public override ValueTask DeleteSessionAsync(
        AIAgent agent, AgentSessionStoreKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(key);

        lock (_lock) _sessions.Remove(key);
        return default;
    }

    // The partition MAF puts the IsolationKeyProvider's key in; its constant is internal.
    internal const string CallerPartition = "isolation";

    private static string? CallerOf(AgentSessionStoreKey key) =>
        key.Partitions is { } partitions && partitions.TryGetValue(CallerPartition, out var caller) ? caller : null;

    private void RemoveExpired(DateTimeOffset now)
    {
        foreach (var (key, entry) in _sessions.Where(kv => now - kv.Value.LastUsed > idleTimeout).ToList())
            _sessions.Remove(key);
    }
}
#pragma warning restore MAAI001
