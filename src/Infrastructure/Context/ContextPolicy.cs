namespace fuseraft.Infrastructure.Context;

/// <summary>How a session's context limits are chosen.</summary>
public enum ContextPolicyMode
{
    /// <summary>Limits scale with the model's window and follow the session's <see cref="ContextMeter"/>.</summary>
    Adaptive,
    /// <summary>The fixed limits fuseraft used before adaptive context management, whatever the model or task.</summary>
    Fixed,
}

/// <summary>A change <see cref="ContextPolicy.Adapt"/> made, and why.</summary>
public sealed record ContextPolicyChange(string Setting, double From, double To, string Reason);

/// <summary>The "how much" of context management: offload threshold, trim depth, cold-cache timing; adaptive or fixed.</summary>
public sealed class ContextPolicy
{
    /// <summary>The fixed-mode offload threshold, and the cap of the window-scaled one.</summary>
    public const int DefaultOffloadThresholdChars = 40_000;
    /// <summary>No result smaller than this is offloaded: below it the note and a read back cost about as much as the result.</summary>
    public const int MinOffloadThresholdChars = 4_000;
    /// <summary>The share of the window, in chars, one result may take before it goes to disk.</summary>
    public const double OffloadWindowShare = 0.08;
    /// <summary>The fixed-mode share of the budget a trim cuts down to.</summary>
    public const double DefaultLowWaterRatio = 0.6;
    internal const double MinLowWaterRatio = 0.45, MaxLowWaterRatio = 0.8, LowWaterStep = 0.05;
    internal const double MinOffloadScale = 0.5, MaxOffloadScale = 2.0;
    /// <summary>How long a provider keeps a prompt cache warm with no requests, when nothing better is known.</summary>
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(5);
    /// <summary>Past this share of the budget, a request sent after the cache went cold is trimmed then rather than later.</summary>
    public const double ColdTrimRatio = 0.85;

    // A turn's evidence counts only when it moved this many tokens, so a few small reads don't swing the limits.
    private const long MinEvidenceTokens = 2_000;

    private readonly Lock _lock = new();
    private double _lowWater = DefaultLowWaterRatio;
    private double _offloadScale = 1.0;

    public ContextPolicyMode Mode { get; set; } = ContextPolicyMode.Adaptive;

    /// <summary>The share of the budget a trim cuts down to; the rest is the band requests grow into before the next one.</summary>
    public double LowWaterRatio
    {
        get { lock (_lock) return Mode == ContextPolicyMode.Fixed ? DefaultLowWaterRatio : _lowWater; }
    }

    /// <summary>The multiplier <see cref="Adapt"/> has put on the offload threshold.</summary>
    public double OffloadScale
    {
        get { lock (_lock) return Mode == ContextPolicyMode.Fixed ? 1.0 : _offloadScale; }
    }

    /// <summary>Results longer than this many chars go to disk, for a model with a window of <paramref name="windowTokens"/> (0: unknown).</summary>
    public int OffloadThresholdChars(int windowTokens)
    {
        if (Mode == ContextPolicyMode.Fixed) return DefaultOffloadThresholdChars;

        var windowChars = windowTokens > 0 ? (long)windowTokens * fuseraft.Core.TokenEstimator.CharsPerToken : 0;
        var baseChars = windowChars > 0
            ? Math.Min(DefaultOffloadThresholdChars, windowChars * OffloadWindowShare)
            : DefaultOffloadThresholdChars;
        var scaled = baseChars * OffloadScale;
        // However the meter pushes it, one result never takes more than a quarter of a known window.
        var ceiling = windowChars > 0 ? Math.Min(DefaultOffloadThresholdChars * MaxOffloadScale, windowChars / 4.0)
                                      : DefaultOffloadThresholdChars * MaxOffloadScale;
        return (int)Math.Clamp(scaled, Math.Min(MinOffloadThresholdChars, ceiling), ceiling);
    }

