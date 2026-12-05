using System.Text.Json;
using System.Text.RegularExpressions;
using fuseraft.Core;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Context;

/// <summary>How a tool result was cut from what the model sees.</summary>
public static class ContextCutKind
{
    /// <summary>Sent with its content replaced: elided, truncated, or a placeholder.</summary>
    public const string Shortened = "shortened";
    /// <summary>Still in the stored history but left out of the request.</summary>
    public const string Omitted = "omitted";
    /// <summary>Gone from the stored history: history trimming or compaction.</summary>
    public const string Dropped = "dropped";
}

/// <summary>A session's context bookkeeping: what keeping and cutting tool results cost. Tool-result token figures are estimates (4 chars a token); prompt and cache figures are the provider's.</summary>
public sealed record ContextEfficiency
{
    public int  Requests                 { get; init; }
    public long PromptTokens             { get; init; }
    public long CachedTokens             { get; init; }
    public long CacheWriteTokens         { get; init; }
    public int  Offloads                 { get; init; }
    public long OffloadedTokens          { get; init; }
    public int  Retrievals               { get; init; }
    public long RetrievalTokens          { get; init; }
    public int  Evictions                { get; init; }
    public long EvictedTokens            { get; init; }
    public int  Refetches                { get; init; }
    public long RefetchTokens            { get; init; }
    public long ResentTokens             { get; init; }
    public long UnreferencedResentTokens { get; init; }
    public IReadOnlyDictionary<string, int> EvictionsByKind { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, int> PrefixBreaks    { get; init; } = new Dictionary<string, int>();

    /// <summary>Share of prompt tokens the provider served from its cache, or null before any usage was reported.</summary>
    public double? CacheHitRate => PromptTokens > 0 ? (double)CachedTokens / PromptTokens : null;

    /// <summary>What changed since <paramref name="earlier"/>. <see cref="UnreferencedResentTokens"/> is a standing figure and stays as is.</summary>
    public ContextEfficiency Since(ContextEfficiency earlier) => this with
    {
        Requests         = Requests - earlier.Requests,
        PromptTokens     = PromptTokens - earlier.PromptTokens,
        CachedTokens     = CachedTokens - earlier.CachedTokens,
        CacheWriteTokens = CacheWriteTokens - earlier.CacheWriteTokens,
        Offloads         = Offloads - earlier.Offloads,
        OffloadedTokens  = OffloadedTokens - earlier.OffloadedTokens,
        Retrievals       = Retrievals - earlier.Retrievals,
        RetrievalTokens  = RetrievalTokens - earlier.RetrievalTokens,
        Evictions        = Evictions - earlier.Evictions,
        EvictedTokens    = EvictedTokens - earlier.EvictedTokens,
        Refetches        = Refetches - earlier.Refetches,
        RefetchTokens    = RefetchTokens - earlier.RefetchTokens,
        ResentTokens     = ResentTokens - earlier.ResentTokens,
        EvictionsByKind  = Subtract(EvictionsByKind, earlier.EvictionsByKind),
        PrefixBreaks     = Subtract(PrefixBreaks, earlier.PrefixBreaks),
    };

    /// <summary>The event-log form: snake_case fields, token figures rounded to whole tokens.</summary>
    public object ToPayload() => new
    {
        requests                   = Requests,
        prompt_tokens              = PromptTokens,
        cached_tokens              = CachedTokens,
        cache_write_tokens         = CacheWriteTokens,
        cache_hit_rate             = CacheHitRate is { } r ? Math.Round(r, 4) : (double?)null,
        offloads                   = Offloads,
        offloaded_tokens           = OffloadedTokens,
        retrievals                 = Retrievals,
        retrieval_tokens           = RetrievalTokens,
        evictions                  = Evictions,
        evicted_tokens             = EvictedTokens,
        evictions_by_kind          = EvictionsByKind,
        refetches                  = Refetches,
        refetch_tokens             = RefetchTokens,
        resent_tokens              = ResentTokens,
        unreferenced_resent_tokens = UnreferencedResentTokens,
        prefix_breaks              = PrefixBreaks,
    };

    private static Dictionary<string, int> Subtract(IReadOnlyDictionary<string, int> a, IReadOnlyDictionary<string, int> b) =>
        a.Select(kv => (kv.Key, Value: kv.Value - b.GetValueOrDefault(kv.Key)))
         .Where(x => x.Value != 0)
         .ToDictionary(x => x.Key, x => x.Value);
}

/// <summary>Measures what cutting (re-fetches) and keeping (resends) context cost a session; it only observes requests.</summary>
public sealed partial class ContextMeter(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private DateTimeOffset? _lastRequestAt;

    /// <summary>How long since the session last sent a request, or null before the first: past the provider's cache TTL, its cache is cold.</summary>
    public TimeSpan? Idle
    {
        get { lock (_lock) return _lastRequestAt is { } at ? _time.GetUtcNow() - at : null; }
    }

    /// <summary>Where cache hits and misses after a pause are recorded, to learn each model's cache lifetime.</summary>
    public CacheLifetimes? Lifetimes { get; set; }

    internal const int MaxEntriesPerConversation = 2048;
    internal const int MaxConversations = 64;
    private const int MinStemAnchorChars = 6;

    private sealed class Entry
    {
        public required string   CallId;
        public required string   Key;
        public required int      Hash;
        public required int      Chars;
        public required string[] Anchors;
        public long   Seq;
        public int    Sends;
        public long   ResentChars;
        public string? CutKind;
        public bool   Referenced;
        public bool   OutOfLastRequest;
    }

    private sealed class Conversation
    {
        public readonly Dictionary<string, Entry> Results = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Entry> CutByContent = new(StringComparer.Ordinal);
        public readonly Dictionary<string, FunctionCallContent> Calls = new(StringComparer.Ordinal);
        public readonly HashSet<string> Retrievals = new(StringComparer.Ordinal);
        public readonly HashSet<int> SeenTexts = [];
        public readonly HashSet<string> Forgotten = new(StringComparer.Ordinal);
        public HashSet<string> LastStoredResults = new(StringComparer.Ordinal);
        public long Seq;
        public long Stamp;
        public DateTimeOffset? LastSentAt;
        public TimeSpan? PendingPause;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Conversation> _conversations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _artifactFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _evictionsByKind = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _prefixBreaks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _refetchedPaths = new(StringComparer.Ordinal);
    private long _clock;
    private ContextEfficiency _turnMark = new();

    private int  _requests, _offloads, _retrievals, _evictions, _refetches;
    private long _promptTokens, _cachedTokens, _cacheWriteTokens;
    private long _offloadedChars, _retrievalChars, _evictedChars, _refetchChars, _resentChars;

    /// <summary>Records the history a request was built from: new tool results, re-fetches, retrievals, references, and results dropped from it.</summary>
    public void ObserveStored(string conversation, IReadOnlyList<ChatMessage> stored)
    {
        lock (_lock)
        {
            var conv = Get(conversation);
            var present = new HashSet<string>(StringComparer.Ordinal);

            foreach (var message in stored)
            {
                var textHash = 0;
                var isNewText = false;
                if (message.Role == ChatRole.Assistant && message.Text is { Length: > 0 } text)
                {
                    textHash = HashCode.Combine(text);
                    isNewText = conv.SeenTexts.Add(textHash);
                    if (isNewText) MarkReferenced(conv, text);
                }

                foreach (var content in message.Contents)
                {
                    switch (content)
                    {
                        case FunctionCallContent call when !conv.Calls.ContainsKey(call.CallId):
                            conv.Calls[call.CallId] = call;
                            var args = ArgsText(call);
                            MarkReferenced(conv, args);
                            MarkSameKeyReferenced(conv, KeyOf(call));
                            if (NamesArtifact(args)) conv.Retrievals.Add(call.CallId);
                            break;
                        case FunctionResultContent result:
                            present.Add(result.CallId);
                            var resultText = ToolResultText.ToStringOrDefault(result.Result);
                            if (conv.Results.TryGetValue(result.CallId, out var known))
                            {
                                if (known.CutKind is null && Hash(resultText) != known.Hash)
                                    Cut(conv, known, ContextCutKind.Shortened);
                            }
                            else if (!conv.Forgotten.Contains(result.CallId))
                            {
                                AddResult(conv, result.CallId, resultText);
                            }
                            break;
                    }
                }
            }

            foreach (var id in conv.LastStoredResults)
                if (!present.Contains(id) && conv.Results.TryGetValue(id, out var gone) && gone.CutKind is null)
                    Cut(conv, gone, ContextCutKind.Dropped);
            conv.LastStoredResults = present;
            Bound(conv);
        }
    }

    /// <summary>Records the request as sent: results resent whole, shortened, or left out; and what changed its cache prefix.</summary>
    public void ObserveSent(string conversation, IEnumerable<ChatMessage> sent, string? prefixChangeCause = null)
    {
        lock (_lock)
        {
            var conv = Get(conversation);
            var inRequest = new HashSet<string>(StringComparer.Ordinal);
            foreach (var result in sent.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
            {
                if (!conv.Results.TryGetValue(result.CallId, out var entry)) continue;
                inRequest.Add(result.CallId);
                entry.OutOfLastRequest = Hash(ToolResultText.ToStringOrDefault(result.Result)) != entry.Hash;
                if (entry.OutOfLastRequest)
                {
                    if (entry.CutKind is null) Cut(conv, entry, ContextCutKind.Shortened);
                    continue;
                }
                if (entry.Sends > 0)
                {
                    entry.ResentChars += entry.Chars;
                    _resentChars      += entry.Chars;
                }
                entry.Sends++;
            }

            foreach (var id in conv.LastStoredResults)
                if (!inRequest.Contains(id) && conv.Results.TryGetValue(id, out var left))
                {
                    left.OutOfLastRequest = true;
                    if (left.CutKind is null) Cut(conv, left, ContextCutKind.Omitted);
                }

            _requests++;
            var now = _time.GetUtcNow();
            _lastRequestAt = now;
            // Only a request whose prefix is the one already cached says anything about how long the cache lasts.
            conv.PendingPause = prefixChangeCause is null && conv.LastSentAt is { } last ? now - last : null;
            conv.LastSentAt = now;
            if (prefixChangeCause is not null)
                _prefixBreaks[prefixChangeCause] = _prefixBreaks.GetValueOrDefault(prefixChangeCause) + 1;
        }
    }

    /// <summary>Records the provider's usage for one request of <paramref name="conversation"/>, sent to <paramref name="model"/>.</summary>
    public void ObserveUsage(long promptTokens, long cachedTokens, long cacheWriteTokens, string? conversation = null, string? model = null)
    {
        TimeSpan? pause = null;
        lock (_lock)
        {
            _promptTokens     += Math.Max(0, promptTokens);
            _cachedTokens     += Math.Max(0, cachedTokens);
            _cacheWriteTokens += Math.Max(0, cacheWriteTokens);
            if (conversation is not null && _conversations.TryGetValue(conversation, out var conv))
            {
                pause = conv.PendingPause;
                conv.PendingPause = null;
            }
        }
        // A prompt under the provider's cacheable minimum, or a partial hit (tools or system prompt cached on their own), says nothing either way.
        if (pause is not { } p || promptTokens < CacheLifetimes.MinPromptTokens) return;
        if (cachedTokens * 2 >= promptTokens) Lifetimes?.Observe(model, p, warm: true);
        else if (cachedTokens <= 0) Lifetimes?.Observe(model, p, warm: false);
    }

    /// <summary>The session's totals so far.</summary>
    public ContextEfficiency Snapshot()
    {
        lock (_lock)
        {
            long unreferenced = 0;
            foreach (var conv in _conversations.Values)
                foreach (var entry in conv.Results.Values)
                    if (entry.Anchors.Length > 0 && !entry.Referenced)
                        unreferenced += entry.ResentChars;

            return new ContextEfficiency
            {
                Requests                 = _requests,
                PromptTokens             = _promptTokens,
                CachedTokens             = _cachedTokens,
                CacheWriteTokens         = _cacheWriteTokens,
                Offloads                 = _offloads,
                OffloadedTokens          = Tokens(_offloadedChars),
                Retrievals               = _retrievals,
                RetrievalTokens          = Tokens(_retrievalChars),
                Evictions                = _evictions,
                EvictedTokens            = Tokens(_evictedChars),
                Refetches                = _refetches,
                RefetchTokens            = Tokens(_refetchChars),
                ResentTokens             = Tokens(_resentChars),
                UnreferencedResentTokens = Tokens(unreferenced),
                EvictionsByKind          = new Dictionary<string, int>(_evictionsByKind),
                PrefixBreaks             = new Dictionary<string, int>(_prefixBreaks),
            };
        }
    }

    /// <summary>Call ids of results the last request of a main (not subagent) conversation left out or sent shortened.</summary>
    public IReadOnlySet<string> OutOfLastRequest()
    {
        lock (_lock)
            return _conversations.Where(kv => !kv.Key.Contains('/'))
                .SelectMany(kv => kv.Value.Results.Values)
                .Where(e => e.OutOfLastRequest)
                .Select(e => e.CallId)
                .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Paths whose results were cut and then fetched again unchanged, with how many times.</summary>
    public IReadOnlyDictionary<string, int> RefetchedPaths()
    {
        lock (_lock) return new Dictionary<string, int>(_refetchedPaths, StringComparer.Ordinal);
    }

    /// <summary>What changed since the last call (the turn that just ended), and the session's totals.</summary>
    public (ContextEfficiency Turn, ContextEfficiency Session) EndTurn()
    {
        var now = Snapshot();
        lock (_lock)
        {
            var turn = now.Since(_turnMark);
            _turnMark = now;
            return (turn, now);
        }
    }

    /// <summary>Forgets everything: a new chat.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _conversations.Clear();
            _artifactFiles.Clear();
            _evictionsByKind.Clear();
            _prefixBreaks.Clear();
            _refetchedPaths.Clear();
            _requests = _offloads = _retrievals = _evictions = _refetches = 0;
            _promptTokens = _cachedTokens = _cacheWriteTokens = 0;
            _offloadedChars = _retrievalChars = _evictedChars = _refetchChars = _resentChars = 0;
            _turnMark = new();
            _lastRequestAt = null;
        }
    }

    private void AddResult(Conversation conv, string callId, string text)
    {
        conv.Calls.TryGetValue(callId, out var call);
        var key = call is null ? $"?:{callId}" : KeyOf(call);

        if (OffloadNote().Match(text) is { Success: true } offload)
        {
            var original = int.TryParse(new string([.. offload.Groups["chars"].Value.Where(char.IsAsciiDigit)]), out var n) ? n : 0;
            _offloads++;
            _offloadedChars += Math.Max(0, original - text.Length);
            if (offload.Groups["path"].Success)
                _artifactFiles.Add(Path.GetFileName(offload.Groups["path"].Value.Trim()));
        }

        // A tool that capped its own output saved the rest (see ToolOutputSpill); reads of that file are read-backs too.
        if (SpillNote().Match(text) is { Success: true } spill)
            _artifactFiles.Add(Path.GetFileName(spill.Groups["path"].Value.Trim()));

        var hash = Hash(text);
        if (conv.CutByContent.TryGetValue(ContentKey(key, hash), out var lost) && lost.CallId != callId)
        {
            _refetches++;
            _refetchChars += text.Length;
            if (lost.Anchors.Length > 0)
                _refetchedPaths[lost.Anchors[0]] = _refetchedPaths.GetValueOrDefault(lost.Anchors[0]) + 1;
            conv.CutByContent.Remove(ContentKey(key, hash));
        }

        if (conv.Retrievals.Remove(callId))
        {
            _retrievals++;
            _retrievalChars += text.Length;
        }

        conv.Results[callId] = new Entry
        {
            CallId  = callId,
            Key     = key,
            Hash    = hash,
            Chars   = text.Length,
            Anchors = call is null ? [] : AnchorsOf(call),
            Seq     = ++conv.Seq,
        };
    }

    private void Cut(Conversation conv, Entry entry, string kind)
    {
        entry.CutKind = kind;
        _evictions++;
        _evictedChars += entry.Chars;
        _evictionsByKind[kind] = _evictionsByKind.GetValueOrDefault(kind) + 1;
        conv.CutByContent[ContentKey(entry.Key, entry.Hash)] = entry;
    }

    private static void MarkReferenced(Conversation conv, string text)
    {
        if (text.Length == 0) return;
        foreach (var entry in conv.Results.Values)
            if (!entry.Referenced && entry.Anchors.Any(a => text.Contains(a, StringComparison.Ordinal)))
                entry.Referenced = true;
    }

    private static void MarkSameKeyReferenced(Conversation conv, string key)
    {
        foreach (var entry in conv.Results.Values)
            if (entry.Key == key) entry.Referenced = true;
    }

    private bool NamesArtifact(string args) =>
        _artifactFiles.Count > 0 && _artifactFiles.Any(f => args.Contains(f, StringComparison.Ordinal));

    private Conversation Get(string name)
    {
        if (!_conversations.TryGetValue(name, out var conv))
        {
            conv = new Conversation();
            _conversations[name] = conv;
            if (_conversations.Count > MaxConversations)
                foreach (var stale in _conversations.OrderBy(kv => kv.Value.Stamp)
                             .Take(_conversations.Count - MaxConversations).Select(kv => kv.Key).ToList())
                    _conversations.Remove(stale);
        }
        conv.Stamp = ++_clock;
        return conv;
    }

    private static void Bound(Conversation conv)
    {
        if (conv.Results.Count <= MaxEntriesPerConversation) return;
        foreach (var old in conv.Results.Values.OrderBy(e => e.Seq)
                     .Take(conv.Results.Count - MaxEntriesPerConversation).ToList())
        {
            conv.Results.Remove(old.CallId);
            conv.Calls.Remove(old.CallId);
            conv.Forgotten.Add(old.CallId);
            if (conv.CutByContent.TryGetValue(ContentKey(old.Key, old.Hash), out var cut) && cut == old)
                conv.CutByContent.Remove(ContentKey(old.Key, old.Hash));
        }
        if (conv.SeenTexts.Count > MaxEntriesPerConversation * 4) conv.SeenTexts.Clear();
        if (conv.Forgotten.Count > MaxEntriesPerConversation * 8) conv.Forgotten.Clear();
    }

    // The same rate /context uses for its breakdown, so the two agree.
    private static long Tokens(long chars) => chars / TokenEstimator.CharsPerToken;

    private static string ContentKey(string key, int hash) => $"{hash:x8}|{key}";

    private static int Hash(string text) => HashCode.Combine(text.Length, string.GetHashCode(text, StringComparison.Ordinal));

    internal static string KeyOf(FunctionCallContent call) => $"{call.Name}:{ArgsText(call)}";

    private static string ArgsText(FunctionCallContent call)
    {
        if (call.Arguments is not { Count: > 0 } args) return string.Empty;
        return string.Join("\u001f", args.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}={(kv.Value is JsonElement json ? json.ToString() : kv.Value?.ToString())}"));
    }

    /// <summary>The path-like argument values of a call, and their file names: what a later call or reply would name if it used the result.</summary>
    internal static string[] AnchorsOf(FunctionCallContent call)
    {
        if (call.Arguments is not { Count: > 0 } args) return [];
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in args)
        {
            if (!IsPathKey(key)) continue;
            var text = (value is JsonElement json ? json.ToString() : value?.ToString())?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length < 3 || text.Contains('\n')) continue;
            anchors.Add(text);
            var name = Path.GetFileName(text.TrimEnd('/', '\\'));
            if (name.Length >= 4 && name.Contains('.')) anchors.Add(name);
            // Replies name a file's class or module far more often than the file itself.
            var stem = Path.GetFileNameWithoutExtension(name);
            if (stem.Length >= MinStemAnchorChars && stem != name) anchors.Add(stem);
        }
        return [.. anchors];
    }

    private static bool IsPathKey(string key) =>
        key.Contains("path", StringComparison.OrdinalIgnoreCase)
        || key.Contains("file", StringComparison.OrdinalIgnoreCase)
        || key.Equals("directory", StringComparison.OrdinalIgnoreCase)
        || key.Equals("dir", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"are saved at (?<path>.+?) —")]
    private static partial Regex SpillNote();

    [GeneratedRegex(@"^\[result offloaded — (?<chars>\d[\d,.\s]*) chars[^\]]*\](?:.*\nFull result: (?<path>[^\n]+))?", RegexOptions.Singleline)]
    private static partial Regex OffloadNote();
}
