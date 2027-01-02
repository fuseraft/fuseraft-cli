using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>A container CLI that records each call and answers from a script; nothing runs.</summary>
internal sealed class FakeContainerCli(params string[] installed) : IContainerCli
{
    public List<(string Program, List<string> Args)> Calls { get; } = [];
    public List<IReadOnlyDictionary<string, string>> Environments { get; } = [];
    public Func<IReadOnlyList<string>, ProcessResult?> Respond { get; set; } = _ => null;
    public Func<IReadOnlyList<string>, CancellationToken, Task>? Delay { get; set; }

    public bool IsInstalled(string program) => installed.Contains(program);

    public async Task<ProcessResult> RunAsync(string program, IReadOnlyList<string> args, int timeoutSeconds,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default)
    {
        lock (Calls)
        {
            Calls.Add((program, [.. args]));
            if (environment is not null) Environments.Add(environment);
        }
        if (Delay is not null) await Delay(args, cancellationToken);
        return Respond(args) ?? Default(args);
    }

    private static ProcessResult Default(IReadOnlyList<string> args) => args[0] switch
    {
        "exec" when args.Contains("command -v bash", StringComparer.Ordinal) || args.Any(a => a.EndsWith("command -v bash", StringComparison.Ordinal)) =>
            new("/usr/bin/bash\n", "", 0),
        _ => new("", "", 0),
    };

    public List<List<string>> Of(string verb)
    {
        lock (Calls) return [.. Calls.Where(c => c.Args[0] == verb).Select(c => c.Args)];
    }
}

[Collection("ProcessWide")]
public sealed class ContainerShellTests : IDisposable
{
    private readonly DirectoryInfo _workspace = Directory.CreateTempSubdirectory("fuseraft-ctr-");
    private readonly DirectoryInfo _registry = Directory.CreateTempSubdirectory("fuseraft-ctr-owners-");
    private readonly ContainerOwners _owners;

    public ContainerShellTests() => _owners = new ContainerOwners(_registry.FullName, ContainerOwnersTests.Host);

    public void Dispose()
    {
        _owners.Dispose();
        _workspace.Delete(recursive: true);
        _registry.Delete(recursive: true);
    }

    private ContainerShell Shell(FakeContainerCli cli, ShellContainerConfig? config = null, Func<IReadOnlyList<string>>? roots = null, List<string>? notices = null) =>
        new(_workspace.FullName, config ?? new ShellContainerConfig { Image = "img:1" }, roots, n => notices?.Add(n), cli, _owners);

    [Fact]
    public async Task A_command_runs_in_the_container_through_the_wrapper_in_the_workspace()
    {
        var cli = new FakeContainerCli("podman");
        using var shell = Shell(cli);

        var result = await shell.RunCommandAsync("make test", null, 60, new Dictionary<string, string> { ["MODE"] = "ci" }, default);

        Assert.Equal(0, result.ExitCode);
        var exec = cli.Of("exec").Last();
        Assert.Equal(["exec", "-w", _workspace.FullName, "-e", "MODE=ci", shell.Name!, "sh", "-c", ContainerShell.Wrapper], exec[..9]);
        Assert.Equal(["bash", "-c", "make test"], exec[^3..]);
        Assert.Equal(ContainerShellStatus.Running, shell.Status);
    }

    [Fact]
    public async Task The_container_has_no_network_and_mounts_the_workspace_at_its_own_path()
    {
        var cli = new FakeContainerCli("podman");
        using var shell = Shell(cli);

        await shell.RunCommandAsync("true", null, 60, null, default);

        var run = Assert.Single(cli.Of("run"));
        Assert.Contains("none", run[run.IndexOf("--network") + 1]);
        Assert.Contains($"type=bind,source={_workspace.FullName},target={_workspace.FullName}", run);
        Assert.Contains($"type=bind,source={shell.SharedTempDir},target={shell.SharedTempDir}", run);
        Assert.Contains("label=disable", run);
        Assert.Contains($"HOME={ContainerShell.Home}", run);
        Assert.Equal("docker.io/library/img:1", run[run.IndexOf("--entrypoint") + 2]);
    }