    /// <summary>Whether a request of <paramref name="chars"/> against <paramref name="budgetChars"/> should be trimmed now, the cache having been idle for <paramref name="idle"/>.</summary>
    public bool TrimWhileCold(int chars, int budgetChars, TimeSpan? idle, TimeSpan? cacheTtl = null) =>
        Mode == ContextPolicyMode.Adaptive
        && budgetChars > 0
        && idle is { } i && i >= (cacheTtl ?? DefaultCacheTtl)
        && chars > budgetChars * ColdTrimRatio;

    /// <summary>How far below its compaction threshold a chat may be and still be compacted while the cache is cold.</summary>
    public const double ColdCompactMargin = 0.10;

    /// <summary>Whether a chat this full should compact now: its cache is cold, so the miss compaction causes is already paid.</summary>
    public bool CompactWhileCold(double usedShare, double threshold, TimeSpan? idle, TimeSpan? cacheTtl = null) =>
        Mode == ContextPolicyMode.Adaptive
        && idle is { } i && i >= (cacheTtl ?? DefaultCacheTtl)
        && usedShare >= threshold - ColdCompactMargin;

    /// <summary>Moves the trim depth and offload threshold one bounded step by the meter's figures; returns what changed.</summary>
    public IReadOnlyList<ContextPolicyChange> Adapt(ContextEfficiency turn, ContextEfficiency session)
    {
        if (Mode == ContextPolicyMode.Fixed) return [];
        var changes = new List<ContextPolicyChange>();
        lock (_lock)
        {
            if (turn.Refetches > 0 && turn.RefetchTokens >= MinEvidenceTokens / 4)
                Step(ref _lowWater, +LowWaterStep, MinLowWaterRatio, MaxLowWaterRatio, "low_water_ratio",
                    $"{turn.Refetches} re-fetch(es) of cut results (~{turn.RefetchTokens:N0} tokens)", changes);
            // UnreferencedResentTokens is a standing session figure (see ContextEfficiency.Since), so it's weighed against
            // the session's resends; the turn only has to have trimmed and resent enough to count.
            else if (turn.Evictions > 0 && turn.ResentTokens >= MinEvidenceTokens
                     && session.UnreferencedResentTokens * 2 > session.ResentTokens)
                Step(ref _lowWater, -LowWaterStep, MinLowWaterRatio, MaxLowWaterRatio, "low_water_ratio",
                    $"most resent tokens this chat (~{session.UnreferencedResentTokens:N0} of ~{session.ResentTokens:N0}) were for results never named again", changes);

            // A result is often offloaded in one turn and read back in a later one, so these weigh the session's totals,
            // and only a turn that offloaded or read something back moves them.
            if (turn.Retrievals > 0 && session.OffloadedTokens > 0 && session.RetrievalTokens * 2 > session.OffloadedTokens)
                Scale(1.25, $"~{session.RetrievalTokens:N0} of ~{session.OffloadedTokens:N0} offloaded tokens were read back", changes);
            else if (turn.Offloads > 0 && session.Retrievals == 0 && session.OffloadedTokens >= MinEvidenceTokens)
                Scale(0.9, $"{session.Offloads} offloaded result(s), none read back", changes);
        }
        return changes;
    }

    /// <summary>Back to the starting limits: a new chat.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _lowWater = DefaultLowWaterRatio;
            _offloadScale = 1.0;
        }
    }

    private static void Step(ref double value, double by, double min, double max, string name, string reason, List<ContextPolicyChange> changes)
    {
        var next = Math.Round(Math.Clamp(value + by, min, max), 2);
        if (next == value) return;
        changes.Add(new ContextPolicyChange(name, value, next, reason));
        value = next;
    }

    private void Scale(double by, string reason, List<ContextPolicyChange> changes)
    {
        var next = Math.Round(Math.Clamp(_offloadScale * by, MinOffloadScale, MaxOffloadScale), 3);
        if (next == _offloadScale) return;
        changes.Add(new ContextPolicyChange("offload_scale", _offloadScale, next, reason));
        _offloadScale = next;
    }
}
