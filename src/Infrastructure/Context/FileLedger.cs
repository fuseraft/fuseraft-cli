using fuseraft.Core.Models.Config;
using System.Security.Cryptography;

namespace fuseraft.Infrastructure.Context;

/// <summary>One file that changed after the agent last saw it.</summary>
public sealed record FileChange(string Path, bool Deleted)
{
    /// <summary>True when <see cref="Before"/> and <see cref="After"/> were taken when the change was found: SHA-256, lower-case hex, or "absent"; null when too large to hash.</summary>
    public bool Hashed { get; init; }
    public string? Before { get; init; }
    public string? After { get; init; }

    /// <summary>Found before the tool call <see cref="CallId"/> named, rather than while it ran.</summary>
    public bool Outside { get; init; }
    public string? CallId { get; init; }
}

/// <summary>
/// What the agent has seen of each file through the file tools, so a change it didn't make through them (a shell command,
/// an editor, another process) is reported before it acts on an out-of-date copy, and a full rewrite from that copy is
/// refused until it reads the file again.
/// <para>
/// Each team run builds its own ledger; the REPL uses <see cref="Shared"/>. Within a run, each agent and parallel branch
/// is its own observer (<see cref="ObserveAs"/>): one agent reading or writing a file never freshens another's copy.
/// </para>
/// </summary>
public sealed class FileLedger
{
    /// <summary>The REPL's ledger: one conversation per process, cleared when it starts over. Team runs build their own.</summary>
    public static FileLedger Shared { get; } = new();

    // Who is looking: set around each tool call of a team run's agent, so it flows into the tools that call.
    private static readonly AsyncLocal<string?> CurrentObserver = new();

    /// <summary>Makes the calls that follow, in this async flow, see files as <paramref name="observer"/> (an agent, in a branch).</summary>
    public static void ObserveAs(string? observer) => CurrentObserver.Value = observer;

    /// <summary>Keeps a view per observer: a team run's ledger, whose agents and branches work side by side. The REPL's has one agent.</summary>
    public bool SeparateObservers { get; init; }

    private string Observer => SeparateObservers ? CurrentObserver.Value ?? "" : "";

    private string Key(string path) => Observer + "\0" + path;

    private const int  MaxHashBytes     = 4 * 1024 * 1024;
    private static readonly TimeSpan RecentWrite = TimeSpan.FromSeconds(2);

    private sealed class Entry
    {
        public string   Path = "";
        public string   Observer = "";
        public long     Size;
        public DateTime WriteUtc;
        public string?  Hash;
        public bool     Stale;
        public long     LastUse;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private long _clock;
    private readonly List<(FileChange Change, object? Scope)> _toolChanges = [];

    /// <summary>Names the unit of work a change is noted in, so <see cref="TakeToolChanges"/> gives each unit its own.</summary>
    public Func<object?>? ToolChangeScope { get; set; }

    /// <summary>
    /// Keep what <see cref="NoteToolChanges"/> is given for <see cref="TakeToolChanges"/>: on for an orchestration, whose
    /// change log counts a file a shell command rewrote as written, and off otherwise, so nothing piles up unread.
    /// </summary>
    public bool CollectToolChanges { get; set; }

    /// <summary>
    /// How many of the files seen most recently are tracked. Each is checked with one lookup before and after every tool
    /// call, which adds up on a network share. 0 turns tracking off: no change notices and no stale-write refusals.
    /// </summary>
    public int TrackedFiles { get; set; } = FilesConfig.DefaultTrackedFiles;

    /// <summary>Changes found while one of the agent's own tools ran, which its change log attributes to it.</summary>
    public void NoteToolChanges(IEnumerable<FileChange> changes)
    {
        if (!CollectToolChanges) return;
        var scope = ToolChangeScope?.Invoke();
        lock (_toolChanges)
            foreach (var change in changes) _toolChanges.Add((change, scope));
    }

    /// <summary>Everything noted since the last call in the unit of work <paramref name="scope"/> names.</summary>
    public IReadOnlyList<FileChange> TakeToolChanges(object? scope = null)
    {
        lock (_toolChanges)
        {
            var taken = _toolChanges.Where(c => Equals(c.Scope, scope)).Select(c => c.Change).ToList();
            _toolChanges.RemoveAll(c => Equals(c.Scope, scope));
            return taken;
        }
    }

