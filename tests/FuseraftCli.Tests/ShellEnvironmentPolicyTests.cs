using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class ShellEnvironmentPolicyTests
{
    private static Dictionary<string, string?> Env() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["PATH"] = "/usr/bin", ["HOME"] = "/home/u", ["LC_ALL"] = "C", ["ANTHROPIC_API_KEY"] = "sk-x",
        ["GITHUB_TOKEN"] = "ghp", ["AWS_REGION"] = "us-east-1", ["EDITOR"] = "vim", ["TOKEN_FILE"] = "/run/t",
    };

    [Fact]
    public void Default_InheritsEverything()
    {
        var env = Env();
        var policy = new ShellEnvironmentPolicy();

        policy.Apply(env);

        Assert.True(policy.InheritsEverything);
        Assert.Equal(Env().Count, env.Count);
    }

    [Fact]
    public void Core_KeepsWhatRunsPrograms_AndDropsTheRest()
    {
        var env = Env();
        new ShellEnvironmentPolicy(coreOnly: true).Apply(env);

        Assert.Equal(["HOME", "LC_ALL", "PATH"], env.Keys.Order());
    }

    [Fact]
    public void ExcludeSecrets_DropsSecretNames_AndKeepsPointers()
    {
        var env = Env();
        new ShellEnvironmentPolicy(excludeSecrets: true).Apply(env);

        Assert.DoesNotContain("ANTHROPIC_API_KEY", env.Keys);
        Assert.DoesNotContain("GITHUB_TOKEN", env.Keys);
        Assert.Contains("EDITOR", env.Keys);
        Assert.Contains("PATH", env.Keys);
    }

    [Fact]
    public void Exclude_MatchesGlobsWithoutCase()
    {
        var env = Env();
        new ShellEnvironmentPolicy(exclude: ["aws_*", "*_token"]).Apply(env);

        Assert.DoesNotContain("AWS_REGION", env.Keys);
        Assert.DoesNotContain("GITHUB_TOKEN", env.Keys);
        Assert.Contains("TOKEN_FILE", env.Keys);
    }

    [Fact]
    public void Keep_LetsNamedVariablesThrough()
    {
        var env = Env();
        new ShellEnvironmentPolicy(coreOnly: true).Apply(env, ["GITHUB_TOKEN"]);

        Assert.Contains("GITHUB_TOKEN", env.Keys);
        Assert.DoesNotContain("ANTHROPIC_API_KEY", env.Keys);
    }
}
