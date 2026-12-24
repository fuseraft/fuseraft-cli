using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class OsSandboxTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-os-").FullName;
    private string Workspace => Path.Combine(_root, "work");
    private string Outside => Path.Combine(_root, "outside");
    private string Home => Path.Combine(_root, "home");

    public OsSandboxTests()
    {
        Directory.CreateDirectory(Workspace);
        Directory.CreateDirectory(Outside);
        Directory.CreateDirectory(Path.Combine(Home, ".ssh"));
        File.WriteAllText(Path.Combine(Home, ".ssh", "id_ed25519"), "PRIVATE-KEY");
        File.WriteAllText(Path.Combine(Home, ".netrc"), "machine x password hunter2");
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static bool CanRun => OperatingSystem.IsLinux() && OsSandbox.Unavailable() is null;

    // The command-name credential check is off, so these reach the OS layer.
    private ShellPlugin Shell(bool network = false) =>
        new(sandboxRoot: Workspace, blockCredentialFiles: false, osSandbox: new OsSandbox(Workspace, network, home: Home, runtimeDir: ""));

    [Fact]
    public void Bwrap_HidesSecretsAndMountsTheWorkspaceLast()
    {
        var args = new OsSandbox(Workspace, network: false, home: Home, runtimeDir: "").BwrapArgs(Workspace);
        Assert.Contains("--unshare-all", args);
        Assert.DoesNotContain("--die-with-parent", args);
        Assert.DoesNotContain("--share-net", args);
        var ssh = args.IndexOf(Path.Combine(Home, ".ssh"));
        Assert.Equal("--tmpfs", args[ssh - 1]);
        Assert.Equal("/dev/null", args[args.IndexOf(Path.Combine(Home, ".netrc")) - 1]);
        Assert.True(args.LastIndexOf(Workspace) > args.IndexOf("/"), "the workspace bind comes after the read-only root");
        Assert.Contains("--share-net", new OsSandbox(Workspace, network: true, home: Home, runtimeDir: "").BwrapArgs(Workspace));
    }

    [Fact]
    public void Seatbelt_DeniesWritesOutsideAndReadsOfSecrets()
    {
        var profile = new OsSandbox(Workspace, network: false, home: Home).SeatbeltProfile();
        Assert.Contains("(deny file-write*)", profile);
        Assert.Contains($"(subpath \"{Workspace}\")", profile);
        Assert.Contains($"(subpath \"{Path.Combine(Home, ".ssh")}\")", profile);
        Assert.Contains("(deny network* (remote ip))", profile);
        Assert.DoesNotContain("deny network", new OsSandbox(Workspace, network: true, home: Home).SeatbeltProfile());
    }

    [Fact]
    public async Task Linux_WritesOnlyInTheWorkspace()
    {
        if (!CanRun) return;
        using var shell = Shell();
        var inside = await shell.RunAsync("echo hi > inside.txt && cat inside.txt");
        Assert.Contains("hi", inside);
        var outside = await shell.RunAsync($"echo no > '{Path.Combine(Outside, "x.txt")}'");
        // /tmp is the sandbox's own, so the outside folder isn't there to write to.
        Assert.StartsWith("[EXIT 1]", outside);
        Assert.False(File.Exists(Path.Combine(Outside, "x.txt")));
    }

    [Fact]
    public async Task Linux_CommandOutlivesTheThreadThatStartedIt()
    {
        if (!CanRun) return;
        using var shell = Shell();
        // .NET starts a process from whichever thread asks, and the thread pool retires idle threads. A parent-death
        // signal (bwrap's --die-with-parent) follows that thread, not the process, so it killed commands at random.
        Task<string>? run = null;
        var starter = new Thread(() => run = shell.RunAsync("sleep 1; exit 3"));
        starter.Start();
        starter.Join();
        Assert.StartsWith("[EXIT 3]", await run!);
    }

    [Fact]
    public async Task Linux_HidesCredentialFiles()
    {
        if (!CanRun) return;
        using var shell = Shell();
        var key = await shell.RunAsync($"cat '{Path.Combine(Home, ".ssh", "id_ed25519")}' ; cat '{Path.Combine(Home, ".netrc")}'; echo done");
        Assert.DoesNotContain("PRIVATE-KEY", key);
        Assert.DoesNotContain("hunter2", key);
        Assert.Contains("done", key);
    }

    [Fact]
    public async Task Linux_HasNoNetworkUnlessAsked()
    {
        if (!CanRun) return;
        using var off = Shell();
        var interfaces = await off.RunAsync("tail -n +3 /proc/net/dev | cut -d: -f1 | tr -d ' '");
        Assert.DoesNotContain("eth", interfaces);
        Assert.Contains("lo", interfaces);
        using var on = Shell(network: true);
        var shared = await on.RunAsync("tail -n +3 /proc/net/dev | wc -l");
        Assert.Matches(@"\d", shared);
    }

    [Fact]
    public async Task Linux_ScriptsRun()
    {
        if (!CanRun) return;
        using var shell = Shell();
        var result = await shell.RunScriptAsync("x=4\necho $((x * 2)) > out.txt\ncat out.txt");
        Assert.Contains("8", result);
    }

    [Fact]
    public async Task Linux_TheRestOfTheDiskIsReadOnly()
    {
        if (!CanRun || AppContext.BaseDirectory.StartsWith(Path.GetTempPath(), StringComparison.Ordinal)) return;
        var probe = Path.Combine(AppContext.BaseDirectory, $"os-sandbox-probe-{Guid.NewGuid():N}");
        try
        {
            using var shell = Shell();
            var result = await shell.RunAsync($"touch '{probe}'");
            Assert.Contains("Read-only file system", result);
            Assert.False(File.Exists(probe));
        }
        finally { File.Delete(probe); }
    }
}
