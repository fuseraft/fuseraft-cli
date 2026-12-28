using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Chat;

/// <summary>
/// Reads the normalized cache-token counts that <see cref="CacheUsageBackfillChatClient"/>
/// (OpenAI-compatible providers) and <see cref="AnthropicPromptCachingChatClient"/> (native
/// Anthropic) both write into <see cref="UsageDetails.AdditionalCounts"/>, so REPL/orchestrator
/// usage tracking reads one shape regardless of which provider produced the response.
/// </summary>
internal static class UsageDetailsCacheExtensions
{
    /// <summary>Prompt tokens served from cache — the realized discount. Reported by every
    /// provider fuseraft talks to that supports caching at all (Anthropic, and automatically by
    /// OpenAI-compatible providers like xAI, OpenAI, DeepSeek).</summary>
    public static long CacheReadTokens(this UsageDetails? details) =>
        details?.AdditionalCounts?.TryGetValue(CacheUsageBackfillChatClient.CacheReadInputTokensKey, out var v) == true
            ? v : 0;

    /// <summary>Prompt tokens newly written to cache this call — a one-time, higher-priced cost.
    /// Anthropic-only; OpenAI-compatible providers cache automatically with no separate write
    /// price to report.</summary>
    public static long CacheCreationTokens(this UsageDetails? details) =>
        details?.AdditionalCounts?.TryGetValue(CacheCreationInputTokensKey, out var v) == true
            ? v : 0;

    /// <summary>Prompt tokens written to cache this call, as Anthropic or a gateway in front of it reports them.</summary>
    public static long CacheWriteTokens(this UsageDetails? details) =>
        details.CacheCreationTokens() is > 0 and var anthropic ? anthropic
        : details?.AdditionalCounts?.TryGetValue(CacheUsageBackfillChatClient.CacheWriteInputTokensKey, out var v) == true ? v : 0;

    private const string CacheCreationInputTokensKey = "CacheCreationInputTokens";

    /// <summary>
    /// <see cref="UsageDetails.AdditionalCounts"/> key for what the usage cost, in millionths of a dollar: a model call's
    /// list price (<see cref="PricedChatClient"/>) or what an outside agent reported. Counts add up across a turn's calls.
    /// </summary>
    internal const string CostMicroUsdKey = "CostMicroUsd";

    /// <summary>Set (to 1) when the cost is what the agent itself reported rather than a list price fuseraft worked out.</summary>
    internal const string CostReportedKey = "CostReportedByAgent";

    /// <summary>What the usage cost in dollars, or null when nothing priced it.</summary>
    public static decimal? CostUsd(this UsageDetails? details) =>
        details?.AdditionalCounts?.TryGetValue(CostMicroUsdKey, out var v) == true ? v / 1_000_000m : null;

    /// <summary>Whether <see cref="CostUsd"/> is the agent's own figure rather than a list price.</summary>
    public static bool CostReported(this UsageDetails? details) =>
        details?.AdditionalCounts?.TryGetValue(CostReportedKey, out var v) == true && v > 0;

    /// <summary>Records <paramref name="dollars"/> as the usage's cost, unless it already has one.</summary>
    public static void SetCost(this UsageDetails details, decimal dollars, bool reported)
    {
        var counts = details.AdditionalCounts ??= new();
        if (counts.ContainsKey(CostMicroUsdKey)) return;
        counts[CostMicroUsdKey] = (long)Math.Round(dollars * 1_000_000m, MidpointRounding.AwayFromZero);
        if (reported) counts[CostReportedKey] = 1;
    }

    /// <summary>
    /// Prompt tokens this call paid full (or cache-write) price for — the input that was not
    /// served from cache. The two provider families disagree on what InputTokenCount means:
    /// OpenAI-compatible providers report the whole prompt, cached part included, while
    /// Anthropic.SDK maps Anthropic's <c>input_tokens</c>, which already excludes cache reads
    /// and cache writes. Anthropic.SDK always sets the cache-creation key (0 or not) and the
    /// OpenAI backfill never does, which tells the two apart.
    /// </summary>
    public static long UncachedInputTokens(this UsageDetails? details)
    {
        var input = details?.InputTokenCount ?? 0;
        if (details?.AdditionalCounts?.ContainsKey(CacheCreationInputTokensKey) == true)
            return input + details.CacheCreationTokens();
        return Math.Max(0, input - details.CacheReadTokens());
    }

    /// <summary>The whole prompt the call sent, cached part included, for either provider family (see <see cref="UncachedInputTokens"/>).</summary>
    public static long PromptTokens(this UsageDetails? details)
    {
        var input = details?.InputTokenCount ?? 0;
        if (details?.AdditionalCounts?.ContainsKey(CacheCreationInputTokensKey) == true)
            return input + details.CacheCreationTokens() + details.CacheReadTokens();
        return input;
    }
}