    [Fact]
    public async Task A_network_is_given_only_when_asked_for()
    {
        var cli = new FakeContainerCli("podman");
        using var shell = Shell(cli, new ShellContainerConfig { Image = "img:1", Network = true });

        await shell.RunCommandAsync("true", null, 60, null, default);

        Assert.DoesNotContain("--network", Assert.Single(cli.Of("run")));
    }

    [Fact]
    public async Task Without_podman_or_docker_nothing_runs_anywhere()
    {
        var cli = new FakeContainerCli();
        using var shell = Shell(cli);

        var result = await shell.RunCommandAsync("touch x", null, 60, null, default);

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("Neither podman nor docker", result.Stderr);
        Assert.Contains("never run outside it", result.Stderr);
        Assert.Empty(cli.Calls);
        Assert.Equal(ContainerShellStatus.Failed, shell.Status);
    }

    [Fact]
    public async Task Docker_is_used_when_podman_isnt_installed()
    {
        var cli = new FakeContainerCli("docker") { Respond = a => a[0] == "--version" ? new("Docker version 27.0", "", 0) : null };
        using var shell = Shell(cli);

        await shell.RunCommandAsync("true", null, 60, null, default);

        Assert.Equal("docker", shell.Runtime);
        Assert.All(cli.Calls, c => Assert.Equal("docker", c.Program));
    }

    [Fact]
    public async Task A_missing_image_is_pulled_and_the_user_told()
    {
        var notices = new List<string>();
        var cli = new FakeContainerCli("podman") { Respond = a => a[0] == "image" ? new("", "no such image", 1) : null };
        using var shell = Shell(cli, notices: notices);

        await shell.RunCommandAsync("true", null, 60, null, default);

        Assert.Equal(["pull", "docker.io/library/img:1"], Assert.Single(cli.Of("pull")));
        Assert.Contains(notices, n => n.Contains("Pulling docker.io/library/img:1"));
    }

    [Fact]
    public async Task A_failed_pull_says_so_and_runs_nothing()
    {
        var cli = new FakeContainerCli("podman")
        {
            Respond = a => a[0] switch { "image" => new("", "", 1), "pull" => new("", "manifest unknown", 125), _ => null },
        };
        using var shell = Shell(cli);

        var result = await shell.RunCommandAsync("true", null, 60, null, default);

        Assert.Contains("Couldn't pull docker.io/library/img:1: manifest unknown", result.Stderr);
        Assert.Empty(cli.Of("run"));
    }

    [Fact]
    public async Task A_timed_out_command_is_stopped_inside_the_container()
    {
        var cli = new FakeContainerCli("podman")
        {
            Respond = a => a[0] == "exec" && a.Contains(ContainerShell.Wrapper) ? new("", "[TIMEOUT]", -1) : null,
        };
        using var shell = Shell(cli);

        await shell.RunCommandAsync("sleep 999", null, 1, null, default);

        var tag = cli.Of("exec").First(a => a.Contains(ContainerShell.Wrapper))[7];
        Assert.Contains(cli.Of("exec"), a => a.Contains(ContainerShell.KillTree) && a[^1] == tag);
    }

    [Fact]
    public async Task A_cancelled_command_is_stopped_inside_the_container()
    {
        using var cts = new CancellationTokenSource();
        var cli = new FakeContainerCli("podman")
        {
            Delay = async (a, ct) =>
            {
                if (a[0] == "exec" && a.Contains(ContainerShell.Wrapper)) { await cts.CancelAsync(); ct.ThrowIfCancellationRequested(); }
            },
        };
        using var shell = Shell(cli);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shell.RunCommandAsync("sleep 999", null, 60, null, cts.Token));

