using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using fuseraft.Core;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

/// <summary>
/// Team runs as separate `fuseraft` processes in one project, at the same time, each with its own scripted model:
/// the invariants in docs/concurrency.md checked against the real binary, not a simulation of it.
/// </summary>
[Collection("ProcessWide")]
public sealed class ConcurrentSessionsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(90);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fuseraft-conc-{Guid.NewGuid():N}");
    private readonly string _dir;
    private readonly string _home;
    private readonly string? _homeOverride = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);

    public ConcurrentSessionsTests()
    {
        _dir = Path.Combine(_root, "work");
        _home = Path.Combine(_root, "home");
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
        File.WriteAllText(Path.Combine(_dir, "test.sh"), "echo TESTS_PASSED\n");
        File.WriteAllText(Path.Combine(_dir, "brief.json"), JsonSerializer.Serialize(new
        {
            acceptance_criteria = new object[] { new { criterion = "it passes", test_command = "sh test.sh", expected_output_contains = "TESTS_PASSED" } },
        }));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _homeOverride);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // #413: run B runs and passes the test while run A, started first, never does. A's gate must block on its own
    // missing evidence; before sessions owned their records, it passed on B's.
    [Fact]
    public async Task TwoRunsInOneProject_EachGateSeesOnlyItsOwnEvidence()
    {
        using var aAtDeveloper = new ManualResetEventSlim();
        using var bFinished = new ManualResetEventSlim();
        string? correction = null;
        await using var modelA = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            if (Blocked(req) is { } blocked)
            {
                correction ??= blocked;
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" });
            }
            aAtDeveloper.Set();
            bFinished.Wait(Wait);
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        await using var modelB = new ScriptedLlmServer(TestsThenDone);
        WriteTeam("a", modelA.Endpoint);
        WriteTeam("b", modelB.Endpoint);

        var runA = Start("a");
        Assert.True(aAtDeveloper.Wait(Wait), "run A never reached its Developer");
        var runB = Start("b");
        var (exitB, outB) = await FinishAsync(runB);
        bFinished.Set();
        var (_, outA) = await FinishAsync(runA);

        Assert.True(exitB == 0, outB);
        Assert.True(correction is not null, $"run A's gate passed on run B's evidence:\n{outA}");
        Assert.Contains("not been verified", correction);

        // Each session's change log is its own file and holds only its own entries; B's test run is in B's alone.
        var logs = SessionFiles("changes.json");
        Assert.Equal(2, logs.Count);
        foreach (var (session, path) in logs)
            Assert.All(Read<ChangeLog>(path).Entries, e => Assert.Equal(session, e.SessionId));
        Assert.Single(logs, l => Read<ChangeLog>(l.Path).Entries.Any(e => e.CommandsRun.Any(c => c.Command == "sh test.sh")));
        Assert.False(File.Exists(FuseraftPaths.ExpandProjectPaths(FuseraftPaths.LegacyChanges, Slug)), "a run wrote the pre-v1.65.0 project-wide change log");
    }

    // #418: while a run drives a session, `run --resume` of the same session in another process is refused before it
    // reads or writes anything of it, naming the process that holds it.
    [Fact]
    public async Task ResumingASessionThatIsRunning_IsRefused_NamingItsOwner()
    {
        using var atDeveloper = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var model = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            atDeveloper.Set();
            release.Wait(Wait);
            return TestsThenDone(req);
        });
        WriteTeam("a", model.Endpoint);

        var running = Start("a");
        Assert.True(atDeveloper.Wait(Wait), "the run never reached its Developer");
        var (session, _) = Assert.Single(SessionFiles("owner.json"));
        var changesBefore = File.ReadAllText(SessionFile(session, "changes.json"));

        var (exit, output) = await FinishAsync(Start("a", resume: session));

        Assert.NotEqual(0, exit);
        Assert.Contains("already running", output);
        Assert.Contains($"process {running.Id}", output);
        Assert.Equal(changesBefore, File.ReadAllText(SessionFile(session, "changes.json")));

        release.Set();
        var (runExit, runOutput) = await FinishAsync(running);
        Assert.True(runExit == 0, runOutput);
        Assert.False(SessionLease.IsHeld(session, Slug));
    }

    // A run killed outright (no chance to clean up) leaves nothing that holds the session or can't be read: the
    // operating system released its lease, and a resume finishes the work.
    [Fact]
    public async Task ARunKilledMidTurn_CanBeResumed_AndItsRecordsStillParse()
    {
        Process? running = null;
        await using var killing = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            if (req.ToolResults == 0) return ScriptedLlmServer.Turn.Call("shell_run", new { command = "sh test.sh" });
            Signal(running!, "KILL");
            return ScriptedLlmServer.Turn.Say("Gone.");
        });
        WriteTeam("a", killing.Endpoint);
        running = Start("a");
        await FinishAsync(running);
        var (session, _) = Assert.Single(SessionFiles("changes.json"));

        Assert.False(SessionLease.IsHeld(session, Slug));
        foreach (var file in new[] { "changes.json", "evidence.json" })
            if (File.Exists(SessionFile(session, file)))
                Assert.NotNull(JsonDocument.Parse(File.ReadAllText(SessionFile(session, file))));

        await using var resumed = new ScriptedLlmServer(TestsThenDone);
        WriteTeam("a", resumed.Endpoint);
        var (exit, output) = await FinishAsync(Start("a", resume: session));
        Assert.True(exit == 0, output);
    }

    // Resumes of one session started together: the lease lets exactly one of them drive it. The winner is held inside
    // its first model call until every other has exited, so none can slip in after it finishes.
    [Fact]
    public async Task ResumesStartedTogether_OnlyOneDrivesTheSession()
    {
        Process? running = null;
        await using var killing = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            Signal(running!, "KILL");
            return ScriptedLlmServer.Turn.Say("Gone.");
        });
        WriteTeam("a", killing.Endpoint);
        running = Start("a");
        await FinishAsync(running);
        var (session, _) = Assert.Single(SessionFiles("changes.json"));

        var inModel = 0;
        using var release = new ManualResetEventSlim();
        await using var model = new ScriptedLlmServer(req =>
        {
            Interlocked.Increment(ref inModel);
            try { release.Wait(Wait); return TestsThenDone(req); }
            finally { Interlocked.Decrement(ref inModel); }
        });
        WriteTeam("a", model.Endpoint);
        var resumes = Enumerable.Range(0, 4).Select(_ => Start("a", resume: session)).ToList();
        var finishing = resumes.Select(FinishAsync).ToList();

        var refused = new List<string>();
        while (refused.Count < 3)
        {
            var done = await Task.WhenAny(finishing).WaitAsync(Wait);
            finishing.Remove(done);
            var (exit, output) = await done;
            Assert.True(exit != 0, $"a resume finished while another drove the session:\n{output}");
            Assert.Contains("already running", output);
            refused.Add(output);
        }
        var winner = Assert.Single(finishing);
        var deadline = DateTime.UtcNow + Wait;
        while (Volatile.Read(ref inModel) == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(1, Volatile.Read(ref inModel));

        release.Set();
        var (winnerExit, winnerOutput) = await winner;
        Assert.True(winnerExit == 0, winnerOutput);
        Assert.False(SessionLease.IsHeld(session, Slug));
    }

    // Several runs at once in one project, each running its own command: every one finishes, and no run's records
    // hold another's entries or lost its own.
    [Fact]
    public async Task ManyRunsAtOnce_KeepSeparateCompleteRecords()
    {
        const int runs = 4;
        var models = Enumerable.Range(0, runs).Select(_ => new ScriptedLlmServer(TestsThenDone)).ToList();
        try
        {
            for (var i = 0; i < runs; i++) WriteTeam($"r{i}", models[i].Endpoint);
            var results = await Task.WhenAll(Enumerable.Range(0, runs).Select(i => FinishAsync(Start($"r{i}"))));

            Assert.All(results, r => Assert.True(r.Exit == 0, r.Output));
            var logs = SessionFiles("changes.json");
            Assert.Equal(runs, logs.Count);
            foreach (var (session, path) in logs)
            {
                var entries = Read<ChangeLog>(path).Entries;
                Assert.All(entries, e => Assert.Equal(session, e.SessionId));
                Assert.Contains(entries, e => e.CommandsRun.Any(c => c.Command == "sh test.sh" && c.Succeeded));
            }
            var index = Read<Dictionary<string, JsonElement>>(Path.Combine(FuseraftPaths.GlobalSessions, "index.json"));
            Assert.Equal(runs, index.Count);
        }
        finally
        {
            foreach (var m in models) await m.DisposeAsync();
        }
    }

    private string Slug => FuseraftPaths.ProjectSlug(_dir);

    private string SessionFile(string session, string name) =>
        Path.Combine(FuseraftPaths.GlobalProjectSessions(Slug), session, name);

    private List<(string Session, string Path)> SessionFiles(string name) =>
        Directory.Exists(FuseraftPaths.GlobalProjectSessions(Slug))
            ? [.. Directory.GetDirectories(FuseraftPaths.GlobalProjectSessions(Slug))
                .Select(d => (Path.GetFileName(d), Path.Combine(d, name))).Where(f => File.Exists(f.Item2))]
            : [];

    private static T Read<T>(string path) where T : new() =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new T();

    private static string? Blocked(ScriptedLlmServer.Request req) =>
        req.Messages.Select(m => m?["role"]?.GetValue<string>() == "user" ? m["content"]?.ToString() : null)
            .LastOrDefault(c => c is not null && c.Contains("acceptance criteria have not been verified", StringComparison.Ordinal));

    // A Developer that runs the test, then hands off; a Planner that sends it to build.
    private static ScriptedLlmServer.Turn TestsThenDone(ScriptedLlmServer.Request req) =>
        req.SystemMentions("AGENT_PLANNER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." })
        : !req.Saw("TESTS_PASSED") ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "sh test.sh" })
        : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });

    private void WriteTeam(string name, string endpoint) =>
        File.WriteAllText(Path.Combine(_dir, $"team-{name}.yaml"), $$"""
            team: Concurrent {{name}}
            models:
              scripted:
                modelId: scripted
                provider: openai
                endpoint: {{endpoint}}
                apiKey: test-key
            artifacts:
              brief: { path: brief.json }
            agents:
              Planner:
                model: scripted
                instructions: AGENT_PLANNER. Plan.
              Developer:
                model: scripted
                tools: [Shell, FileSystem]
                instructions: AGENT_DEVELOPER. Build.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Developer
                    name: build
                Developer:
                  - to: end
                    name: done
                    requires: [ { acceptanceCriteriaPassed: brief } ]
                  - to: end
                    name: replan
            limits:
              maxTurns: 12
            security:
              fileSystemSandboxPath: {{_dir}}
            """);

    // `fuseraft run` as its own process, with only the variables it needs: the test's home, a path and the runtime.
    private Process Start(string team, string? resume = null)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "fuseraft"))
        {
            WorkingDirectory = _dir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in resume is null ? ["run", "Add a flag."] : new[] { "run", "--resume", resume })
            start.ArgumentList.Add(arg);
        foreach (var arg in new[] { "-c", Path.Combine(_dir, $"team-{team}.yaml"), "--no-banner", "--json" })
            start.ArgumentList.Add(arg);
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        start.Environment["HOME"] = _home;
        start.Environment[FuseraftPaths.HomeOverrideEnvVar] = _home;
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host)
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(host);
        else if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
            start.Environment["DOTNET_ROOT"] = root;
        var process = Process.Start(start)!;
        process.StandardInput.Close();
        return process;
    }

    private static async Task<(int Exit, string Output)> FinishAsync(Process process)
    {
        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(Wait);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await stdout + "\n" + await stderr);
        }
    }

    private static void Signal(Process process, string signal)
    {
        using (var kill = Process.Start("kill", [$"-{signal}", process.Id.ToString(CultureInfo.InvariantCulture)]))
            kill.WaitForExit();
        process.WaitForExit(30_000);
    }
}
