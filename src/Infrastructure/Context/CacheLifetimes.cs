using System.Text.Json;
using System.Text.Json.Serialization;

namespace fuseraft.Infrastructure.Context;

/// <summary>What one model's prompt cache has been seen to do after an idle pause.</summary>
public sealed record CacheLifetime
{
    /// <summary>A pause after which requests on an unchanged prefix were served from the cache at least twice.</summary>
    public TimeSpan? WarmAfter { get; init; }
    /// <summary>A pause (of a minute or more) after which requests on an unchanged prefix missed the cache entirely at least twice.</summary>
    public TimeSpan? ColdAfter { get; init; }

    /// <summary>How long the cache is taken to stay warm: the default, raised by repeated warm evidence past it, lowered by repeated cold evidence below it.</summary>
    public TimeSpan Ttl =>
        WarmAfter is { } warm && warm > ContextPolicy.DefaultCacheTtl ? warm
        : ColdAfter is { } cold && cold < ContextPolicy.DefaultCacheTtl && cold > (WarmAfter ?? TimeSpan.Zero) ? cold
        : ContextPolicy.DefaultCacheTtl;

    /// <summary>Whether <see cref="Ttl"/> comes from what was seen rather than the default.</summary>
    public bool Learned => Ttl != ContextPolicy.DefaultCacheTtl;
}

/// <summary>Each model's learned prompt-cache lifetime, kept across chats in a small JSON file (or in memory when it has no path).</summary>
public sealed class CacheLifetimes(string? path = null)
{
    /// <summary>A pause shorter than this says nothing about the cache's lifetime.</summary>
    public static readonly TimeSpan MinColdEvidence = TimeSpan.FromMinutes(1);

    /// <summary>A prompt smaller than this may be under the provider's cacheable minimum, so its misses say nothing.</summary>
    public const long MinPromptTokens = 4_096;

    /// <summary>The most recent observations kept per model.</summary>
    public const int MaxObservations = 16;

    /// <summary>The file the CLI keeps learned lifetimes in.</summary>
    public static string DefaultPath => Path.Combine(fuseraft.Core.FuseraftPaths.GlobalStateRoot, "cache-lifetimes.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly Lock _lock = new();
    private Dictionary<string, Stored>? _models;

    private sealed record Seen(
        [property: JsonPropertyName("pauseSeconds")] double PauseSeconds,
        [property: JsonPropertyName("warm")] bool Warm);

    private sealed record Stored(
        [property: JsonPropertyName("caches")] bool Caches,
        [property: JsonPropertyName("seen")] List<Seen> Observations);

    /// <summary>The learned lifetime for <paramref name="model"/>; the defaults when nothing is known.</summary>
    public CacheLifetime For(string? model)
    {
        if (string.IsNullOrEmpty(model)) return new CacheLifetime();
        lock (_lock)
            return Load(fresh: false).TryGetValue(model, out var s) ? Convert(s) : new CacheLifetime();
    }

    /// <summary>The cache TTL to plan around for <paramref name="model"/>.</summary>
    public TimeSpan TtlFor(string? model) => For(model).Ttl;

    /// <summary>Records whether a request on an unchanged prefix, <paramref name="pause"/> after the last, hit the cache; true when the TTL changed.</summary>
    public bool Observe(string? model, TimeSpan pause, bool warm)
    {
        if (string.IsNullOrEmpty(model) || pause < TimeSpan.Zero) return false;
        lock (_lock)
        {
            // Re-read so another REPL's learning since this one loaded isn't written over.
            var models = Load(fresh: true);
            var s = models.GetValueOrDefault(model) ?? new Stored(false, []);
            // A provider that never reports cached tokens would otherwise look like one whose cache is always cold.
            if (!warm && (!s.Caches || pause < MinColdEvidence)) return false;

            var seconds = Math.Round(pause.TotalSeconds);
            var next = new Stored(s.Caches || warm, [.. s.Observations.TakeLast(MaxObservations - 1), new Seen(seconds, warm)]);
            var before = Convert(s).Ttl;
            models[model] = next;
            Save(models);
            return Convert(next).Ttl != before;
        }
    }

    // Newer evidence wins: a miss rules out earlier hits at that pause or longer, and a hit earlier misses at that pause or shorter.
    // Each side then needs two sightings, so one odd hit or miss doesn't move the TTL for every later chat.
    private static CacheLifetime Convert(Stored s)
    {
        var kept = new List<Seen>();
        foreach (var o in s.Observations)
        {
            kept.RemoveAll(k => o.Warm ? !k.Warm && k.PauseSeconds <= o.PauseSeconds : k.Warm && k.PauseSeconds >= o.PauseSeconds);
            kept.Add(o);
        }
        var warm = kept.Where(k => k.Warm).Select(k => k.PauseSeconds).OrderByDescending(x => x).Skip(1).Cast<double?>().FirstOrDefault();
        var cold = kept.Where(k => !k.Warm).Select(k => k.PauseSeconds).OrderBy(x => x).Skip(1).Cast<double?>().FirstOrDefault();
        return new CacheLifetime
        {
            WarmAfter = warm is { } w ? TimeSpan.FromSeconds(w) : null,
            ColdAfter = cold is { } c ? TimeSpan.FromSeconds(c) : null,
        };
    }

    private Dictionary<string, Stored> Load(bool fresh)
    {
        if (_models is not null && !(fresh && path is not null)) return _models;
        var models = new Dictionary<string, Stored>(StringComparer.Ordinal);
        if (path is not null && File.Exists(path))
        {
            try
            {
                if (JsonSerializer.Deserialize<Dictionary<string, Stored>>(File.ReadAllText(path), Json) is { } read)
                    foreach (var (k, v) in read)
                        if (v?.Observations is not null) models[k] = v;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // A damaged file is relearned rather than stopping the chat.
                if (_models is not null) return _models;
            }
        }
        return _models = models;
    }

    private void Save(Dictionary<string, Stored> models)
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(models, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Learning is a refinement; a read-only home keeps it for this process only.
        }
    }
}