        Assert.Contains(cli.Of("exec"), a => a.Contains(ContainerShell.KillTree));
    }

    [Fact]
    public async Task A_folder_that_isnt_mounted_is_refused()
    {
        var cli = new FakeContainerCli("podman");
        using var shell = Shell(cli);
        var elsewhere = Path.Combine(Path.GetTempPath(), "not-mounted-" + Guid.NewGuid().ToString("N"));

        var result = await shell.RunCommandAsync("ls", elsewhere, 60, null, default);

        Assert.Contains("isn't mounted in the shell container", result.Stderr);
        Assert.DoesNotContain(cli.Of("exec"), a => a.Contains(ContainerShell.Wrapper));
    }

    [Fact]
    public async Task An_added_folder_restarts_the_container_with_it_mounted()
    {
        var extra = Directory.CreateTempSubdirectory("fuseraft-extra-");
        try
        {
            var roots = new List<string>();
            var cli = new FakeContainerCli("podman");
            using var shell = Shell(cli, roots: () => roots);
            await shell.RunCommandAsync("true", null, 60, null, default);
            var first = shell.Name;

            roots.Add(extra.FullName);
            var result = await shell.RunCommandAsync("ls", extra.FullName, 60, null, default);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(["rm", "-f", "-t", "0", first!], cli.Of("rm").Single());
            Assert.Contains($"type=bind,source={extra.FullName},target={extra.FullName}", cli.Of("run")[1]);
            Assert.NotEqual(first, shell.Name);
        }
        finally { extra.Delete(recursive: true); }
    }

    [Fact]
    public async Task Running_background_jobs_keep_the_container_from_restarting()
    {
        var roots = new List<string>();
        var cli = new FakeContainerCli("podman");
        using var shell = Shell(cli, roots: () => roots);
        shell.JobsRunning = () => true;
        await shell.RunCommandAsync("true", null, 60, null, default);

        roots.Add(Path.GetTempPath());
        await shell.RunCommandAsync("true", null, 60, null, default);

        Assert.Single(cli.Of("run"));
        Assert.Empty(cli.Of("rm"));
    }

    [Fact]
    public async Task Starting_removes_a_dead_owners_container_and_keeps_a_live_ones_and_an_older_fuseraft_s()
    {
        var dead = ContainerOwnersTests.NewId();
        ContainerOwnersTests.WriteDeadOwner(_registry.FullName, dead);
        using var live = new ContainerOwners(_registry.FullName, ContainerOwnersTests.Host);
        var labels = new Dictionary<string, string> { ["old"] = $"2:{dead}:{ContainerOwnersTests.Host}", ["theirs"] = live.Label, ["legacy"] = "999999999:1" };
        var cli = new FakeContainerCli("podman")
        {
            Respond = a => a[0] switch
            {
                "ps" => new("old\ntheirs\nlegacy\n", "", 0),
                "inspect" when labels.TryGetValue(a[^1], out var label) => new(label + "\n", "", 0),
                _ => null,
            },
        };
        var notices = new List<string>();
        using var shell = Shell(cli, notices: notices);

        await shell.RunCommandAsync("true", null, 60, null, default);

        Assert.Equal(["rm", "-f", "-t", "0", "old"], Assert.Single(cli.Of("rm")));
        Assert.Contains(notices, n => n.Contains("podman rm -f legacy"));
    }

    // The whole recovery: a shell that can't remove its container at exit leaves its owner for the next fuseraft to reap.
    [Fact]
    public async Task A_container_that_couldnt_be_removed_at_exit_is_reaped_by_the_next_session()
    {
        var rmWorks = false;
        var labels = new Dictionary<string, string>();
        var cli = new FakeContainerCli("podman")
        {
            Respond = a => a[0] switch
            {
                "run" => Remember(a),
                "rm" when !rmWorks => new("", "device busy", 1),
                "ps" => new(string.Join("\n", labels.Keys) + "\n", "", 0),
                "inspect" when labels.TryGetValue(a[^1], out var label) => new(label + "\n", "", 0),
                _ => null,
            },
        };
        ProcessResult? Remember(IReadOnlyList<string> a)
        {
            labels[a[a.ToList().IndexOf("--name") + 1]] = _owners.Label;
            return null;
        }
        var owner = _owners.SelfId;
        using (var shell = Shell(cli))
            await shell.RunCommandAsync("true", null, 60, null, default);
        _owners.Dispose();
        Assert.True(File.Exists(Path.Combine(_registry.FullName, owner, "owner.json")));

        rmWorks = true;
        using var next = new ContainerOwners(_registry.FullName, ContainerOwnersTests.Host);
        var later = new FakeContainerCli("podman") { Respond = cli.Respond };
        using (var shell = new ContainerShell(_workspace.FullName, new ShellContainerConfig { Image = "img:1" }, null, null, later, next))
            await shell.RunCommandAsync("true", null, 60, null, default);

        Assert.Contains(later.Of("rm"), a => labels.ContainsKey(a[^1]) && labels[a[^1]].Contains(owner));
        Assert.False(Directory.Exists(Path.Combine(_registry.FullName, owner)));
    }

    [Fact]
    public async Task A_shell_that_removed_its_container_at_exit_lets_its_owner_retire()
    {
        var cli = new FakeContainerCli("podman");
        using (var shell = Shell(cli))
            await shell.RunCommandAsync("true", null, 60, null, default);

        _owners.Dispose();

        Assert.Single(cli.Of("rm"));
        Assert.False(Directory.Exists(Path.Combine(_registry.FullName, _owners.SelfId)));
    }

    [Fact]
    public async Task A_failed_start_removes_what_it_may_have_created()
    {
        var cli = new FakeContainerCli("podman") { Respond = a => a[0] == "run" ? new("", "bad mount", 125) : null };
        using var shell = Shell(cli);

        await shell.RunCommandAsync("true", null, 60, null, default);

        var run = Assert.Single(cli.Of("run"));
        Assert.Equal(run[run.ToList().IndexOf("--name") + 1], Assert.Single(cli.Of("rm"))[^1]);
    }

    [Fact]
    public async Task Its_container_is_labelled_with_this_processs_registered_owner()
    {
        var cli = new FakeContainerCli("podman");
        using var shell = Shell(cli);

        await shell.RunCommandAsync("true", null, 60, null, default);

        var run = Assert.Single(cli.Of("run"));
        Assert.Contains($"{ContainerRuntime.OwnerLabel}={_owners.Label}", run);
        Assert.True(File.Exists(Path.Combine(_registry.FullName, _owners.SelfId, "owner.json")));
    }

    [Fact]
    public async Task Disposing_removes_the_container_and_the_shared_folder()
    {
        var cli = new FakeContainerCli("podman");
        var shell = Shell(cli);
        await shell.RunCommandAsync("true", null, 60, null, default);
        var name = shell.Name!;

        shell.Dispose();

        Assert.Equal(["rm", "-f", "-t", "0", name], cli.Of("rm").Last());
        Assert.False(Directory.Exists(shell.SharedTempDir));
        Assert.Equal(ContainerShellStatus.Stopped, shell.Status);
    }

    [Fact]
    public async Task Bash_is_used_when_the_image_has_it_else_sh()
    {
        var cli = new FakeContainerCli("podman") { Respond = a => a[0] == "exec" && a[^1].EndsWith("command -v bash") ? new("", "", 1) : null };
        using var shell = Shell(cli);

        await shell.RunCommandAsync("echo hi", null, 60, null, default);

        Assert.Equal("sh", shell.Shell);
        Assert.Equal(["sh", "-c", "echo hi"], cli.Of("exec").Last()[^3..]);
    }

    [Fact]
    public async Task The_general_image_comes_with_a_note_on_choosing_one()
    {
        var notices = new List<string>();
        using var shell = Shell(new FakeContainerCli("podman"), new ShellContainerConfig(), notices: notices);

        await shell.RunCommandAsync("true", null, 60, null, default);

        Assert.True(shell.GeneralImage);
        Assert.Contains(notices, n => n.Contains("without language toolchains") && n.Contains("--sandbox-image"));
    }

    [Fact]
    public async Task A_chosen_image_comes_without_one()
    {
        var notices = new List<string>();
        using var shell = Shell(new FakeContainerCli("podman"), notices: notices);

        await shell.RunCommandAsync("true", null, 60, null, default);

        Assert.Equal(("docker.io/library/img:1", false), (shell.Image, shell.GeneralImage));
        Assert.DoesNotContain(notices, n => n.Contains("toolchains"));
    }

}
