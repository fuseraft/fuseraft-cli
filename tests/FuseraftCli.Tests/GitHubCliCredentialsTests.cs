using System.Diagnostics;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

[Collection("GitHubCliCredentials")]
public sealed class GitHubCliCredentialsTests : IDisposable
{
    private readonly Func<string?> _probe = GitHubCliCredentials.Probe;
    private readonly string? _optOut = Environment.GetEnvironmentVariable(GitHubCliCredentials.OptOutEnvVar);

    public GitHubCliCredentialsTests() => Environment.SetEnvironmentVariable(GitHubCliCredentials.OptOutEnvVar, null);

    public void Dispose()
    {
        GitHubCliCredentials.Probe = _probe;
        GitHubCliCredentials.Forget();
        Environment.SetEnvironmentVariable(GitHubCliCredentials.OptOutEnvVar, _optOut);
    }

    private static void LoggedIn(string? gh)
    {
        GitHubCliCredentials.Probe = () => gh;
        GitHubCliCredentials.Forget();
    }

    [Fact]
    public void A_logged_in_gh_replaces_githubs_credential_helpers_after_any_config_already_there()
    {
        LoggedIn("/usr/bin/gh");
        var psi = new ProcessStartInfo("git") { Environment = { ["GIT_CONFIG_COUNT"] = "1", ["GIT_CONFIG_KEY_0"] = "user.name", ["GIT_CONFIG_VALUE_0"] = "x" } };

        GitHubCliCredentials.Apply(psi);

        Assert.Equal("3", psi.Environment["GIT_CONFIG_COUNT"]);
        Assert.Equal("user.name", psi.Environment["GIT_CONFIG_KEY_0"]);
        Assert.Equal(("credential.https://github.com.helper", ""), (psi.Environment["GIT_CONFIG_KEY_1"], psi.Environment["GIT_CONFIG_VALUE_1"]));
        Assert.Equal("!'/usr/bin/gh' auth git-credential", psi.Environment["GIT_CONFIG_VALUE_2"]);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("/usr/bin/gh", "0")]
    public void Nothing_changes_without_a_logged_in_gh_or_when_turned_off(string? gh, string? optOut)
    {
        LoggedIn(gh);
        Environment.SetEnvironmentVariable(GitHubCliCredentials.OptOutEnvVar, optOut);
        var psi = new ProcessStartInfo("git");
        psi.Environment.Remove("GIT_CONFIG_COUNT");

        GitHubCliCredentials.Apply(psi);

        Assert.False(psi.Environment.ContainsKey("GIT_CONFIG_COUNT"));
    }

    [Fact]
    public async Task Git_run_by_a_tool_sees_the_helper()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PATH"))) return;
        LoggedIn("/opt/gh path/gh");

        var r = await ProcessHelper.RunAsync("git", ["config", "--get-urlmatch", "credential.helper", "https://github.com/fuseraft/fuseraft-cli"], timeoutSeconds: 30);

        Assert.Equal(0, r.ExitCode);
        Assert.Equal("!'/opt/gh path/gh' auth git-credential", r.Stdout.Trim());
    }
}

[CollectionDefinition("GitHubCliCredentials", DisableParallelization = true)]
public sealed class GitHubCliCredentialsCollection;
