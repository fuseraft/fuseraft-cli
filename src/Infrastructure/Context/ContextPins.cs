namespace fuseraft.Infrastructure.Context;

/// <summary>Paths whose tool results the person pinned against trimming, and results (by call id) they dropped from requests.</summary>
public sealed class ContextPins
{
    private readonly Lock _lock = new();
    private readonly List<string> _pinned = [];
    private readonly HashSet<string> _dropped = new(StringComparer.Ordinal);

    /// <summary>Note sent in place of a result the person dropped.</summary>
    public const string DroppedNote = "[RESULT DROPPED by the user from context — not the real output, do not reuse this as data. Re-run the tool if you need it again.]";

    public IReadOnlyList<string> Pinned { get { lock (_lock) return [.. _pinned]; } }

    public int DroppedCount { get { lock (_lock) return _dropped.Count; } }

    /// <summary>Goes up with every drop, so a request can tell the dropped set changed since the last one.</summary>
    public int Version { get { lock (_lock) return _version; } }
    private int _version;

    /// <summary>Pins <paramref name="pattern"/>; false when it already was.</summary>
    public bool Pin(string pattern)
    {
        pattern = pattern.Trim();
        lock (_lock)
        {
            if (pattern.Length == 0 || _pinned.Contains(pattern, StringComparer.Ordinal)) return false;
            _pinned.Add(pattern);
            return true;
        }
    }

    /// <summary>Removes the pin on <paramref name="pattern"/>; false when there was none.</summary>
    public bool Unpin(string pattern)
    {
        lock (_lock) return _pinned.Remove(pattern.Trim());
    }

    /// <summary>Drops the results with these call ids; returns how many weren't dropped already.</summary>
    public int Drop(IEnumerable<string> callIds)
    {
        lock (_lock)
        {
            var added = callIds.Count(_dropped.Add);
            if (added > 0) _version++;
            return added;
        }
    }

    public bool IsDropped(string callId)
    {
        lock (_lock) return _dropped.Contains(callId);
    }

    /// <summary>Whether a call with these path-like arguments (see <see cref="ContextMeter.AnchorsOf"/>) is pinned.</summary>
    public bool IsPinned(IReadOnlyCollection<string> anchors)
    {
        if (anchors.Count == 0) return false;
        lock (_lock)
            return _pinned.Count > 0 && anchors.Any(a => _pinned.Any(p => a.Contains(p, StringComparison.Ordinal)));
    }

    /// <summary>Forgets every pin and drop: a new chat.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _pinned.Clear();
            if (_dropped.Count > 0) _version++;
            _dropped.Clear();
        }
    }
}
