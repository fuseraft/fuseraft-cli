using fuseraft.Core;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>
/// Tests for <see cref="CodeExecutionPlugin"/> — Docker-backed sandboxed code execution and
/// REPL sessions. The highest-blast-radius untested plugin in the codebase prior to this file
/// (it executes arbitrary agent-authored code), so these deliberately exercise real Docker
/// container runs rather than mocking them out — a passing suite here is evidence the sandbox
/// actually runs code and actually isolates REPL session state, not just that the plumbing
/// compiles. Requires a working `docker` CLI (real Docker Engine or podman-docker compat); the
/// project's dev/CI environment has one.
/// </summary>
[Collection("FuseraftHomeEnv")] // REPL sessions are saved under FUSERAFT_HOME
public sealed class CodeExecutionPluginTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Path.Combine(Path.GetTempPath(), "fuseraft_codeexec_home_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly ContainerOwners _owners;

    public CodeExecutionPluginTests()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
        _owners = new ContainerOwners(Registry, ContainerOwnersTests.Host);
    }

    public void Dispose()
    {
        _owners.Dispose();
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true);
    }

    private string Registry => Path.Combine(_home, "owners");

    // A registry of the test's own: the default one is the process's, under the real ~/.fuseraft.
    private CodeExecutionPlugin NewPlugin() => new(new ProcessContainerCli(), _owners);

    // -----------------------------------------------------------------------
    // CheckDockerAsync
    // -----------------------------------------------------------------------

    [Fact]
    public async Task CheckDockerAsync_DockerAvailable_ReturnsOkWithServerVersion()
    {
        var plugin = NewPlugin();

        var result = await plugin.CheckDockerAsync();

        Assert.StartsWith("[OK]", result);
        Assert.Contains("Docker is available", result);
    }

    // -----------------------------------------------------------------------
    // SandboxRunAsync — validation (no container involved)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SandboxRunAsync_UnsupportedLanguage_ReturnsErrorListingSupportedLanguages()
    {
        var plugin = NewPlugin();

        var result = await plugin.SandboxRunAsync("cobol", "PRINT 'hi'.");

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("Unsupported language 'cobol'", result);
        Assert.Contains("python", result);
    }

    // -----------------------------------------------------------------------
    // SandboxRunAsync — real container execution
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SandboxRunAsync_Python_ExecutesAndReturnsStdout()
    {
        var plugin = NewPlugin();

        var result = await plugin.SandboxRunAsync("python", "print('hello-from-sandbox')", timeoutSeconds: 60);

        Assert.Contains("EXIT CODE: 0", result);
        Assert.Contains("hello-from-sandbox", result);
    }

    [Fact]
    public async Task SandboxRunAsync_PythonRaisesException_ReportsNonZeroExitAndStderr()
    {
        var plugin = NewPlugin();

        var result = await plugin.SandboxRunAsync("python", "raise ValueError('boom')", timeoutSeconds: 60);

        Assert.DoesNotContain("EXIT CODE: 0", result);
        Assert.Contains("STDERR:", result);
        Assert.Contains("ValueError", result);
    }

    [Fact]
    public async Task SandboxRunAsync_NoOutput_ReportsOutputNone()
    {
        var plugin = NewPlugin();

        var result = await plugin.SandboxRunAsync("python", "x = 1 + 1", timeoutSeconds: 60);

        Assert.Contains("EXIT CODE: 0", result);
        Assert.Contains("OUTPUT: (none)", result);
    }

    [Fact]
    public async Task SandboxRunAsync_NetworkAccess_IsBlocked()
    {
        // --network none is a hard security property of the sandbox (see DockerLimits) — a
        // script that tries to reach the network should fail rather than silently succeed.
        var plugin = NewPlugin();

        var result = await plugin.SandboxRunAsync(
            "python",
            "import socket\n" +
            "s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)\n" +
            "s.settimeout(3)\n" +
            "s.connect(('1.1.1.1', 80))\n" +
            "print('reached-network')",
            timeoutSeconds: 30);

        Assert.DoesNotContain("reached-network", result);
    }

    // -----------------------------------------------------------------------
    // REPL session lifecycle — validation
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ReplStartAsync_LanguageWithoutReplSupport_ReturnsError()
    {
        var plugin = NewPlugin();

        var result = await plugin.ReplStartAsync("bash");

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("only supported for python and node", result);
    }

    [Fact]
    public async Task ReplExecAsync_UnknownSessionId_ReturnsError()
    {
        var plugin = NewPlugin();

        var result = await plugin.ReplExecAsync(Guid.NewGuid().ToString("N")[..8], "1 + 1");

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("not found", result);
    }

    [Fact]
    public async Task ReplResetAsync_UnknownSessionId_ReturnsError()
    {
        var plugin = NewPlugin();

        var result = await plugin.ReplResetAsync(Guid.NewGuid().ToString("N")[..8]);

        Assert.StartsWith("[ERROR]", result);
    }

    [Fact]
    public async Task ReplStopAsync_UnknownSessionId_ReturnsError()
    {
        var plugin = NewPlugin();

        var result = await plugin.ReplStopAsync(Guid.NewGuid().ToString("N")[..8]);

        Assert.StartsWith("[ERROR]", result);
    }

    // -----------------------------------------------------------------------
    // REPL session lifecycle — real container execution
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ReplStartAsync_ValidLanguage_ReturnsUsableSessionId()
    {
        var plugin = NewPlugin();

        var start = await plugin.ReplStartAsync("python");
        Assert.StartsWith("[OK]", start);

        var sessionId = ExtractSessionId(start);
        Assert.False(string.IsNullOrWhiteSpace(sessionId));

        // Clean up so this test doesn't leave a dangling session behind.
        await plugin.ReplStopAsync(sessionId);
    }

    [Fact]
    public async Task ReplExecAsync_AccumulatesStateAcrossCalls()
    {
        var plugin = NewPlugin();
        var sessionId = ExtractSessionId(await plugin.ReplStartAsync("python"));

        try
        {
            var first = await plugin.ReplExecAsync(sessionId, "x = 21 * 2", timeoutSeconds: 60);
            // First call defines x but prints nothing new — accumulated-so-far output is
            // suppressed by design, only output strictly after the separator counts.
            Assert.DoesNotContain("42", first);

            var second = await plugin.ReplExecAsync(sessionId, "print(x)", timeoutSeconds: 60);
            Assert.Contains("42", second);
        }
        finally
        {
            await plugin.ReplStopAsync(sessionId);
        }
    }

    [Fact]
    public async Task ReplExecAsync_OnlyReturnsOutputFromTheCurrentCall_NotAccumulatedOutput()
    {
        var plugin = NewPlugin();
        var sessionId = ExtractSessionId(await plugin.ReplStartAsync("python"));

        try
        {
            var first = await plugin.ReplExecAsync(sessionId, "print('turn-one-output')", timeoutSeconds: 60);
            Assert.Contains("turn-one-output", first);

            // Replaying turn one's code happens again internally to rebuild state, but its
            // stdout must stay suppressed — only turn two's own output should come back.
            var second = await plugin.ReplExecAsync(sessionId, "print('turn-two-output')", timeoutSeconds: 60);
            Assert.Contains("turn-two-output", second);
            Assert.DoesNotContain("turn-one-output", second);
        }
        finally
        {
            await plugin.ReplStopAsync(sessionId);
        }
    }

    [Fact]
    public async Task ReplResetAsync_ClearsAccumulatedState()
    {
        var plugin = NewPlugin();
        var sessionId = ExtractSessionId(await plugin.ReplStartAsync("python"));

        try
        {
            await plugin.ReplExecAsync(sessionId, "y = 99", timeoutSeconds: 60);

            var resetResult = await plugin.ReplResetAsync(sessionId);
            Assert.StartsWith("[OK]", resetResult);

            // y is no longer defined after reset — referencing it raises NameError.
            var afterReset = await plugin.ReplExecAsync(sessionId, "print(y)", timeoutSeconds: 60);
            Assert.Contains("NameError", afterReset);
        }
        finally
        {
            await plugin.ReplStopAsync(sessionId);
        }
    }

    [Fact]
    public async Task ReplStopAsync_RemovesSession_SubsequentExecFails()
    {
        var plugin = NewPlugin();
        var sessionId = ExtractSessionId(await plugin.ReplStartAsync("node"));

        var stopResult = await plugin.ReplStopAsync(sessionId);
        Assert.StartsWith("[OK]", stopResult);

        var afterStop = await plugin.ReplExecAsync(sessionId, "1 + 1");
        Assert.StartsWith("[ERROR]", afterStop);
        Assert.Contains("not found", afterStop);
    }

    [Fact]
    public async Task ReplExecAsync_Node_ExecutesAndAccumulatesState()
    {
        var plugin = NewPlugin();
        var sessionId = ExtractSessionId(await plugin.ReplStartAsync("node"));

        try
        {
            await plugin.ReplExecAsync(sessionId, "const greeting = 'hi-from-node';", timeoutSeconds: 60);
            var result = await plugin.ReplExecAsync(sessionId, "console.log(greeting);", timeoutSeconds: 60);

            Assert.Contains("hi-from-node", result);
        }
        finally
        {
            await plugin.ReplStopAsync(sessionId);
        }
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    // Pulls the session ID out of ReplStartAsync's "[OK] ... Session ID : <id>\n..." format.
    private static string ExtractSessionId(string startResult)
    {
        const string marker = "Session ID : ";
        var idx = startResult.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Could not find session ID marker in: {startResult}");
        var afterMarker = startResult[(idx + marker.Length)..];
        var end = afterMarker.IndexOf('\n');
        return (end >= 0 ? afterMarker[..end] : afterMarker).Trim();
    }

    // -----------------------------------------------------------------------
    // Container lifecycle (#425): each call's container is named, labelled with its owner, and removed by name
    // -----------------------------------------------------------------------

    private const string BashImage = "docker.io/library/bash:5.2";

    private CodeExecutionPlugin FakePlugin(FakeContainerCli cli) => new(cli, _owners);

    private static ProcessResult TimedOut(int seconds) => new("started\n", PluginResult.Timeout($"Process exceeded {seconds}s limit."), -1);

    private static string NameIn(IReadOnlyList<string> run) => run[run.ToList().IndexOf("--name") + 1];

    [Fact]
    public async Task EachCall_RunsANamedContainer_LabelledForItsOwner_AndRemovesItByName()
    {
        var cli = new FakeContainerCli("docker");

        var result = await FakePlugin(cli).SandboxRunAsync("python", "print(1)", timeoutSeconds: 30);

        var run = Assert.Single(cli.Of("run"));
        var name = NameIn(run);
        Assert.StartsWith("fuseraft-code-", name);
        Assert.Contains($"{CodeExecutionPlugin.CodeRunLabel}=1", run);
        Assert.Contains($"{ContainerRuntime.OwnerLabel}={_owners.Label}", run);
        Assert.Contains("--init", run);
        Assert.Equal(["timeout", "-s", "KILL", "40", "sh", "-c", "python3 /code/script.py"], run[^7..]);
        Assert.Equal(["rm", "-f", name], Assert.Single(cli.Of("rm")));
        Assert.DoesNotContain("timed out", result);
    }

    [Fact]
    public async Task EveryCall_GetsAContainerNameOfItsOwn()
    {
        var cli = new FakeContainerCli("docker");
        var plugin = FakePlugin(cli);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => plugin.SandboxRunAsync("bash", "true", timeoutSeconds: 30)));

        Assert.Equal(8, cli.Of("run").Select(NameIn).Distinct().Count());
    }

    [Fact]
    public async Task ACallWithoutATimeout_HasNoLimitInsideTheContainer()
    {
        var cli = new FakeContainerCli("docker");

        await FakePlugin(cli).SandboxRunAsync("bash", "true", timeoutSeconds: 0);

        Assert.DoesNotContain("timeout", Assert.Single(cli.Of("run")));
    }

    [Fact]
    public async Task ATimedOutCall_StopsItsContainer_AndSaysSo()
    {
        var cli = new FakeContainerCli("docker") { Respond = a => a[0] == "run" ? TimedOut(5) : null };

        var result = await FakePlugin(cli).SandboxRunAsync("bash", "sleep 300", timeoutSeconds: 5);

        var name = NameIn(Assert.Single(cli.Of("run")));
        Assert.Equal(["rm", "-f", name], Assert.Single(cli.Of("rm")));
        Assert.Contains("[TIMEOUT]", result);
        Assert.Contains($"its container {name} was stopped and removed", result);
        Assert.Contains("started", result);
    }

    [Fact]
    public async Task AContainerThatCantBeRemoved_IsReported_AndItsOwnerKeptForALaterReaper()
    {
        var cli = new FakeContainerCli("docker")
        {
            Respond = a => a[0] switch { "run" => TimedOut(5), "rm" => new("", "Cannot connect to the Docker daemon", 1), _ => null },
        };

        var result = await FakePlugin(cli).SandboxRunAsync("bash", "sleep 300", timeoutSeconds: 5);

        var name = NameIn(Assert.Single(cli.Of("run")));
        Assert.Contains($"couldn't remove the container {name}", result);
        Assert.Contains("Cannot connect to the Docker daemon", result);
        Assert.Contains($"docker rm -f {name}", result);
        Assert.DoesNotContain("was stopped and removed", result);
        _owners.Dispose();
        Assert.True(File.Exists(Path.Combine(Registry, _owners.SelfId, "owner.json")));
    }

    [Fact]
    public async Task AContainerTheRuntimeAlreadyRemoved_CountsAsGone_AndTheOwnerRetires()
    {
        var cli = new FakeContainerCli("docker") { Respond = a => a[0] == "rm" ? new("", "Error response from daemon: No such container: x", 1) : null };

        var result = await FakePlugin(cli).SandboxRunAsync("bash", "true", timeoutSeconds: 30);

        Assert.DoesNotContain("couldn't remove", result);
        _owners.Dispose();
        Assert.False(Directory.Exists(Path.Combine(Registry, _owners.SelfId)));
    }

    [Fact]
    public async Task ACancelledCall_StopsItsContainerBeforeTheCancellationGoesOn()
    {
        using var cts = new CancellationTokenSource();
        var cli = new FakeContainerCli("docker");
        cli.Delay = async (a, ct) =>
        {
            if (a[0] != "run") return;
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FakePlugin(cli).SandboxRunAsync("bash", "sleep 300", 30, cts.Token));

        Assert.Equal(["rm", "-f", NameIn(Assert.Single(cli.Of("run")))], Assert.Single(cli.Of("rm")));
    }

    [Fact]
    public async Task AReplCall_IsStoppedTheSameWay()
    {
        var cli = new FakeContainerCli("docker") { Respond = a => a[0] == "run" ? TimedOut(5) : null };
        var plugin = FakePlugin(cli);
        var id = ExtractSessionId(await plugin.ReplStartAsync("python"));

        await plugin.ReplExecAsync(id, "while True: pass", timeoutSeconds: 5);

        Assert.Equal(["rm", "-f", NameIn(Assert.Single(cli.Of("run")))], Assert.Single(cli.Of("rm")));
    }

    // The ownership rule of #424, not one of code_run's own: only a dead owner of this host's containers go.
    [Fact]
    public async Task TheFirstCall_ReapsACrashedFuserafts_CodeRunContainers_AndOnlyThose()
    {
        var dead = ContainerOwnersTests.NewId();
        ContainerOwnersTests.WriteDeadOwner(Registry, dead);
        using var live = new ContainerOwners(Registry, ContainerOwnersTests.Host);
        var labels = new Dictionary<string, string>
        {
            ["crashed"] = $"2:{dead}:{ContainerOwnersTests.Host}",
            ["running"] = live.Label,
            ["elsewhere"] = $"2:{dead}:{ContainerOwnersTests.OtherHost}",
        };
        var cli = new FakeContainerCli("docker")
        {
            Respond = a => a[0] switch
            {
                "ps" => new(string.Join("\n", labels.Keys) + "\n", "", 0),
                "inspect" when labels.TryGetValue(a[^1], out var label) => new(label + "\n", "", 0),
                _ => null,
            },
        };
        var plugin = FakePlugin(cli);

        await plugin.SandboxRunAsync("bash", "true", timeoutSeconds: 30);
        await plugin.SandboxRunAsync("bash", "true", timeoutSeconds: 30);

        var ps = Assert.Single(cli.Of("ps"));
        Assert.Contains($"label={CodeExecutionPlugin.CodeRunLabel}", ps);
        var removed = cli.Of("rm").Select(a => a[^1]).ToList();
        Assert.Contains("crashed", removed);
        Assert.DoesNotContain("running", removed);
        Assert.DoesNotContain("elsewhere", removed);
    }

    [Fact]
    public async Task WithoutDocker_TheCallFailsWithTheReason_AndALaterCallLooksAgain()
    {
        var cli = new InstallableCli();
        var plugin = new CodeExecutionPlugin(cli, _owners);

        var result = await plugin.SandboxRunAsync("bash", "true", timeoutSeconds: 30);
        Assert.Contains("docker isn't installed", result);
        Assert.Empty(cli.Fake.Of("run"));

        cli.Installed = true;
        Assert.Contains("EXIT CODE: 0", await plugin.SandboxRunAsync("bash", "true", timeoutSeconds: 30));
        Assert.Single(cli.Fake.Of("run"));
    }

    private sealed class InstallableCli : IContainerCli
    {
        public FakeContainerCli Fake { get; } = new("docker");
        public bool Installed { get; set; }
        public bool IsInstalled(string program) => Installed && Fake.IsInstalled(program);
        public Task<ProcessResult> RunAsync(string program, IReadOnlyList<string> args, int timeoutSeconds,
            IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default) =>
            Fake.RunAsync(program, args, timeoutSeconds, environment, cancellationToken);
    }

    // Real runtime: a container is the daemon's (or conmon's), not the client's, so only a real one shows it outliving the client.

    [DockerFact]
    public async Task Real_ATimedOutCall_LeavesNoContainer_AndADecoyRuns()
    {
        await EnsureImageAsync();
        var decoy = await StartDecoyAsync();
        try
        {
            var seen = SeeOwnContainerAsync(TimeSpan.FromSeconds(60));

            var result = await NewPlugin().SandboxRunAsync("bash", "echo started; sleep 300", timeoutSeconds: 8);

            Assert.True(await seen, "the call's container never showed up, so the test proves nothing");
            Assert.Contains("[TIMEOUT]", result);
            Assert.Contains("was stopped and removed", result);
            Assert.Empty(await OwnContainersAsync());
            Assert.Equal("true", await RunningAsync(decoy));
        }
        finally { await DockerAsync("rm", "-f", decoy); }
    }

    [DockerFact]
    public async Task Real_ACancelledCall_LeavesNoContainer_AndADecoyRuns()
    {
        await EnsureImageAsync();
        var decoy = await StartDecoyAsync();
        try
        {
            using var cts = new CancellationTokenSource();
            var seen = SeeOwnContainerAsync(TimeSpan.FromSeconds(60)).ContinueWith(t => { cts.Cancel(); return t.Result; });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => NewPlugin().SandboxRunAsync("bash", "sleep 300", timeoutSeconds: 120, cancellationToken: cts.Token));

            Assert.True(await seen, "the call's container never showed up, so the test proves nothing");
            Assert.Empty(await OwnContainersAsync());
            Assert.Equal("true", await RunningAsync(decoy));
        }
        finally { await DockerAsync("rm", "-f", decoy); }
    }

    // The backstop: a container whose client is lost, and that nothing removes, still stops at its own limit.
    [DockerFact]
    public async Task Real_AContainerNothingStops_EndsAtItsOwnLimit()
    {
        await EnsureImageAsync();
        var script = Path.Combine(_home, "script.sh");
        Directory.CreateDirectory(_home);
        File.WriteAllText(script, "sleep 300");
        var args = CodeExecutionPlugin.RunArgs($"fuseraft-code-{Guid.NewGuid():N}", _owners.Label, $"{script}:/code/script.sh:ro,Z",
            CodeExecutionPlugin.Language("bash"), timeoutSeconds: 1);
        var name = NameIn(args);
        args.Insert(1, "-d");
        try
        {
            var run = await DockerAsync([.. args]);
            Assert.True(run.ExitCode == 0, run.Stderr);

            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until && (await OwnContainersAsync()).Count > 0) await Task.Delay(500);

            Assert.Empty(await OwnContainersAsync());
        }
        finally { await DockerAsync("rm", "-f", name); }
    }

    [DockerFact]
    public async Task Real_ACallThatFinishes_LeavesNoContainer()
    {
        await EnsureImageAsync();

        var result = await NewPlugin().SandboxRunAsync("bash", "echo done", timeoutSeconds: 60);

        Assert.Contains("EXIT CODE: 0", result);
        Assert.Contains("done", result);
        Assert.Empty(await OwnContainersAsync());
    }

    private static Task<ProcessResult> DockerAsync(params string[] args) => ProcessHelper.RunAsync("docker", args, timeoutSeconds: 300);

    private static async Task EnsureImageAsync()
    {
        if ((await DockerAsync("image", "inspect", BashImage)).ExitCode == 0) return;
        var pull = await DockerAsync("pull", BashImage);
        Assert.True(pull.ExitCode == 0, $"couldn't pull {BashImage}: {pull.Stderr}");
    }

    // Started by the test with the same image and command, and no fuseraft label: nothing of fuseraft's may touch it.
    private static async Task<string> StartDecoyAsync()
    {
        var name = $"decoy-{Guid.NewGuid():N}";
        var run = await DockerAsync("run", "-d", "--rm", "--init", "--network", "none", "--name", name, BashImage, "sleep", "300");
        Assert.True(run.ExitCode == 0, $"couldn't start the decoy: {run.Stderr}");
        return name;
    }

    private static async Task<string> RunningAsync(string name) =>
        (await DockerAsync("inspect", "--format", "{{.State.Running}}", name)).Stdout.Trim();

    private async Task<List<string>> OwnContainersAsync()
    {
        var ps = await DockerAsync("ps", "-a", "--filter", $"label={ContainerRuntime.OwnerLabel}={_owners.Label}", "--format", "{{.Names}}");
        Assert.True(ps.ExitCode == 0, ps.Stderr);
        return [.. ps.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    private async Task<bool> SeeOwnContainerAsync(TimeSpan within)
    {
        var until = DateTime.UtcNow + within;
        while (DateTime.UtcNow < until)
        {
            if ((await OwnContainersAsync()).Count > 0) return true;
            await Task.Delay(200);
        }
        return false;
    }
}

/// <summary>A test that needs a docker CLI with a daemon behind it; skipped, with the reason, where there's none.</summary>
internal sealed class DockerFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Missing = new(() =>
    {
        var version = ProcessHelper.RunAsync("docker", ["version", "--format", "{{.Server.Version}}"], timeoutSeconds: 30).GetAwaiter().GetResult();
        return version.ExitCode == 0 ? null : $"No docker CLI with a reachable daemon or podman behind it: {version.Stderr.Trim()}";
    });

    public DockerFactAttribute()
    {
        if (Missing.Value is { } why) Skip = why;
    }
}
