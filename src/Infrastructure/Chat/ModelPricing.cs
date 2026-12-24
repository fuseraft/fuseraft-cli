using System.Text.RegularExpressions;
using fuseraft.Core.Models.Config;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Chat;

/// <summary>
/// What a model call cost, from the prices in <c>prices</c> in settings, else a built-in table of Claude's list prices.
/// A model with no price has no cost: nothing is guessed.
/// </summary>
public static partial class ModelPricing
{
    // Claude API list prices, USD per million tokens (platform.claude.com/docs/en/about-claude/pricing, 2026-12-23).
    // Cache writes are the 5-minute kind, the one fuseraft asks for.
    private static readonly Dictionary<string, ModelPrice> BuiltIn = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-fable-5-2"]   = P(8, 40, 0.20m),
        ["claude-mythos-5-2"]  = P(8, 40, 0.20m),
        ["claude-fable-5-1"]   = P(10, 50, 0.25m),
        ["claude-mythos-5-1"]  = P(10, 50, 0.25m),
        ["claude-fable-5"]     = P(10, 50, 1),
        ["claude-mythos-5"]    = P(10, 50, 1),
        ["claude-opus-5-6"]    = P(4, 20, 0.20m),
        ["claude-opus-5-5"]    = P(4, 20, 0.20m),
        ["claude-opus-5"]      = P(5, 25, 0.50m),
        ["claude-opus-4-8"]    = P(5, 25, 0.50m),
        ["claude-opus-4-7"]    = P(5, 25, 0.50m),
        ["claude-opus-4-6"]    = P(5, 25, 0.50m),
        ["claude-opus-4-5"]    = P(5, 25, 0.50m),
        ["claude-opus-4-1"]    = P(15, 75, 1.50m),
        ["claude-opus-4"]      = P(15, 75, 1.50m),
        ["claude-sonnet-5-6"]  = P(2, 10, 0.10m),
        ["claude-sonnet-5-5"]  = P(2, 10, 0.10m),
        ["claude-sonnet-5"]    = P(2, 10, 0.20m),
        ["claude-sonnet-4-6"]  = P(3, 15, 0.30m),
        ["claude-sonnet-4-5"]  = P(3, 15, 0.30m),
        ["claude-sonnet-4"]    = P(3, 15, 0.30m),
        ["claude-haiku-5-5"]   = P(0.10m, 0.50m, 0.01m),
        ["claude-haiku-4-5"]   = P(1, 5, 0.10m),
    };

    // Claude Haiku 5.5 charges more for a request whose prompt is over 100,000 tokens.
    private const string HaikuTiered = "claude-haiku-5-5";
    private static readonly ModelPrice HaikuLong = P(0.50m, 2.50m, 0.05m);
    private const long HaikuTierTokens = 100_000;

    private static ModelPrice P(decimal input, decimal output, decimal cacheRead) =>
        new() { Input = input, Output = output, CacheRead = cacheRead, CacheWrite = input * 1.25m };

    /// <summary>The prices for <paramref name="modelId"/>: yours first (exact, then the longest prefix), then the built-in ones; null when unknown.</summary>
    public static ModelPrice? Find(string? modelId, IReadOnlyDictionary<string, ModelPrice>? configured)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        if (configured is { Count: > 0 })
        {
            if (configured.TryGetValue(modelId, out var exact)) return exact;
            var prefix = configured.Where(kv => modelId.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(kv => kv.Key.Length).Select(kv => kv.Value).FirstOrDefault();
            if (prefix is not null) return prefix;
        }
        return BuiltIn.TryGetValue(Canonical(modelId), out var known) ? known : null;
    }

    // "anthropic/claude-opus-4-5-20251101", "us.anthropic.claude-sonnet-4-6-v1:0", "claude-opus-5-5[1m]" → the bare id.
    internal static string Canonical(string modelId)
    {
        var id = modelId.Trim().ToLowerInvariant();
        var at = id.LastIndexOf("claude-", StringComparison.Ordinal);
        if (at > 0) id = id[at..];
        id = Suffix().Replace(id, "");
        return id;
    }

    [GeneratedRegex(@"(\[[^\]]*\]|@.*|-v\d+(:\d+)?|-\d{8}|-latest)+$")]
    private static partial Regex Suffix();

    /// <summary>The dollar cost of one model call's usage, or null when the model has no price.</summary>
    public static decimal? Cost(string? modelId, UsageDetails? usage, IReadOnlyDictionary<string, ModelPrice>? configured)
    {
        if (usage is null || Find(modelId, configured) is not { } price) return null;
        var cacheRead  = usage.CacheReadTokens();
        var cacheWrite = usage.CacheWriteTokens();
        var uncached   = Math.Max(0, usage.UncachedInputTokens() - cacheWrite);
        if (price == BuiltIn[HaikuTiered] && usage.PromptTokens() > HaikuTierTokens) price = HaikuLong;
        return Cost(price, uncached, cacheRead, cacheWrite, usage.OutputTokenCount ?? 0);
    }

    /// <summary>The dollar cost of these token counts at <paramref name="price"/>.</summary>
    public static decimal Cost(ModelPrice price, long uncachedInput, long cacheRead, long cacheWrite, long output) =>
        (uncachedInput * price.Input
         + cacheRead   * (price.CacheRead  ?? price.Input / 10)
         + cacheWrite  * (price.CacheWrite ?? price.Input * 1.25m)
         + output      * price.Output) / 1_000_000m;

    /// <summary>"$0.0042", "$0.13", "$12.40": more digits for small amounts, so a cheap session doesn't read as free.</summary>
    public static string Format(decimal dollars) =>
        dollars switch
        {
            0 => "$0.00",
            < 0.01m => "$" + dollars.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture),
            < 1m => "$" + dollars.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
            _ => "$" + dollars.ToString("#,0.00", System.Globalization.CultureInfo.InvariantCulture),
        };
}
