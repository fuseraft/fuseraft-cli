using fuseraft.Cli;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

public sealed class EnvironmentKeyTests
{
    private static Func<string, string?> Env(params string[] set) => name => set.Contains(name) ? "secret" : null;

    [Fact]
    public void NothingSaved_AProviderKeyInTheEnvironment_StartsItsModel()
    {
        var (cfg, envVar) = EnvironmentKey.Adopt(null, null, Env("XAI_API_KEY"))!.Value;

        Assert.Equal("XAI_API_KEY", envVar);
        Assert.Equal("grok-4.7", cfg.ModelId);
        Assert.Equal("XAI_API_KEY", cfg.ApiKeyEnvVar);
    }

    [Fact]
    public void NothingSaved_NoProviderKey_IsNull() =>
        Assert.Null(EnvironmentKey.Adopt(null, null, Env()));

    [Fact]
    public void SavedModelWithoutAKey_UsesItsProvidersVariable()
    {
        var saved = new UserConfig { ModelId = "grok-4.7", Endpoint = "https://api.x.ai/v1" };

        var (cfg, envVar) = EnvironmentKey.Adopt(saved, null, Env("XAI_API_KEY"))!.Value;

        Assert.Equal("XAI_API_KEY", envVar);
        Assert.Equal("https://api.x.ai/v1", cfg.Endpoint);
    }

    [Fact]
    public void SavedEndpointOfAnotherServer_NeverGetsTheVendorKey()
    {
        var gateway = new UserConfig { ModelId = "grok-4.7", Endpoint = "https://gateway.example.com/v1" };

        Assert.Null(EnvironmentKey.Adopt(gateway, null, Env("XAI_API_KEY")));
    }

    [Fact]
    public void RequestedModel_UsesItsOwnProvidersVariable_NotTheFirstOneSet()
    {
        var (cfg, envVar) = EnvironmentKey.Adopt(null, "claude-sonnet-5-5", Env("XAI_API_KEY", "ANTHROPIC_API_KEY"))!.Value;

        Assert.Equal("ANTHROPIC_API_KEY", envVar);
        Assert.Equal("claude-sonnet-5-5", cfg.ModelId);
    }

    [Fact]
    public void RequestedModel_WithoutItsVariable_IsNull() =>
        Assert.Null(EnvironmentKey.Adopt(null, "claude-sonnet-5-5", Env("XAI_API_KEY")));
}
