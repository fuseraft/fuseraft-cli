namespace fuseraft.Core.Models.Context;

/// <summary>
/// Token consumption and cost for a single agent turn.
/// </summary>
public record TokenUsage(int InputTokens, int OutputTokens)
{
    public int TotalTokens => InputTokens + OutputTokens;

    /// <summary>The whole prompt the turn sent, cached part included; null when the provider didn't say how much was cached.</summary>
    public long? PromptTokens { get; init; }

    /// <summary>Prompt tokens the provider's cache served.</summary>
    public long? CacheReadTokens { get; init; }

    /// <summary>Prompt tokens newly written to the provider's cache.</summary>
    public long? CacheWriteTokens { get; init; }

    /// <summary>What the turn cost in dollars; null when its model has no price and its agent reported none.</summary>
    public decimal? CostUsd { get; init; }

    /// <summary>Whether <see cref="CostUsd"/> is what the agent itself reported (an outside agent) rather than a list price.</summary>
    public bool CostReported { get; init; }
}
