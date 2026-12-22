using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace fuseraft.Core.Bots;

/// <summary>What an audit line records.</summary>
public static class BotAuditEvents
{
    public const string Wake     = "wake";
    public const string WakeEnd  = "wakeEnd";
    public const string Allowed  = "allowed";
    public const string Asked    = "asked";
    public const string Refused  = "refused";
    public const string Approved = "approved";
    public const string Denied   = "denied";
    public const string Answered = "answered";
    public const string Enabled  = "enabled";
    public const string Paused   = "paused";
    public const string Resumed  = "resumed";
    public const string Message  = "message";
    public const string TeamRun    = "teamRun";
    public const string TeamRunEnd = "teamRunEnd";
}

/// <summary>One decision or event in a bot's audit log.</summary>
public sealed record BotAuditEntry
{
    public long Seq { get; init; }
    public DateTimeOffset At { get; init; }
    public string Event { get; init; } = "";
    public string? RunId { get; init; }
    /// <summary>Where it was decided: a wake, a chat, or a person's answer.</summary>
    public string? Where { get; init; }
    public BotApprovalRequest? Request { get; init; }
    public string? Rule { get; init; }
    public string? By { get; init; }
    public string? Detail { get; init; }
    /// <summary>The previous line's hash; the first line's is all zeroes.</summary>
    public string Prev { get; init; } = "";
    public string Hash { get; init; } = "";
}

/// <summary>The outcome of checking a log's chain.</summary>
public sealed record BotAuditCheck(bool Intact, int Lines, string? Head, string? Problem);

/// <summary>
/// A bot's audit log (<c>audit.jsonl</c> in its state folder): every call its rules allowed, asked about or refused, every
/// answer a person gave and who gave it, every wake and every enable. Append-only and hash-chained: each line carries the
/// SHA-256 of the line before it and of itself, so editing, inserting, removing or reordering a line breaks the chain from
/// there on, and <see cref="Verify"/> says where.
/// </summary>
public static class BotAudit
{
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    private const string HashField = ",\"hash\":\"";

    private static readonly JsonSerializerOptions Line = new(BotStore.Json) { WriteIndented = false };

    public static string PathFor(BotStore store) => System.IO.Path.Combine(store.Root, "audit.jsonl");

    /// <summary>Appends one entry, chained to the last. Never throws: a log that can't be written mustn't stop the bot.</summary>
    public static BotAuditEntry? Append(BotStore store, BotAuditEntry entry)
    {
        try
        {
            return store.WithLock(() =>
            {
                var path = PathFor(store);
                var (seq, prev) = Tail(path);
                var body = JsonSerializer.Serialize(entry with { Seq = seq + 1, Prev = prev, Hash = "" }, Line);
                body = StripHash(body);
                var hash = HashOf(body);
                File.AppendAllText(path, body[..^1] + HashField + hash + "\"}\n");
                return entry with { Seq = seq + 1, Prev = prev, Hash = hash };
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>The log, oldest first. Lines that don't parse are skipped here; <see cref="Verify"/> reports them.</summary>
    public static IReadOnlyList<BotAuditEntry> Read(BotStore store, long afterSeq = 0)
    {
        var path = PathFor(store);
        if (!File.Exists(path)) return [];
        var entries = new List<BotAuditEntry>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonSerializer.Deserialize<BotAuditEntry>(line, BotStore.Json) is { } e && e.Seq > afterSeq) entries.Add(e);
            }
            catch (JsonException) { }
        }
        return entries;
    }

    /// <summary>
    /// Checks the chain. With <paramref name="expectedHead"/>, a head recorded elsewhere (another machine, a dashboard; at least
    /// its first 12 characters, as <c>bot audit --verify</c> prints them),
    /// it also checks that line is still there, which catches a log cut short or rewritten from the start.
    /// </summary>
    public static BotAuditCheck Verify(BotStore store, string? expectedHead = null)
    {
        var path = PathFor(store);
        if (!File.Exists(path)) return new BotAuditCheck(expectedHead is null, 0, null, expectedHead is null ? null : "There's no audit log.");
        var prev = Genesis;
        long seq = 0;
        var n = 0;
        var sawExpected = expectedHead is null;
        foreach (var raw in File.ReadLines(path))
        {
            n++;
            if (raw.Length == 0 && n > 0) return Broken(n, prev, "an empty line");
            var at = raw.LastIndexOf(HashField, StringComparison.Ordinal);
            if (at < 0 || !raw.EndsWith("\"}", StringComparison.Ordinal)) return Broken(n, prev, "a line with no hash");
            var body   = raw[..at] + "}";
            var stated = raw[(at + HashField.Length)..^2];
            BotAuditEntry? entry;
            try { entry = JsonSerializer.Deserialize<BotAuditEntry>(raw, BotStore.Json); }
            catch (JsonException) { return Broken(n, prev, "a line that isn't JSON"); }
            if (entry is null) return Broken(n, prev, "a line that isn't JSON");
            if (HashOf(body) != stated || entry.Hash != stated) return Broken(n, prev, "a line that was changed");
            if (entry.Prev != prev) return Broken(n, prev, "a line missing or moved before it");
            if (entry.Seq != seq + 1) return Broken(n, prev, $"sequence {entry.Seq} where {seq + 1} belongs");
            prev = stated;
            seq  = entry.Seq;
            if (!sawExpected && expectedHead!.Length >= 12 && stated.StartsWith(expectedHead, StringComparison.OrdinalIgnoreCase)) sawExpected = true;
        }
        if (!sawExpected)
            return new BotAuditCheck(false, n, prev, $"The log doesn't contain the line {Short(expectedHead!)} recorded earlier: it was cut short or rewritten.");
        return new BotAuditCheck(true, n, n == 0 ? null : prev, null);

        static BotAuditCheck Broken(int line, string prev, string what) =>
            new(false, line - 1, prev == Genesis ? null : prev, $"Line {line} is {what}: the log was edited there.");
    }

    /// <summary>The last line's sequence number and hash, without checking the chain.</summary>
    public static (long Seq, string Hash) Head(BotStore store) => Tail(PathFor(store));

    public static string Short(string hash) => hash.Length > 12 ? hash[..12] : hash;

    private static (long Seq, string Hash) Tail(string path)
    {
        if (!File.Exists(path)) return (0, Genesis);
        string? last = null;
        foreach (var line in File.ReadLines(path)) if (line.Length > 0) last = line;
        if (last is null) return (0, Genesis);
        try
        {
            var e = JsonSerializer.Deserialize<BotAuditEntry>(last, BotStore.Json);
            return e is null ? (0, Genesis) : (e.Seq, e.Hash);
        }
        catch (JsonException)
        {
            // A torn last line: chain on from what's there, and let Verify report it.
            return (0, HashOf(last));
        }
    }

    // The hash covers the line as written, without its own hash field (which the serializer writes empty and last).
    private static string StripHash(string body)
    {
        var at = body.LastIndexOf(",\"hash\":\"\"", StringComparison.Ordinal);
        return at < 0 ? body : body[..at] + "}";
    }

    private static string HashOf(string body) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
}
