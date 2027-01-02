using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class PluginRegistryShellContainerTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fuseraft-regctr-");

    private readonly ContainerOwners _owners;

    public PluginRegistryShellContainerTests() => _owners = new ContainerOwners(Path.Combine(_dir.FullName, "owners"), ContainerOwnersTests.Host);

    public void Dispose()
    {
        _owners.Dispose();
        _dir.Delete(recursive: true);
    }

    private SecurityConfig Security(string image = "img:1") =>
        new() { FileSystemSandboxPath = _dir.FullName, ShellContainer = new ShellContainerConfig { Image = image } };

    private static ShellPlugin Shell(PluginRegistry registry)
    {
        Assert.True(registry.TryGet("Shell", out var shell));
        return Assert.IsType<ShellPlugin>(shell);
    }

    [Fact]
    public async Task Configuring_twice_keeps_one_container_and_disposing_removes_it()
    {
        var cli = new FakeContainerCli("podman");
        var registry = new PluginRegistry { ContainerCli = cli, ContainerOwners = _owners }.RegisterDefaults().Configure(Security());
        var first = Shell(registry).Container;

        registry.Configure(Security());
        await Shell(registry).RunAsync("true");

        Assert.Same(first, Shell(registry).Container);
        Assert.Single(cli.Of("run"));
        Assert.Empty(cli.Of("rm"));

        registry.Dispose();

        Assert.Equal(first!.Name, cli.Of("rm").Single()[^1]);
    }

    [Fact]
    public async Task Changed_settings_replace_the_container()
    {
        var cli = new FakeContainerCli("podman");
        using var registry = new PluginRegistry { ContainerCli = cli, ContainerOwners = _owners }.RegisterDefaults().Configure(Security());
        await Shell(registry).RunAsync("true");
        var first = Shell(registry).Container!;

        registry.Configure(Security("img:2"));

        Assert.Equal(ContainerShellStatus.Stopped, first.Status);
        Assert.Equal("docker.io/library/img:2", Shell(registry).Container!.Image);
    }

    [Fact]
    public void Without_shellContainer_commands_run_on_this_machine()
    {
        using var registry = new PluginRegistry().RegisterDefaults().Configure(new SecurityConfig { FileSystemSandboxPath = _dir.FullName });

        Assert.Null(Shell(registry).Container);
    }
}
