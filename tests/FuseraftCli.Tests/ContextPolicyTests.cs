using fuseraft.Infrastructure.Context;

namespace FuseraftCli.Tests;

public sealed class ContextPolicyTests
{
    [Theory]
    [InlineData(0, 40_000)]          // unknown window: the old default
    [InlineData(200_000, 40_000)]    // a large window: capped at the old default
    [InlineData(32_000, 10_240)]     // 8% of 128K chars
    [InlineData(8_000, 4_000)]       // a small local model: the floor
    [InlineData(2_000, 2_000)]       // tiny: never more than a quarter of the window
    public void OffloadThreshold_ScalesWithTheWindow(int windowTokens, int expected) =>
        Assert.Equal(expected, new ContextPolicy().OffloadThresholdChars(windowTokens));

    [Fact]
    public void Fixed_KeepsTheOldLimits()
    {
        var policy = new ContextPolicy { Mode = ContextPolicyMode.Fixed };
        Assert.Equal(40_000, policy.OffloadThresholdChars(8_000));
        Assert.Equal(0.6, policy.LowWaterRatio);
        Assert.Empty(policy.Adapt(new ContextEfficiency { Refetches = 5, RefetchTokens = 10_000 }, new ContextEfficiency()));
        Assert.False(policy.TrimWhileCold(95, 100, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Adapt_Refetches_KeepMoreAfterATrim()
    {
        var policy = new ContextPolicy();
        var change = Assert.Single(policy.Adapt(new ContextEfficiency { Refetches = 1, RefetchTokens = 1_000 }, new ContextEfficiency()));
        Assert.Equal("low_water_ratio", change.Setting);
        Assert.Equal(0.65, policy.LowWaterRatio);
        Assert.Contains("re-fetch", change.Reason);
    }

    [Fact]
    public void Adapt_UnreferencedResends_CutDeeper()
    {
        var policy = new ContextPolicy();
        var figures = new ContextEfficiency { Evictions = 2, ResentTokens = 10_000, UnreferencedResentTokens = 8_000 };
        policy.Adapt(figures, figures);
        Assert.Equal(0.55, policy.LowWaterRatio);
    }

    [Fact]
    public void Adapt_UnreferencedResendsWithoutTrims_ChangeNothing()
    {
        // With nothing trimmed, the trim depth isn't what's costing tokens.
        var policy = new ContextPolicy();
        Assert.Empty(policy.Adapt(new ContextEfficiency { ResentTokens = 10_000, UnreferencedResentTokens = 8_000 }, new ContextEfficiency()));
    }

    [Fact]
    public void Adapt_LowWater_StaysInBounds()
    {
        var policy = new ContextPolicy();
        for (var i = 0; i < 20; i++)
            policy.Adapt(new ContextEfficiency { Refetches = 1, RefetchTokens = 1_000 }, new ContextEfficiency());
        Assert.Equal(0.8, policy.LowWaterRatio);
        Assert.Empty(policy.Adapt(new ContextEfficiency { Refetches = 1, RefetchTokens = 1_000 }, new ContextEfficiency()));
    }

    [Fact]
    public void Adapt_OffloadsReadBack_RaiseTheThreshold()
    {
        var policy = new ContextPolicy();
        var session = new ContextEfficiency { Offloads = 1, OffloadedTokens = 10_000, Retrievals = 3, RetrievalTokens = 8_000 };
        policy.Adapt(new ContextEfficiency { Retrievals = 3, RetrievalTokens = 8_000 }, session);
        Assert.Equal(1.25, policy.OffloadScale);
        Assert.Equal(50_000, policy.OffloadThresholdChars(0));
    }

    [Fact]
    public void Adapt_OffloadsNeverReadBack_LowerTheThreshold()
    {
        var policy = new ContextPolicy();
        var turn = new ContextEfficiency { Offloads = 2, OffloadedTokens = 30_000 };
        policy.Adapt(turn, turn);
        Assert.Equal(0.9, policy.OffloadScale);
        Assert.Equal(36_000, policy.OffloadThresholdChars(0));
    }

    [Fact]
    public void Adapt_ReadBackInALaterTurn_CountsTheSessionsOffloads()
    {
        var policy = new ContextPolicy();
        var session = new ContextEfficiency { Offloads = 1, OffloadedTokens = 4_000, Retrievals = 1, RetrievalTokens = 3_000 };
        policy.Adapt(new ContextEfficiency { Retrievals = 1, RetrievalTokens = 3_000 }, session);
        Assert.Equal(1.25, policy.OffloadScale);
    }

    [Fact]
    public void Reset_RestoresTheStartingLimits()
    {
        var policy = new ContextPolicy();
        policy.Adapt(new ContextEfficiency { Refetches = 1, RefetchTokens = 1_000 }, new ContextEfficiency());
        policy.Reset();
        Assert.Equal(0.6, policy.LowWaterRatio);
    }

    [Theory]
    [InlineData(90, 100, 6, true)]    // cold and near the budget: trim now
    [InlineData(80, 100, 6, false)]   // cold but well under: no
    [InlineData(90, 100, 4, false)]   // still warm: no
    public void TrimWhileCold(int chars, int budget, int idleMinutes, bool expected) =>
        Assert.Equal(expected, new ContextPolicy().TrimWhileCold(chars, budget, TimeSpan.FromMinutes(idleMinutes)));

    [Fact]
    public void TrimWhileCold_FirstRequest_IsNever() =>
        Assert.False(new ContextPolicy().TrimWhileCold(99, 100, idle: null));

    [Theory]
    [InlineData(0.70, 0.75, 6, true)]    // within the margin, cache cold: compact now
    [InlineData(0.60, 0.75, 6, false)]   // too far below the threshold
    [InlineData(0.70, 0.75, 2, false)]   // cache still warm
    public void CompactWhileCold(double used, double threshold, int idleMinutes, bool expected) =>
        Assert.Equal(expected, new ContextPolicy().CompactWhileCold(used, threshold, TimeSpan.FromMinutes(idleMinutes)));

    [Fact]
    public void CompactWhileCold_Fixed_IsNever() =>
        Assert.False(new ContextPolicy { Mode = ContextPolicyMode.Fixed }.CompactWhileCold(0.74, 0.75, TimeSpan.FromHours(1)));

    [Fact]
    public void Adapt_StandingUnreferencedFigure_IsWeighedAgainstTheSession()
    {
        // Early in the chat 3K tokens went unreferenced; most of the chat's resends since were used.
        var policy = new ContextPolicy();
        var session = new ContextEfficiency { ResentTokens = 40_000, UnreferencedResentTokens = 3_000 };
        var turn = new ContextEfficiency { Evictions = 1, ResentTokens = 2_500, UnreferencedResentTokens = 3_000 };
        for (var i = 0; i < 3; i++) policy.Adapt(turn, session);
        Assert.Equal(0.6, policy.LowWaterRatio);
    }
}
