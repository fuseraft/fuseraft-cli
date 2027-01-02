using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli;
using fuseraft.Cli.Serve;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary><see cref="ServeA2ACallers"/> and <see cref="ServeA2AWorkspace"/>, with a fake container CLI and fake containers.</summary>
public sealed class ServeA2ACallersTests : IAsyncLifetime
{
    private const string Alice = "alice-token-0123456789";
    private const string Bob   = "bob-token-0123456789ab";

    private readonly string _dir = Directory.CreateTempSubdirectory("fuseraft-callers-").FullName;
    private readonly FakeContainerCli _cli = new("podman");
    private readonly FakeContainers _containers = new();
    private readonly List<string> _notices = [];
    private ContainerOwners? _ownersField;
    private ContainerOwners _owners => _ownersField ??= new ContainerOwners(Path.Combine(_dir, "owners"), ContainerOwnersTests.Host);
    private ServeA2ACallers? _callers;
    private WebApplication? _app;

    private string Project => Path.Combine(_dir, "project");
    private string Root => Path.Combine(_dir, "callers");
    private string Tokens => Path.Combine(_dir, "tokens");
    private string Team => Path.Combine(Project, "team.yaml");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Project);
        Git("init", "--quiet", "-b", "main");
        WriteTeam();
        File.WriteAllText(Path.Combine(Project, "README.md"), "hello");
        Git("add", "README.md");
        Git("-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "first");
        WriteTokens($"alice {Alice}", $"bob {Bob}");
        // Each container is published at a port of its own, which FakeContainers answers on.
        _cli.Respond = args => args[0] switch
        {
            "port"    => new ProcessResult($"127.0.0.1:{_containers.PortOf(args[1])}\n", "", 0),
            "inspect" => new ProcessResult("true\n", "", 0),
            _         => null,
        };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_callers is not null) await _callers.DisposeAsync();
        if (_app is not null) await _app.DisposeAsync();
        _ownersField?.Dispose();
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task EachCaller_GetsAContainerOfItsOwn_StartedOnce()
    {
        if (!OperatingSystem.IsLinux()) return;
        await StartAsync();

        await Task.WhenAll(CallAsync(Alice), CallAsync(Alice), CallAsync(Bob));
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(Alice)).Status);

        var runs = _cli.Of("run");
        Assert.Equal(2, runs.Count);
        Assert.Equal(2, runs.Select(r => Mount(r, "/work")).Distinct().Count());
        Assert.Equal(2, runs.Select(r => Mount(r, "/home/fuseraft")).Distinct().Count());
        Assert.Equal(2, _containers.Calls.Select(c => c.Port).Distinct().Count());
        Assert.Equal(2, _containers.Calls.Select(c => c.Authorization).Distinct().Count());
        // The caller's own token stays with the daemon.
        Assert.DoesNotContain(_containers.Calls, c => c.Authorization!.Contains(Alice) || c.Authorization.Contains(Bob));
    }

    [Fact]
    public async Task AContainer_IsGivenNothingElseOfThisMachine()
    {
        if (!OperatingSystem.IsLinux()) return;
        await StartAsync();
        await CallAsync(Alice);

        var run = Assert.Single(_cli.Of("run"));
        var mounts = run.Where((_, i) => i > 0 && run[i - 1] == "--mount").ToList();
        Assert.Equal(6, mounts.Count);
        Assert.Equal(2, mounts.Count(m => !m.EndsWith(",readonly")));
        Assert.DoesNotContain(mounts, m => m.Contains($"source={Project},"));
        Assert.Contains("no-new-privileges", run);
        Assert.Equal("ALL", run[run.IndexOf("--cap-drop") + 1]);
        Assert.StartsWith("127.0.0.1::", run[run.IndexOf("-p") + 1]);
        Assert.Equal("deny", run[run.IndexOf("--unattended-policy") + 1]);
        // Secrets go by name, so no process list shows one.
        Assert.Contains(ServeA2AHost.TokenVariable, run);
        Assert.DoesNotContain(run, a => a.StartsWith(ServeA2AHost.TokenVariable + "="));

        var config = Mount(run, "/fuseraft/config");
        Assert.Equal([".settings.json", "team.yaml"], Directory.GetFiles(config).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task AContainer_GetsAPlaceholder_NeverTheKey()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (variable, secret) = ($"FT_{Guid.NewGuid():N}", $"sk-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable(variable, secret);
        try
        {
            WriteTeam(key: variable);
            await StartAsync();
            await CallAsync(Alice);
            await CallAsync(Bob);

            Assert.DoesNotContain(_cli.Calls, c => c.Args.Any(a => a.Contains(secret)));
            Assert.DoesNotContain(_cli.Environments, e => e.Values.Any(v => v.Contains(secret)));
            var given = _cli.Of("run").Select(r => r.Single(a => a.StartsWith(variable + "="))).ToList();
            Assert.All(given, g => Assert.StartsWith(variable + "=fuseraft-key-", g));
            Assert.Equal(2, given.Distinct().Count());
            Assert.DoesNotContain(Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains(secret));

            await _callers!.DisposeAsync();
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_dir, "run")));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public async Task AContainerThatCouldntBeRemoved_LeavesItsOwnerForTheNextDaemonToReap()
    {
        if (!OperatingSystem.IsLinux()) return;
        await StartAsync();
        await CallAsync(Alice);
        var respond = _cli.Respond;
        _cli.Respond = args => args[0] == "rm" ? new ProcessResult("", "device busy", 1) : respond(args);

        await _callers!.DisposeAsync();
        _owners.Dispose();

        Assert.True(File.Exists(Path.Combine(_dir, "owners", _owners.SelfId, "owner.json")));
    }

    [Fact]
    public async Task ADaemonThatRemovedItsContainers_RetiresItsOwner()
    {
        if (!OperatingSystem.IsLinux()) return;
        await StartAsync();
        await CallAsync(Alice);

        await _callers!.DisposeAsync();
        _owners.Dispose();

        Assert.False(Directory.Exists(Path.Combine(_dir, "owners", _owners.SelfId)));
    }

    [Fact]
    public async Task ARevokedToken_StopsItsContainer_AndNoOther()
    {
        if (!OperatingSystem.IsLinux()) return;
        ServeA2ACallers.SweepInterval = TimeSpan.FromMilliseconds(20);
        await StartAsync();
        await CallAsync(Alice);
        var alice = NameOf(_cli.Of("run")[0]);
        await CallAsync(Bob);

        WriteTokens($"bob {Bob}");
        File.SetLastWriteTimeUtc(Tokens, DateTime.UtcNow.AddSeconds(5));

        await UntilAsync(() => _cli.Of("rm").Count > 0);
        Assert.Contains(alice, Assert.Single(_cli.Of("rm")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(Alice)).Status);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(Bob)).Status);
        Assert.Equal(2, _cli.Of("run").Count);
    }

    [Fact]
    public async Task AContainerThatDied_IsReplacedOnTheNextCall()
    {
        if (!OperatingSystem.IsLinux()) return;
        await StartAsync();
        await CallAsync(Alice);
        _containers.Kill(NameOf(_cli.Of("run")[0]));

        Assert.Equal(HttpStatusCode.OK, (await CallAsync(Alice)).Status);

        Assert.Equal(2, _cli.Of("run").Count);
        Assert.Equal(Mount(_cli.Of("run")[0], "/work"), Mount(_cli.Of("run")[1], "/work"));
    }

    [Fact]
    public async Task AContainerNotListeningYet_IsWaitedFor()
    {
        if (!OperatingSystem.IsLinux()) return;
        _containers.DropFirst = 3;
        await StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await CallAsync(Alice)).Status);
        Assert.Single(_cli.Of("run"));
    }

    [Fact]
    public async Task AContainerThatCantStart_FailsTheCall_AndTheNextTriesAgain()
    {
        if (!OperatingSystem.IsLinux()) return;
        await StartAsync();
        var respond = _cli.Respond;
        _cli.Respond = args => args[0] == "run" ? new ProcessResult("", "secret host detail", 125) : respond(args);

        var (status, body) = await CallAsync(Alice);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.DoesNotContain("secret host detail", body);
        lock (_notices) Assert.Contains(_notices, n => n.Contains("secret host detail"));
        _cli.Respond = respond;
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(Alice)).Status);
    }

    [Fact]
    public async Task StoppingTheDaemon_RemovesEveryContainer()
    {
        if (!OperatingSystem.IsLinux()) return;
        await StartAsync();
        await CallAsync(Alice);
        await CallAsync(Bob);

        await _callers!.DisposeAsync();

        Assert.Equal(_cli.Of("run").Select(NameOf).Order(), _cli.Of("rm").Select(a => a[^1]).Order());
    }

    [Fact]
    public async Task Staging_CopiesTheCurrentBranchAndTheAgentFiles_AndNothingElse()
    {
        Git("branch", "private");
        File.WriteAllText(Path.Combine(Project, ".env"), "SECRET=1");
        Directory.CreateDirectory(Path.Combine(Project, "agents"));
        File.WriteAllText(Path.Combine(Project, "agents", "helper.md"), "---\nmodel:\n  modelId: m\n  endpoint: https://models.example/v1\n---\nhelp");
        File.WriteAllText(Team, "team: t\nagents:\n  Helper: agents/helper.md\nflow:\n  start: Helper\n  steps:\n    Helper:\n      - to: end\n");
        var folder = Path.Combine(_dir, "stage");

        var workspace = await WorkspaceAsync();
        await workspace.StageAsync(folder);
        await workspace.StageAsync(folder);

        Assert.Equal(["agents/helper.md", "team.yaml"],
            Directory.GetFiles(Path.Combine(folder, "config"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(Path.Combine(folder, "config"), f).Replace('\\', '/')).Order());
        Assert.Equal("main", Run(Path.Combine(folder, "project.git"), "branch", "--format=%(refname:short)").Trim());
    }

    [Fact]
    public async Task TheStartScript_ClonesOnce_ThenTakesNewCommitsOnlyWhenNothingWouldBeLost()
    {
        if (!OperatingSystem.IsLinux()) return;
        var work = Path.Combine(_dir, "stage", "work");
        Directory.CreateDirectory(work);
        var workspace = await WorkspaceAsync();

        await ScriptAsync(workspace);
        Assert.True(File.Exists(Path.Combine(work, "README.md")));

        File.WriteAllText(Path.Combine(work, "scratch.txt"), "untracked, so a fast-forward can't lose it");
        Commit("second.txt");
        await ScriptAsync(workspace);
        Assert.True(File.Exists(Path.Combine(work, "second.txt")));

        File.WriteAllText(Path.Combine(work, "README.md"), "the caller's change");
        Commit("third.txt");
        await ScriptAsync(workspace);
        Assert.False(File.Exists(Path.Combine(work, "third.txt")));
        Assert.Equal("the caller's change", File.ReadAllText(Path.Combine(work, "README.md")));
    }

    [Theory]
    [InlineData("security:\n  shellContainer: {}\n", "shellContainer")]
    [InlineData("security:\n  fileSystemSandboxPath: /srv/project\n", "Make it relative")]
    public async Task ATeamThatCantRunInAContainer_IsRefused(string extra, string expected)
    {
        WriteTeam(extra: extra);

        Assert.Contains(expected, (await Assert.ThrowsAsync<InvalidOperationException>(WorkspaceAsync)).Message);
    }

    [Fact]
    public async Task AModelOnLocalhost_IsRefused()
    {
        WriteTeam(endpoint: "http://localhost:11434/v1");

        Assert.Contains("can't reach", (await Assert.ThrowsAsync<InvalidOperationException>(WorkspaceAsync)).Message);
    }

    [Fact]
    public async Task AProjectOutsideGit_IsRefused()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "plain")).FullName;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ServeA2AWorkspace.CreateAsync(Team, Config(), null, elsewhere));

        Assert.Contains("isn't a git repository", ex.Message);
    }

    [Fact]
    public async Task ADaemonsLogs_GoToTheFuseraftFolder_NotOneNamedTildeInTheProject()
    {
        WriteTeam(key: "FT_UNSET");

        var (config, _) = await OrchestratorConfigLoader.LoadAndExpandConfig(Team, NullLoggerFactory.Instance, sessionId: null, noReplan: false, default);

        string?[] paths = [config.ChangeTracking?.Path, config.ChangeTracking?.IntentLogPath, config.Events?.Path, config.EvidenceStore?.Path, config.Validation?.ChangeLogPath];
        Assert.NotNull(config.ChangeTracking);
        // Each keeps {session_id}, so every task writes its own session's files, never a shared "default" one.
        Assert.All(paths.OfType<string>(), p =>
        {
            Assert.True(Path.IsPathRooted(p), p);
            Assert.Contains("{session_id}", p);
            Assert.DoesNotContain("{project_slug}", p);
            Assert.DoesNotContain("/default/", p.Replace('\\', '/'));
        });
    }

    [Fact]
    public void Validate_IsolationNeedsTokens() =>
        Assert.Contains("--a2a-isolate", ServeA2AHost.Validate(new ServeA2AOptions("localhost", 5000, null, [], Isolation: new ServeA2AIsolation("img"))));

    private async Task StartAsync()
    {
        var options = new ServeA2AOptions("127.0.0.1", 0, null, [], TokensFile: Tokens, Isolation: new ServeA2AIsolation("img:1"));
        var tokens  = options.CreateTokens();
        _callers = await ServeA2ACallers.CreateAsync(await WorkspaceAsync(), options.Isolation!, tokens, ["Helper"], Root,
            unattendedAllow: false, NullLogger.Instance, n => { lock (_notices) _notices.Add(n); }, _cli, _containers, runRoot: Path.Combine(_dir, "run"),
            owners: _owners);
        _app = ServeA2AHost.Build(options, tokens, Config().Agents, _callers);
        await _app.StartAsync();
    }

    private async Task<(HttpStatusCode Status, string Body)> CallAsync(string token)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, _app!.Urls.First().TrimEnd('/') + "/Helper") { Content = new StringContent("{}") };
        request.Headers.Add("Authorization", "Bearer " + token);
        using var response = await http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private OrchestrationConfig Config() => OrchestratorConfigLoader.LoadConfig(Team);

    private Task<ServeA2AWorkspace> WorkspaceAsync() => ServeA2AWorkspace.CreateAsync(Team, Config(), null, Project);

    private void WriteTeam(string endpoint = "https://models.example/v1", string key = "", string instructions = "help", string extra = "") =>
        File.WriteAllText(Team,
            $"team: t\nagents:\n  Helper:\n    instructions: \"{instructions}\"\n    model:\n      modelId: m\n      endpoint: {endpoint}\n" +
            (key.Length > 0 ? $"      apiKeyEnvVar: {key}\n" : "") +
            "flow:\n  start: Helper\n  steps:\n    Helper:\n      - to: end\n" + extra);

    private void WriteTokens(params string[] lines)
    {
        File.WriteAllLines(Tokens, lines);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Tokens, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    // The real script, with the container's paths pointed at the staged folder.
    private async Task ScriptAsync(ServeA2AWorkspace workspace)
    {
        var stage = Path.Combine(_dir, "stage");
        await workspace.StageAsync(stage);
        File.WriteAllText(Path.Combine(stage, "config", ".settings.json"), "{}");
        var script = ServeA2ACallers.StartScript
            .Replace("/fuseraft/", stage + "/").Replace("/work", stage + "/work");
        var result = await ProcessHelper.RunAsync("sh", ["-c", script, "x", "true"], timeoutSeconds: 60, extraEnvironment: new Dictionary<string, string>
        {
            ["HOME"] = Path.Combine(stage, "home"), ["FUSERAFT_CALLER"] = "alice", ["FUSERAFT_SUBFOLDER"] = "",
        });
        Assert.True(result.ExitCode == 0, result.Stderr);
    }

    private void Commit(string file)
    {
        File.WriteAllText(Path.Combine(Project, file), file);
        Git("add", file);
        Git("-c", "commit.gpgsign=false", "commit", "--quiet", "-m", file);
    }

    private void Git(params string[] args) => Run(Project, args);

    private static string Run(string directory, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@example.com" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
        return output;
    }

    private static string NameOf(List<string> run) => run[run.IndexOf("--name") + 1];

    private static string Mount(List<string> run, string target) =>
        run.Single(a => a.StartsWith("type=bind") && a.Split(',').Contains("target=" + target)).Split(',')[1]["source=".Length..];

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    /// <summary>Answers for every container that was started, by the port it was "published" at.</summary>
    private sealed class FakeContainers : HttpMessageHandler
    {
        private readonly Dictionary<string, int> _ports = [];
        private readonly HashSet<int> _dead = [];
        private readonly List<(int Port, string? Authorization)> _calls = [];

        public List<(int Port, string? Authorization)> Calls { get { lock (_ports) return [.. _calls]; } }

        /// <summary>How many requests to drop the way a port forwarder does while nothing in the container listens.</summary>
        public int DropFirst { get; set; }

        public int PortOf(string name)
        {
            lock (_ports) return _ports.TryGetValue(name, out var port) ? port : _ports[name] = 40000 + _ports.Count;
        }

        public void Kill(string name) { lock (_ports) _dead.Add(_ports[name]); }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var port = request.RequestUri!.Port;
            lock (_ports)
            {
                if (DropFirst-- > 0) throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.NotConnected);
                if (_dead.Contains(port)) throw new HttpRequestException(HttpRequestError.ConnectionError, "refused");
                if (request.Method == HttpMethod.Post) _calls.Add((port, request.Headers.Authorization?.ToString()));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("pong") });
        }
    }
}
