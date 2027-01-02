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

    // set_env went to this process's environment, so in a `serve` daemon every later task, and every program it started
    // later (an MCP server, an ACP agent), got the variable. It reaches only the commands the shell runs.
    [Fact]
    public async Task SetEnv_ReachesTheShellsCommands_NotThisProcess()
    {
        using var shell = new ShellPlugin();
        var name = $"FUSERAFT_TEST_{Guid.NewGuid():N}".ToUpperInvariant();

        shell.SetEnv(name, "chosen");
        shell.SetEnv(_plain, "");

        Assert.Null(Environment.GetEnvironmentVariable(name));
        Assert.Equal("plain-value", Environment.GetEnvironmentVariable(_plain));
        Assert.Contains("[chosen]", await shell.RunAsync(Echo(name)));
        Assert.Contains("chosen", shell.GetEnv(name));
        if (!OperatingSystem.IsWindows()) Assert.Contains("[]", await shell.RunAsync(Echo(_plain)));
    }

    [Fact]
    public async Task Which_SearchesThePathSetWithSetEnv()
    {
        if (OperatingSystem.IsWindows()) return;
        var bin = Path.Combine(Path.GetTempPath(), $"fuseraft-which-{Guid.NewGuid():N}");
        Directory.CreateDirectory(bin);
        var tool = Path.Combine(bin, $"fuseraft-only-here-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(tool, "#!/bin/sh\n");
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var shell = new ShellPlugin();

            shell.SetEnv("PATH", bin + ":" + Environment.GetEnvironmentVariable("PATH"));

            Assert.Equal(tool, await shell.WhichAsync(Path.GetFileName(tool)));
        }
        finally { Directory.Delete(bin, recursive: true); }
    }
}
