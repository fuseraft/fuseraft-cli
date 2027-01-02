using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>With a container, every way ShellPlugin and Probe start a process goes to it, never to this machine.</summary>
public sealed class ShellPluginContainerTests : IDisposable
{
    private readonly DirectoryInfo _workspace = Directory.CreateTempSubdirectory("fuseraft-shellctr-");
    private readonly FakeContainerCli _cli = new("podman");
    private readonly DirectoryInfo _registry = Directory.CreateTempSubdirectory("fuseraft-shellctr-owners-");
    private readonly ContainerOwners _owners;
    private readonly ShellPlugin _shell;

    public ShellPluginContainerTests()
    {
        _owners = new ContainerOwners(_registry.FullName, ContainerOwnersTests.Host);
        var container = new ContainerShell(_workspace.FullName, new ShellContainerConfig { Image = "img:1" }, null, null, _cli, _owners);
        _shell = new ShellPlugin(sandboxRoot: _workspace.FullName, container: container);
    }

    public void Dispose()
    {
        _shell.Dispose();
        _workspace.Delete(recursive: true);
        _owners.Dispose();
        _registry.Delete(recursive: true);
    }

    private List<string> LastCommand() => _cli.Of("exec").Last(a => a.Contains(ContainerShell.Wrapper));

    [Fact]
    public async Task Shell_run_goes_to_the_container_not_this_machine()
    {
        var marker = Path.Combine(_workspace.FullName, "made-here");

        await _shell.RunAsync($"touch {marker}");

        Assert.False(File.Exists(marker));
        Assert.Equal(["bash", "-c", $"touch {marker}"], LastCommand()[^3..]);
    }

    [Fact]
    public async Task A_script_runs_from_the_shared_folder_and_is_removed_after()
    {
        await _shell.RunScriptAsync("echo one\necho two");

        var path = LastCommand()[^1];
        Assert.StartsWith(_shell.Container!.SharedTempDir, path);
        Assert.Equal("bash", LastCommand()[^2]);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Set_env_reaches_the_commands_and_not_this_process()
    {
        var name = "FUSERAFT_CTR_TEST_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        _shell.SetEnv(name, "blue");
        await _shell.RunAsync("env");

        Assert.Null(Environment.GetEnvironmentVariable(name));
        Assert.Contains($"{name}=blue", LastCommand());
        Assert.Contains("blue", _shell.GetEnv(name));
    }

    [Fact]
    public void Get_env_doesnt_read_this_machines_variables()
    {
        Assert.Contains("printenv PATH", _shell.GetEnv("PATH"));
    }

    [Fact]
    public async Task Which_looks_in_the_container()
    {
        _cli.Respond = a => a.Contains("git") && a.Contains(ContainerShell.Wrapper) ? new("/usr/bin/git\n", "", 0) : null;

        Assert.Equal("/usr/bin/git", await _shell.WhichAsync("git"));
    }

    [Fact]
    public void The_session_temp_folder_is_the_mounted_one()
    {
        Assert.Equal(_shell.Container!.SharedTempDir, _shell.GetSessionTempDir());
    }

    [Fact]
    public async Task Probe_runs_its_snippets_in_the_container()
    {
        using var probe = new ProbePlugin(_shell);

        await probe.ProbeCodeAsync("python", "print(1)");

        Assert.Equal(["python3", "-c", "print(1)"], LastCommand()[^3..]);
    }
}
