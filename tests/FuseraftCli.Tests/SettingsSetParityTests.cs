using fuseraft.Cli.Commands;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

/// <summary>Reasoning, shell environment and /goal settings: checked, saved and read back.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class SettingsSetParityTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _tempHome = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");

    public SettingsSetParityTests()
    {
        Directory.CreateDirectory(_tempHome);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _tempHome);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true);
    }

    private static UserConfig SetAndReload(params (string Key, string Value)[] changes)
    {
        var config = new UserConfig();
        foreach (var (key, value) in changes)
            Assert.Null(SettingsSetCommand.Apply(config, key, value));
        UserConfigStore.Save(config);
        return UserConfigStore.Load().Config!;
    }

    [Fact]
    public void ReasoningEfforts_AreSavedAndReadBack()
    {
        var config = SetAndReload(("provider.reasoningEffort", "High"), ("subagent.reasoningEffort", "low"));

        Assert.Equal("high", config.ReasoningEffort);
        Assert.Equal("low", config.Subagent!.ReasoningEffort);
    }

    [Theory]
    [InlineData("high please")]
    [InlineData("--max")]
    public void ReasoningEffort_MustBeOneWord(string value) =>
        Assert.Contains("one word", SettingsSetCommand.Apply(new UserConfig(), "provider.reasoningEffort", value));

    [Fact]
    public void SavedEffort_IsTheChatsDefault_AndAnExplicitOneWins()
    {
        var config = new UserConfig { ModelId = "claude-sonnet-4-6", ReasoningEffort = "high" };

        Assert.Equal("high", ReplFactory.BuildModelConfig("claude-sonnet-4-6", config).ReasoningEffort);
        Assert.Equal("low", ReplFactory.BuildModelConfig("claude-sonnet-4-6", config, reasoningEffort: "low").ReasoningEffort);
    }

    [Fact]
    public void ShellSettings_AreSaved_AndBuildThePolicy()
    {
        var config = SetAndReload(("shell.inheritEnv", "core"), ("shell.excludeEnv", "AWS_*, *_TOKEN"), ("shell.excludeSecretEnv", "true"));

        Assert.Equal(ShellConfig.InheritCore, config.Shell!.InheritEnv);
        Assert.Equal(["AWS_*", "*_TOKEN"], config.Shell.ExcludeEnv);
        var policy = ReplCommand.ShellPolicyFrom(config.Shell)!;
        Assert.False(policy.Allows("AWS_REGION"));
        Assert.True(policy.Allows("PATH"));
    }

    [Fact]
    public void ShellSettings_BackToDefaults_DropTheSection()
    {
        var config = new UserConfig();
        SettingsSetCommand.Apply(config, "shell.inheritEnv", "core");
        SettingsSetCommand.Apply(config, "shell.inheritEnv", "all");

        Assert.Null(config.Shell);
        Assert.Null(ReplCommand.ShellPolicyFrom(config.Shell));
        Assert.Contains("must be one of", SettingsSetCommand.Apply(config, "shell.inheritEnv", "none"));
    }

    [Fact]
    public void GoalSettings_AreSaved_WithTheirRanges()
    {
        var config = SetAndReload(("goal.maxIterations", "12"), ("goal.maxTokenBudget", "500000"), ("goal.judgeModel", "claude-haiku-4-5"));

        Assert.Equal(12, config.Goal!.MaxIterations);
        Assert.Equal(500_000, config.Goal.MaxTokenBudget);
        Assert.Equal("claude-haiku-4-5", config.Goal.JudgeModel);
        Assert.NotNull(SettingsSetCommand.Apply(new UserConfig(), "goal.maxIterations", "51"));
        Assert.NotNull(SettingsSetCommand.Apply(new UserConfig(), "goal.maxTokenBudget", "10"));
    }

    [Fact]
    public void ShowReasoning_IsSaved()
    {
        Assert.False(SetAndReload(("repl.showReasoning", "false")).Repl.ShowReasoning);
    }

    [Fact]
    public void PersistReasoning_IsSaved()
    {
        Assert.False(SetAndReload(("repl.persistReasoning", "false")).Repl.PersistReasoning);
    }
}
