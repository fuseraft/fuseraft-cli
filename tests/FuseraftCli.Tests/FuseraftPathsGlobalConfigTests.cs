using fuseraft.Core;
using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

/// <summary>The global config's move from <c>~/.fuseraft/config</c> to <c>~/.fuseraft/settings.json</c>.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class FuseraftPathsGlobalConfigTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Directory.CreateTempSubdirectory("fuseraft-global-config").FullName;

    public FuseraftPathsGlobalConfigTests() =>
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        Directory.Delete(_home, recursive: true);
    }

    private string Settings => Path.Combine(_home, "settings.json");
    private string Legacy   => Path.Combine(_home, "config");

    [Fact]
    public void A_file_still_named_config_is_renamed_to_settings_json()
    {
        File.WriteAllText(Legacy, """{"provider":{"modelId":"old-name"}}""");

        Assert.Equal(Settings, FuseraftPaths.MigrateGlobalConfig());

        Assert.False(File.Exists(Legacy));
        Assert.Contains("old-name", File.ReadAllText(Settings));
    }

    [Fact]
    public void When_both_exist_settings_json_wins_and_config_is_left_alone()
    {
        File.WriteAllText(Settings, """{"provider":{"modelId":"new-name"}}""");
        File.WriteAllText(Legacy, """{"provider":{"modelId":"old-name"}}""");

        Assert.Equal(Settings, FuseraftPaths.MigrateGlobalConfig());

        Assert.Contains("new-name", File.ReadAllText(Settings));
        Assert.Contains("old-name", File.ReadAllText(Legacy));
        Assert.Equal("new-name", UserConfigStore.Load().Config?.ModelId);
    }

    [Fact]
    public void With_neither_nothing_is_created()
    {
        Assert.Equal(Settings, FuseraftPaths.MigrateGlobalConfig());

        Assert.False(File.Exists(Settings));
        Assert.False(File.Exists(Legacy));
    }

    [Fact]
    public void Loading_reads_a_config_file_and_saving_writes_settings_json()
    {
        File.WriteAllText(Legacy, """{"provider":{"modelId":"old-name"}}""");

        var config = UserConfigStore.Load().Config;
        Assert.Equal("old-name", config?.ModelId);

        config!.ModelId = "saved";
        UserConfigStore.Save(config);
        Assert.False(File.Exists(Legacy));
        Assert.Contains("saved", File.ReadAllText(Settings));
    }
}
