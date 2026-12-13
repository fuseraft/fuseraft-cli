using fuseraft.Cli.Commands;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

public sealed class SetupReasonTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fuseraft-setup-reason").FullName;
    private string ConfigPath => Path.Combine(_dir, "settings.json");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void A_missing_file_says_no_configuration_was_found()
    {
        Assert.Contains("No configuration found at", SetupReason.Describe(null, ConfigPath, "macOS Keychain"));
    }

    [Fact]
    public void A_file_that_exists_but_did_not_load_is_not_called_missing()
    {
        File.WriteAllText(ConfigPath, "{ not json");

        var reason = SetupReason.Describe(null, ConfigPath, "macOS Keychain");

        Assert.Contains("Couldn't read", reason);
        Assert.DoesNotContain("No configuration found", reason);
        Assert.Contains("Fix the file", SetupReason.Fix(null, ConfigPath, keychainAvailable: true));
    }

    [Fact]
    public void A_config_without_a_model_says_so()
    {
        Assert.Contains("No model is set", SetupReason.Describe(new UserConfig(), ConfigPath, "macOS Keychain"));
    }

    [Fact]
    public void A_config_with_a_model_but_no_key_names_the_server_the_store_and_the_variable()
    {
        var config = new UserConfig { ModelId = "anthropic.claude-sonnet-5-5", Endpoint = "https://litellm.example.com/v1", Provider = "openai", ApiKeyEnvVar = "MY_KEY" };

        var reason = SetupReason.Describe(config, ConfigPath, "Windows Credential Manager");

        Assert.Contains("No API key for https://litellm.example.com", reason);
        Assert.Contains("Windows Credential Manager", reason);
        Assert.Contains("MY_KEY isn't set", reason);
        Assert.DoesNotContain("No configuration found", reason);
        Assert.Contains("keychain --set", SetupReason.Fix(config, ConfigPath, keychainAvailable: true));
    }

    [Fact]
    public void Without_an_os_keychain_it_says_there_is_none()
    {
        var config = new UserConfig { ModelId = "gpt-4o", Provider = "openai" };

        var reason = SetupReason.Describe(config, ConfigPath, null);

        Assert.Contains("No API key for openai", reason);
        Assert.Contains("no OS keychain", reason);
        Assert.DoesNotContain("isn't set", reason);
        Assert.Contains("provider.apiKeyEnvVar", SetupReason.Fix(config, ConfigPath, keychainAvailable: false));
    }
}
