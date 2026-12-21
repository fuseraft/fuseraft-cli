using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>The environment policy reaches the commands the shell tools run, not just a dictionary.</summary>
public sealed class ShellPluginEnvironmentTests : IDisposable
{
    private readonly string _secret = $"FUSERAFT_TEST_{Guid.NewGuid():N}_TOKEN".ToUpperInvariant();
    private readonly string _plain  = $"FUSERAFT_TEST_{Guid.NewGuid():N}_PLAIN".ToUpperInvariant();

    public ShellPluginEnvironmentTests()
    {
        Environment.SetEnvironmentVariable(_secret, "fake-secret-value");
        Environment.SetEnvironmentVariable(_plain, "plain-value");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_secret, null);
        Environment.SetEnvironmentVariable(_plain, null);
    }

    private string Echo(string name) => OperatingSystem.IsWindows() ? $"echo [%{name}%]" : $"echo \"[${{{name}:-}}]\"";

    [Fact]
    public async Task NoPolicy_CommandsSeeEveryVariable()
    {
        using var shell = new ShellPlugin();

        Assert.Contains("[plain-value]", await shell.RunAsync(Echo(_plain)));
    }

    [Fact]
    public async Task ExcludeSecrets_CommandsDontGetSecretNamedVariables()
    {
        if (OperatingSystem.IsWindows()) return;
        using var shell = new ShellPlugin(environmentPolicy: new ShellEnvironmentPolicy(excludeSecrets: true));

        Assert.Contains("[]", await shell.RunAsync(Echo(_secret)));
        Assert.Contains("[plain-value]", await shell.RunAsync(Echo(_plain)));
        Assert.Contains("[]", await shell.RunScriptAsync(Echo(_secret)));
    }

    [Fact]
    public async Task Core_StillRunsPrograms()
    {
        if (OperatingSystem.IsWindows()) return;
        using var shell = new ShellPlugin(environmentPolicy: new ShellEnvironmentPolicy(coreOnly: true));

        var result = await shell.RunAsync($"ls / >/dev/null && {Echo(_plain)}");

        Assert.Contains("[]", result);
        Assert.DoesNotContain("not found", result);
    }

    [Fact]
    public async Task AVariableSetWithSetEnv_GetsThroughAndGetEnvExplainsAHiddenOne()
    {
        if (OperatingSystem.IsWindows()) return;
        using var shell = new ShellPlugin(environmentPolicy: new ShellEnvironmentPolicy(coreOnly: true));
        var name = $"FUSERAFT_TEST_{Guid.NewGuid():N}".ToUpperInvariant();
        try
        {
            Assert.Contains("Commands don't see", shell.GetEnv(_plain));
            shell.SetEnv(name, "chosen");
            Assert.Contains("[chosen]", await shell.RunAsync(Echo(name)));
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }
}
