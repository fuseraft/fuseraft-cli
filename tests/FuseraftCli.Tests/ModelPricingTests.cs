using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Chat;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class ModelPricingTests
{
    [Theory]
    [InlineData("claude-opus-5-5", "claude-opus-5-5")]
    [InlineData("anthropic/claude-opus-4-5-20251101", "claude-opus-4-5")]
    [InlineData("us.anthropic.claude-sonnet-4-6-v1:0", "claude-sonnet-4-6")]
    [InlineData("claude-opus-5-5[1m]", "claude-opus-5-5")]
    [InlineData("claude-haiku-4-5@20251001", "claude-haiku-4-5")]
    public void Canonical_StripsProviderPrefixesAndVersionSuffixes(string id, string expected) =>
        Assert.Equal(expected, ModelPricing.Canonical(id));

    [Fact]
    public void UnknownModel_HasNoPrice()
    {
        Assert.Null(ModelPricing.Find("grok-4.7", null));
        Assert.Null(ModelPricing.Cost("grok-4.7", new UsageDetails { InputTokenCount = 10 }, null));
    }

    [Fact]
    public void ConfiguredPrices_WinByExactThenLongestPrefix()
    {
        var mine = new Dictionary<string, ModelPrice>
        {
            ["grok"] = new() { Input = 1, Output = 2 },
            ["grok-4"] = new() { Input = 3, Output = 4 },
            ["claude-opus-5-5"] = new() { Input = 100, Output = 100 },
        };
        Assert.Equal(3, ModelPricing.Find("grok-4.7", mine)!.Input);
        Assert.Equal(1, ModelPricing.Find("grok-code", mine)!.Input);
        Assert.Equal(100, ModelPricing.Find("claude-opus-5-5", mine)!.Input);
        Assert.Equal(4, ModelPricing.Find("claude-opus-5-5", null)!.Input);
    }

    [Fact]
    public void OpenAiStyleUsage_PricesCachedPartAtTheCacheRate()
    {
        // OpenAI-compatible: InputTokenCount is the whole prompt, cached part included.
        var usage = new UsageDetails { InputTokenCount = 1_000_000, OutputTokenCount = 100_000, AdditionalCounts = new() { ["CacheReadInputTokens"] = 400_000 } };
        var mine = new Dictionary<string, ModelPrice> { ["gpt-x"] = new() { Input = 2, Output = 8 } };
        // 600k × $2 + 400k × $0.20 + 100k × $8
        Assert.Equal(1.2m + 0.08m + 0.8m, ModelPricing.Cost("gpt-x", usage, mine));
    }

    [Fact]
    public void AnthropicUsage_PricesCacheWritesAndReadsSeparately()
    {
        // Anthropic: InputTokenCount leaves out cache reads and writes.
        var usage = new UsageDetails
        {
            InputTokenCount = 10_000, OutputTokenCount = 1_000,
            AdditionalCounts = new() { ["CacheReadInputTokens"] = 100_000, ["CacheCreationInputTokens"] = 20_000 },
        };
        // Opus 5.5: 10k × $4 + 100k × $0.20 + 20k × $5 + 1k × $20
        Assert.Equal(0.04m + 0.02m + 0.10m + 0.02m, ModelPricing.Cost("claude-opus-5-5", usage, null));
    }

    [Fact]
    public void Haiku55_ChargesTheLongPromptRateOverOneHundredThousandTokens()
    {
        var shortCall = new UsageDetails { InputTokenCount = 100_000, OutputTokenCount = 0, AdditionalCounts = new() { ["CacheCreationInputTokens"] = 0 } };
        var longCall  = new UsageDetails { InputTokenCount = 100_001, OutputTokenCount = 0, AdditionalCounts = new() { ["CacheCreationInputTokens"] = 0 } };
        Assert.Equal(0.01m, ModelPricing.Cost("claude-haiku-5-5", shortCall, null));
        Assert.Equal(100_001 * 0.50m / 1_000_000m, ModelPricing.Cost("claude-haiku-5-5", longCall, null));
    }

    [Theory]
    [InlineData("0", "$0.00")]
    [InlineData("0.0042", "$0.0042")]
    [InlineData("0.1234", "$0.123")]
    [InlineData("1234.5", "$1,234.50")]
    public void Format_KeepsSmallAmountsVisible(string amount, string expected) =>
        Assert.Equal(expected, ModelPricing.Format(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)));
}
