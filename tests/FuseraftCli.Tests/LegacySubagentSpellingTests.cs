using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>The "SubAgent" plugin spelling, renamed "Subagent", still resolves in either case.</summary>
public sealed class LegacySubagentSpellingTests
{
    [Theory]
    [InlineData("SubAgent")]
    [InlineData("Subagent")]
    [InlineData("subagent")]
    public void PluginRegistry_ResolvesEitherSpelling(string name)
    {
        using var registry = new PluginRegistry().RegisterDefaults();

        Assert.True(registry.TryGet(name, out _));
    }
}
