using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Chat;

namespace FuseraftCli.Tests;

/// <summary><c>fuseraft repl --provider/--endpoint</c>: one session's connection, over the config's.</summary>
public sealed class ReplFactoryConnectionTests
{
    private static readonly UserConfig Config = new()
    {
        ModelId  = "grok-4.7",
        Provider = "openai",
        Endpoint = "https://api.x.ai/v1",
        ApiKey   = "sk-config",
    };

    [Fact]
    public void NoFlags_UsesTheConfigsConnection()
    {
        Assert.Null(ConnectionOverride.From(" ", null));

        var c = ReplFactory.BuildModelConfig("grok-4.7", Config, connection: null);

        Assert.Equal("https://api.x.ai/v1", c.Endpoint);
        Assert.Equal("openai", c.Provider);
    }

    [Fact]
    public void AnotherVendorsModel_LeavesTheConfigsVendorApi_AndItsKey()
    {
        var xai = new UserConfig { ModelId = "grok-4.7", Provider = "openai", Endpoint = "https://api.x.ai/v1", ApiKey = "xai-key", ApiKeyOrigin = "https://api.x.ai:443" };

        var c = ReplFactory.BuildModelConfig("claude-sonnet-5-5", xai);

        Assert.True(ReplFactory.MovesVendor(xai, "claude-sonnet-5-5"));
        Assert.Equal((string.Empty, string.Empty, string.Empty), (c.Endpoint, c.Provider, c.ApiKey));
        using var factory = new ChatClientFactory();
        Assert.Equal("https://api.anthropic.com", factory.Resolve(c).Endpoint);
    }

    [Fact]
    public void AHostInjectedKey_KeepsTheConfigsConnection()
    {
        // FUSERAFT_API_KEY with no origin: the host chose the server, so --model doesn't move it.
        var c = ReplFactory.BuildModelConfig("claude-sonnet-5-5", Config);

        Assert.False(ReplFactory.MovesVendor(Config, "claude-sonnet-5-5"));
        Assert.Equal(("https://api.x.ai/v1", "sk-config"), (c.Endpoint, c.ApiKey));
    }

    [Fact]
    public void AGatewayKeepsAnyModel()
    {
        var gateway = new UserConfig { ModelId = "grok-4.7", Provider = "openai", Endpoint = "https://llm.example/v1", ApiKey = "gw", ApiKeyOrigin = "https://llm.example:443" };

        Assert.Equal("https://llm.example/v1", ReplFactory.BuildModelConfig("claude-sonnet-5-5", gateway).Endpoint);
    }

    [Fact]
    public void BothFlags_ReplaceTheConfigsConnection_ButKeepItsKey()
    {
        var c = ReplFactory.BuildModelConfig("llama3.1:8b", Config,
            connection: ConnectionOverride.From("ollama", " http://gpu-box:11434 "));

        Assert.Equal("http://gpu-box:11434", c.Endpoint);
        Assert.Equal("ollama", c.Provider);
        Assert.Equal("sk-config", c.ApiKey);
    }

    [Fact]
    public void ProviderAlone_DropsTheConfigsEndpoint_SoItsDefaultApplies()
    {
        var c = ReplFactory.BuildModelConfig("claude-sonnet-4-6", Config, connection: ConnectionOverride.From("anthropic", null));

        Assert.Equal(string.Empty, c.Endpoint);
        using var factory = new ChatClientFactory();
        Assert.Equal("https://api.anthropic.com", factory.Resolve(c with { ApiKey = "" }).Endpoint);
    }

    [Fact]
    public void EndpointAlone_DropsTheConfigsProvider_AndIsOpenAiCompatible()
    {
        var c = ReplFactory.BuildModelConfig("acme-model", Config, connection: ConnectionOverride.From(null, "https://gateway.example/v1"));

        Assert.Equal(string.Empty, c.Provider);
        using var factory = new ChatClientFactory();
        var resolved = factory.Resolve(c);
        Assert.Equal("openai", resolved.Provider);
        Assert.Equal("https://gateway.example/v1", resolved.Endpoint);
    }

    [Fact]
    public void ConfigsKeyVariable_GoesWithItsConnection_Only()
    {
        var cfg = new UserConfig { ModelId = "acme", Endpoint = "https://llm.example/v1", ApiKeyEnvVar = "GATEWAY_KEY" };

        Assert.Equal("GATEWAY_KEY", ReplFactory.BuildModelConfig("acme", cfg).ApiKeyEnvVar);
        Assert.Equal(string.Empty,
            ReplFactory.BuildModelConfig("acme", cfg, connection: ConnectionOverride.From(null, "http://other:8000/v1")).ApiKeyEnvVar);
    }
}
