using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplFactoryDefaultModelTests
{
    private static readonly string[] Xai = ["grok-4.20-0309-non-reasoning", "grok-4.6", "grok-4.7", "grok-imagine-image"];

    [Fact]
    public void NothingSaved_StartsOnTheProvidersRecommendedModel() =>
        Assert.Equal("grok-4.7", ReplFactory.DefaultModel(Xai, "https://api.x.ai/v1", null, null));

    [Fact]
    public void SavedModel_StillOffered_Wins() =>
        Assert.Equal("grok-4.6", ReplFactory.DefaultModel(Xai, "https://api.x.ai/v1", "grok-4.6", null));

    [Fact]
    public void UnknownServer_StartsOnTheFirst() =>
        Assert.Equal("llama3", ReplFactory.DefaultModel(["llama3", "qwen3"], "http://localhost:11434", null, null));
}