    /// <summary>The agent has just read or written <paramref name="path"/> through the file tools.</summary>
    public void RecordSeen(string path)
    {
        if (TrackedFiles <= 0) return;
        var info = new FileInfo(path);
        if (!info.Exists) { Forget(path); return; }
        var entry = Capture(info);
        entry.Path = path;
        entry.Observer = Observer;
        lock (_lock)
        {
            entry.LastUse = ++_clock;
            _entries[Key(path)] = entry;
            while (_entries.Count > TrackedFiles)
                _entries.Remove(_entries.MinBy(e => e.Value.LastUse).Key);
        }
    }

    public void Forget(string path) { lock (_lock) _entries.Remove(Key(path)); }

    /// <summary>Drops everything: the conversation that saw these files is gone.</summary>
    public void Clear()
    {
        lock (_lock) _entries.Clear();
        lock (_toolChanges) _toolChanges.Clear();
    }

    /// <summary>
    /// True when the agent's copy of <paramref name="path"/> is out of date: it changed after the agent last read or
    /// wrote it, whether or not that change has been reported yet. False for a file it has never seen.
    /// </summary>
    public bool IsStale(string path)
    {
        Entry? entry;
        lock (_lock)
            if (!_entries.TryGetValue(Key(path), out entry)) return false;
        if (entry.Stale) return true;
        var info = new FileInfo(path);
        return !info.Exists || Differs(entry, info);
    }

    /// <summary>
    /// Every file the current observer has seen that has changed since it last saw or swept it; each is marked stale and
    /// reported once. Other observers' copies are checked when they next act.
    /// </summary>
    public IReadOnlyList<FileChange> Sweep()
    {
        var observer = Observer;
        List<KeyValuePair<string, Entry>> entries;
        lock (_lock) entries = [.. _entries.Where(e => e.Value.Observer == observer)];

        var changes = new List<FileChange>();
        foreach (var (key, entry) in entries)
        {
            var path = entry.Path;
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                lock (_lock) _entries.Remove(key);
                changes.Add(new FileChange(path, Deleted: true) { Hashed = true, Before = entry.Hash?.ToLowerInvariant(), After = "absent" });
                continue;
            }
            if (!Differs(entry, info))
            {
                lock (_lock) entry.WriteUtc = info.LastWriteTimeUtc;   // a touch: don't hash it again next time
                continue;
            }

            var now = Capture(info);
            now.Path = path;
            now.Observer = observer;
            lock (_lock)
            {
                now.Stale   = true;
                now.LastUse = entry.LastUse;
                _entries[key] = now;
            }
            changes.Add(new FileChange(path, Deleted: false) { Hashed = true, Before = entry.Hash?.ToLowerInvariant(), After = now.Hash?.ToLowerInvariant() });
        }
        return changes;
    }

    // Size and timestamp first; the hash settles a touch that changed the timestamp but not the bytes. A recent timestamp
    // isn't trusted: a write in the same clock tick (about 15 ms on Windows) wouldn't move it, so until it's older the
    // file is compared by hash.
    private static bool Differs(Entry entry, FileInfo info)
    {
        var sameStamp = entry.Size == info.Length && entry.WriteUtc == info.LastWriteTimeUtc;
        // Too large to hash: size and time are all there is.
        if (sameStamp && (entry.Hash is null || DateTime.UtcNow - info.LastWriteTimeUtc >= RecentWrite)) return false;
        if (entry.Hash is null || info.Length != entry.Size) return true;
        try
        {
            return HashOf(info) != entry.Hash;
        }
        catch (IOException) { return true; }
    }

    private static Entry Capture(FileInfo info)
    {
        var entry = new Entry { Size = info.Length, WriteUtc = info.LastWriteTimeUtc };
        try
        {
            if (info.Length <= MaxHashBytes) entry.Hash = HashOf(info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return entry;
    }

    private static string HashOf(FileInfo info)
    {
        using var stream = info.OpenRead();
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
