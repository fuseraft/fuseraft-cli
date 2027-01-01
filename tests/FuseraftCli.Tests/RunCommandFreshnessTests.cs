using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli.Commands;
using fuseraft.Core;
using fuseraft.Infrastructure.Memory;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>Tests that change the process's working directory or its <c>FUSERAFT_HOME</c>, and so run alone.</summary>
[CollectionDefinition("ProcessWide", DisableParallelization = true)]
public sealed class ProcessWideCollection;

/// <summary>
/// Verification freshness through <see cref="RunCommand"/> itself: the team file is loaded and compiled, the
/// orchestrator comes from <c>OrchestratorBuilder</c>, and runs, checkpoints and resumes are the ones `fuseraft run`
/// makes. Only the model is scripted.
/// </summary>
[Collection("ProcessWide")]
public sealed class RunCommandFreshnessTests : IDisposable
{
    private readonly string _cwd = Directory.GetCurrentDirectory();
    private readonly string? _home = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fuseraft-run-{Guid.NewGuid():N}");
    private readonly string _dir;
    private readonly string _shared;

    public RunCommandFreshnessTests()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_root, "home"));
        _dir = Path.Combine(_root, "work");
        _shared = Path.Combine(_root, "shared");
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        Directory.CreateDirectory(Path.Combine(_dir, "docs"));
        Directory.CreateDirectory(_shared);
        File.WriteAllText(Path.Combine(_dir, "src", "calc.sh"), "echo 4\n");
        File.WriteAllText(Path.Combine(_dir, "src", "extra.sh"), "echo extra\n");
        File.WriteAllText(Path.Combine(_dir, "docs", "notes.md"), "notes\n");
        File.WriteAllText(Path.Combine(_shared, "lib.sh"), "echo lib\n");
        File.WriteAllText(Path.Combine(_dir, "test.sh"), "out=$(sh src/calc.sh)\necho \"got $out\"\n[ \"$out\" = 4 ] && echo TESTS_PASSED\n");
        File.WriteAllText(Path.Combine(_dir, "bigtest.sh"), "truncate -s 300M src/big.bin\nsh test.sh\n");
        File.WriteAllText(Path.Combine(_dir, "slowtest.sh"), "out=$(sh src/calc.sh)\nsleep 2\n[ \"$out\" = 4 ] && echo TESTS_PASSED\n");
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_cwd);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // Each gate decides alike through the real run: a pass goes stale when a file it depends on changes after it ran,
    // by any means (a shell command, a process outside fuseraft, while the run was stopped), and holds through an
    // unrelated change or a genuine revert. `dependsOn` is relative to the work folder unless rooted; {shared} is a
    // folder outside it. The modes: "stopped" stops the run after the passing turn is saved, makes the change while
    // nothing runs, and resumes with --resume; "parallel" runs the test in one branch while the other edits.
    [Theory]
    [InlineData("depChangedByShell", "command", "src/**", "changed after it ran")]
    [InlineData("depChangedByShell", "report", "src/**", "changed after it ran")]
    [InlineData("depChangedByShell", "acceptance", "src/**", "changed after it ran")]
    [InlineData("unrelatedChange", "command", "src/**", null)]
    [InlineData("unrelatedChange", "report", "src/**", null)]
    [InlineData("unrelatedChange", "acceptance", "src/**", null)]
    [InlineData("revert", "command", "src/**", null)]
    [InlineData("revert", "report", "src/**", null)]
    [InlineData("revert", "acceptance", "src/**", null)]
    [InlineData("shellCreated", "command", "src/**", "changed after it ran")]
    [InlineData("shellCreated", "report", "src/**", "changed after it ran")]
    [InlineData("shellCreated", "acceptance", "src/**", "changed after it ran")]
    [InlineData("shellDeleted", "command", "src/*.sh", "changed after it ran")]
    [InlineData("changedBeforeGate", "command", "src/**", "changed after it ran")]
    [InlineData("changedBeforeGate", "report", "src/**", "changed after it ran")]
    [InlineData("changedBeforeGate", "acceptance", "src/**", "changed after it ran")]
    [InlineData("changedWhileStopped", "command", "src/**", "changed after it ran")]
    [InlineData("changedWhileStopped", "report", "src/**", "changed after it ran")]
    [InlineData("changedWhileStopped", "acceptance", "src/**", "changed after it ran")]
    [InlineData("nothingWhileStopped", "command", "src/**", null)]
    [InlineData("nothingWhileStopped", "acceptance", "src/**", null)]
    [InlineData("compactedThenChanged", "command", "src/**", "changed after it ran")]
    [InlineData("compactedThenChanged", "report", "src/**", "changed after it ran")]
    [InlineData("compactedThenChanged", "acceptance", "src/**", "changed after it ran")]
    [InlineData("compactedThenUnrelated", "command", "src/**", null)]
    [InlineData("compactedThenUnrelated", "acceptance", "src/**", null)]
    [InlineData("branchEditsDuringRun", "command", "src/**", "changed while it ran")]
    [InlineData("branchEditsDuringRun", "report", "src/**", "changed while it ran")]
    [InlineData("branchEditsDuringRun", "acceptance", "src/**", "changed while it ran")]
    [InlineData("branchEditsUnrelated", "command", "src/**", null)]
    [InlineData("branchEditsUnrelated", "acceptance", "src/**", null)]
    [InlineData("depChangedByShell", "command", "{dir}/src/calc.sh", "changed after it ran")]
    [InlineData("unrelatedChange", "command", "{dir}/src/calc.sh", null)]
    [InlineData("outsideChanged", "command", "{shared}/**", "changed after it ran")]
    [InlineData("outsideChanged", "acceptance", "{shared}/**", "is outside the work folder")]
    [InlineData("depChangedByShell", "command", "gen/**", "matches no file")]
    [InlineData("depChangedByShell", "acceptance", "gen/**", "matches no file")]
    [InlineData("unrelatedChange", "command", "src/*.sh|docs/*.md", "changed after it ran")]
    // A file swapped with its size and timestamp kept, as `touch -d` or `rsync -t` leave it, is hashed again: a hash
    // remembered from the timestamp would record the swapped-out content, which a swap back would then match.
    [InlineData("touchReplay", "command", "src/**", "changed after it ran")]
    [InlineData("touchReplay", "acceptance", "src/**", "changed after it ran")]
    // A file too large to hash leaves its glob without a state, whether it grows past the limit during the run or after.
    [InlineData("growsPastLimitDuringRun", "command", "src/**", "couldn't be checked when it ran")]
    [InlineData("growsPastLimitAfterRun", "command", "src/**", "can't be checked now")]
    // A team with no dependsOn keeps the rule it had: only a change fuseraft saw counts, and a file no tool opened
    // isn't one.
    [InlineData("depChangedByShell", "command", null, null)]
    [InlineData("seenThenChangedByShell", "command", null, "changed after it ran")]
    [InlineData("seenThenChangedByShell", "acceptance", null, "changed after it ran")]
    public async Task ARun_EnforcesFreshness(string scenario, string gate, string? dependsOn, string? problem)
    {
        if (OperatingSystem.IsWindows()) return;
        var globs = dependsOn?.Split('|').Select(g => g.Replace("{dir}", _dir).Replace("{shared}", _shared)).ToArray();
        var test = scenario.StartsWith("branch", StringComparison.Ordinal) ? "sh slowtest.sh" : scenario == "growsPastLimitDuringRun" ? "sh bigtest.sh" : "sh test.sh";
        var report = "write:test-results.json:" + JsonSerializer.Serialize(new { results = new[] { new { criterion = "it adds", status = "PASS", command = test } } });
        var run = gate == "report" ? new[] { $"run:{test}", report } : [$"run:{test}"];
        var sh = (string script) => $"run:sh -c '{script}'";
        string[][] turns = scenario switch
        {
            "depChangedByShell" => [[.. run, sh("echo \"echo 5\" > src/calc.sh")]],
            "unrelatedChange" => [[.. run, sh("echo more > docs/notes.md")]],
            "revert" => [[.. run, sh("echo \"echo 5\" > src/calc.sh"), sh("echo \"echo 4\" > src/calc.sh")]],
            "shellCreated" => [[.. run, sh("echo x > src/new.sh")]],
            "shellDeleted" => [[.. run, sh("rm src/extra.sh")]],
            "changedBeforeGate" => [[.. run, "ext:src/calc.sh:echo 5\n"]],
            "changedWhileStopped" or "nothingWhileStopped" => [run],
            "compactedThenChanged" => [run, [sh("echo \"echo 5\" > src/calc.sh")]],
            "compactedThenUnrelated" => [run, [sh("echo more > docs/notes.md")]],
            "branchEditsDuringRun" => [run, ["run:sleep 1", sh("echo \"echo 5\" > src/calc.sh")]],
            "branchEditsUnrelated" => [run, ["run:sleep 1", sh("echo more > docs/notes.md")]],
            "outsideChanged" => [[.. run, $"ext:{_shared}/lib.sh:changed\n"]],
            "touchReplay" => [[sh(Stamped("echo 5")), sh(Stamped("echo 4")), .. run, sh(Stamped("echo 5"))]],
            "growsPastLimitDuringRun" => [run],
            "growsPastLimitAfterRun" => [[.. run, sh("truncate -s 300M src/big.bin")]],
            "seenThenChangedByShell" => [["read:src/calc.sh", .. run, sh("echo \"echo 5\" > src/calc.sh")]],
            _ => throw new ArgumentException(scenario),
        };
        static string Stamped(string line) => $"echo \"{line}\" > src/calc.sh && touch -d \"2020-01-01 00:00:00\" src/calc.sh";
        var parallel = scenario.StartsWith("branch", StringComparison.Ordinal);
        var stopped = scenario.EndsWith("WhileStopped", StringComparison.Ordinal);
        WriteBrief(test, globs);

        await using var llm = Model(turns, parallel, stopAfterFirstTurn: stopped, out var outcome);
        WriteTeam(gate, test, globs, parallel, llm.Endpoint, compact: scenario.StartsWith("compacted", StringComparison.Ordinal));
        int exit;
        if (stopped)
        {
            Assert.NotEqual(0, await RunProcessAsync(outcome));
            if (scenario == "changedWhileStopped") File.WriteAllText(Path.Combine(_dir, "src", "calc.sh"), "echo 5\n");
            exit = await RunProcessAsync(outcome, resume: await SessionIdAsync());
        }
        else
            exit = await RunAsync();

        Assert.Equal(0, exit);
        Assert.True(outcome.HandedOff, "the run never reached its gate");
        Assert.Equal(scenario.StartsWith("compacted", StringComparison.Ordinal), Compacted());
        if (problem is null)
            Assert.Null(outcome.Correction);
        else
        {
            Assert.NotNull(outcome.Correction);
            Assert.Contains(problem, outcome.Correction);
        }
    }

    // A team file edited between a stop and its resume is read again: a glob added to dependsOn has no recorded state
    // in the earlier run, so that run can't pass for it.
    [Fact]
    public async Task AResume_ReadsTheTeamFileAgain_AndAnEarlierRunDoesntPassForANewGlob()
    {
        if (OperatingSystem.IsWindows()) return;
        WriteBrief("sh test.sh", null);
        await using var llm = Model([["run:sh test.sh"]], parallel: false, stopAfterFirstTurn: true, out var outcome);
        WriteTeam("command", "sh test.sh", null, parallel: false, llm.Endpoint);
        Assert.NotEqual(0, await RunProcessAsync(outcome));

        WriteTeam("command", "sh test.sh", ["src/**"], parallel: false, llm.Endpoint);
        Assert.Equal(0, await RunProcessAsync(outcome, resume: await SessionIdAsync()));

        Assert.Contains("didn't record what `src/**` held", outcome.Correction);
    }

    // dependsOn is checked when the team loads: a glob fuseraft can't read the way it is written is an error, not a
    // check that quietly matches nothing.
    [Theory]
    [InlineData("\"\"")]
    [InlineData("[]")]
    [InlineData("[ \"src/**\", \" \" ]")]
    [InlineData("\"src/{a,b}/**\"")]
    [InlineData("\"src/[ab].sh\"")]
    [InlineData("\"src/?.sh\"")]
    [InlineData("\"!src/gen/**\"")]
    [InlineData("5")]
    public async Task AnUnreadableDependsOn_FailsTheLoad(string value)
    {
        if (OperatingSystem.IsWindows()) return;
        await using var llm = Model([["run:sh test.sh"]], parallel: false, stopAfterFirstTurn: false, out var outcome);
        WriteTeam("command", "sh test.sh", null, parallel: false, llm.Endpoint, rawDependsOn: value);

        Assert.Equal(1, await RunAsync());
        Assert.Equal(0, llm.Calls);
    }

    // A brief's depends_on, written by an agent, fails its criterion when fuseraft can't read it, rather than falling
    // back to the rule for a criterion that names none.
    [Theory]
    [InlineData("\"\"", "depends_on")]
    [InlineData("[]", "depends_on")]
    [InlineData("[ 5 ]", "depends_on")]
    [InlineData("{ \"glob\": \"src/**\" }", "depends_on")]
    [InlineData("\"src/{a,b}/**\"", "depends_on")]
    public async Task AnUnreadableBriefDependsOn_FailsTheCriterion(string value, string problem)
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_dir, "brief.json"),
            $$"""{"acceptance_criteria":[{"criterion":"it adds","test_command":"sh test.sh","expected_output_contains":"TESTS_PASSED","depends_on":{{value}}}]}""");
        await using var llm = Model([["run:sh test.sh"]], parallel: false, stopAfterFirstTurn: false, out var outcome);
        WriteTeam("acceptance", "sh test.sh", null, parallel: false, llm.Endpoint);

        Assert.Equal(0, await RunAsync());
        Assert.NotNull(outcome.Correction);
        Assert.Contains(problem, outcome.Correction);
    }

    private sealed class Outcome
    {
        public string? Correction;
        public bool HandedOff;
        public System.Diagnostics.Process? Running;
    }

    // The scripted model: each agent turn runs its actions in order; `ext:` changes a file from outside fuseraft; a
    // correction is kept and answered by the route without a gate.
    private ScriptedLlmServer Model(string[][] turns, bool parallel, bool stopAfterFirstTurn, out Outcome outcome)
    {
        var result = outcome = new Outcome();
        var done = new int[turns.Length];
        var external = new int[turns.Length];
        var stopPending = stopAfterFirstTurn;
        ScriptedLlmServer.Turn Act(string action)
        {
            var (kind, rest) = (action[..action.IndexOf(':')], action[(action.IndexOf(':') + 1)..]);
            switch (kind)
            {
                case "run": return ScriptedLlmServer.Turn.Call("shell_run", new { command = rest });
                case "read": return ScriptedLlmServer.Turn.Call("read_file", new { path = rest });
                default:
                    var at = rest.IndexOf(':', 1);
                    return ScriptedLlmServer.Turn.Call("write_file", new { path = rest[..at], content = rest[(at + 1)..] });
            }
        }
        return new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            string[] phrases = ["changed after it ran", "changed while it ran", "can't be checked", "couldn't be checked", "didn't record", "matches no file",
                "outside the work folder", "didn't run and exit 0 this run", "aren't backed by a command this run ran", "acceptance criteria have not been verified"];
            var blocked = req.Messages.Select(m => m?["role"]?.GetValue<string>() == "user" ? m["content"]?.ToString() : null)
                .LastOrDefault(c => c is not null && phrases.Any(p => c.Contains(p, StringComparison.Ordinal)));
            if (blocked is not null && !req.SystemMentions("AGENT_OTHER"))
            {
                result.Correction ??= blocked;
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" });
            }
            var index = parallel ? (req.SystemMentions("AGENT_OTHER") ? 1 : 0) : Array.FindIndex(done, d => d == 0);
            if (req.SystemMentions("AGENT_JOIN") || index < 0)
            {
                if (stopPending)
                {
                    stopPending = false;
                    Interrupt(result.Running!);
                    return ScriptedLlmServer.Turn.Say("Stopping.");
                }
                result.HandedOff = true;
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
            }
            lock (done)
            {
                while (done[index] == 0 && req.ToolResults + external[index] < turns[index].Length
                       && turns[index][req.ToolResults + external[index]] is var next && next.StartsWith("ext:", StringComparison.Ordinal))
                {
                    var rest = next[4..];
                    var split = rest.IndexOf(':');
                    File.WriteAllText(Path.Combine(_dir, rest[..split]), rest[(split + 1)..]);
                    external[index]++;
                }
                if (done[index] == 0 && req.ToolResults + external[index] < turns[index].Length) return Act(turns[index][req.ToolResults + external[index]]);
                if (done[index] == 0) { done[index] = 1; return ScriptedLlmServer.Turn.Say($"Turn {index + 1} done."); }
            }
            return ScriptedLlmServer.Turn.Say("Done.");
        });
    }

    private void WriteBrief(string test, string[]? dependsOn) =>
        File.WriteAllText(Path.Combine(_dir, "brief.json"), JsonSerializer.Serialize(new
        {
            acceptance_criteria = new object[]
            {
                dependsOn is null
                    ? new { criterion = "it adds", test_command = test, expected_output_contains = "TESTS_PASSED" }
                    : new { criterion = "it adds", test_command = test, expected_output_contains = "TESTS_PASSED", depends_on = dependsOn },
            },
        }));

    private void WriteTeam(string gate, string test, string[]? dependsOn, bool parallel, string endpoint, string? rawDependsOn = null, bool compact = false)
    {
        var depends = rawDependsOn is not null ? $", dependsOn: {rawDependsOn}"
            : dependsOn is null ? "" : $", dependsOn: [ {string.Join(", ", dependsOn.Select(g => $"\"{g}\""))} ]";
        var requires = gate switch
        {
            "report" => $"{{ testReport: testResults{depends} }}",
            "acceptance" => "{ acceptanceCriteriaPassed: brief }",
            _ => $"{{ commandSucceeded: \"{test}\"{depends} }}",
        };
        var flow = parallel
            ? $$"""
                  Other:
                    model: scripted
                    tools: [Shell, FileSystem]
                    instructions: AGENT_OTHER. Edit.
                  Joiner:
                    model: scripted
                    instructions: AGENT_JOIN. Combine.
                flow:
                  start: Planner
                  steps:
                    Planner:
                      - to: [Developer, Other]
                        name: build
                        join: Joiner
                    Joiner:
                      - to: end
                        name: done
                        requires: [ {{requires}} ]
                      - to: end
                        name: replan
                """
            : $$"""
                flow:
                  start: Planner
                  steps:
                    Planner:
                      - to: Developer
                        name: build
                    Developer:
                      - to: end
                        name: done
                        requires: [ {{requires}} ]
                      - to: end
                        name: replan
                """;
        File.WriteAllText(Path.Combine(_dir, "team.yaml"), $$"""
            team: Fresh
            models:
              scripted:
                modelId: scripted
                provider: openai
                endpoint: {{endpoint}}
                apiKey: test-key
            artifacts:
              testResults: { path: test-results.json }
              brief: { path: brief.json }
            agents:
              Planner:
                model: scripted
                instructions: AGENT_PLANNER. Plan.
              Developer:
                model: scripted
                tools: [Shell, FileSystem]
                instructions: AGENT_DEVELOPER. Build.
            """ + "\n" + flow + $$"""

            limits:
              maxTurns: 12
            security:
              fileSystemSandboxPath: {{_dir}}
            """ + (compact ? "\nadvanced:\n  compaction: { mode: lossless, triggerTurnCount: 2, keepRecentTurns: 1 }\n" : ""));
    }

    private Task<int> RunAsync()
    {
        var loggers = NullLoggerFactory.Instance;
        var command = new RunCommand(loggers, new PluginRegistry(loggers).RegisterDefaults(), new JsonSessionStore(NullLogger<JsonSessionStore>.Instance));
        var settings = new RunSettings { Task = "Add a flag.", ConfigPath = Path.Combine(_dir, "team.yaml"), NoBanner = true, Json = true };
        return command.ExecuteAsync(null!, settings, CancellationToken.None);
    }

    // `fuseraft run` as its own process, so a stop is a real Ctrl-C and a resume a new process. It gets only the
    // variables it needs: the test's home, a path and the .NET runtime.
    private async Task<int> RunProcessAsync(Outcome outcome, string? resume = null)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "fuseraft"))
        {
            WorkingDirectory = _dir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in resume is null ? ["run", "Add a flag."] : new[] { "run", "--resume", resume })
            start.ArgumentList.Add(arg);
        foreach (var arg in new[] { "-c", Path.Combine(_dir, "team.yaml"), "--no-banner", "--json" })
            start.ArgumentList.Add(arg);
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        start.Environment["HOME"] = Path.Combine(_root, "home");
        start.Environment[FuseraftPaths.HomeOverrideEnvVar] = Path.Combine(_root, "home");
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host)
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(host);
        else if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
            start.Environment["DOTNET_ROOT"] = root;
        using var process = System.Diagnostics.Process.Start(start)!;
        outcome.Running = process;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await process.WaitForExitAsync(timeout.Token);
        await Task.WhenAll(stdout, stderr);
        return process.ExitCode;
    }

    // A Ctrl-C: `fuseraft run` stops the turn it is in, saves the session and exits. The model's reply waits for it, so
    // the turn can't finish first.
    private static void Interrupt(System.Diagnostics.Process process)
    {
        using (var kill = System.Diagnostics.Process.Start("kill", ["-INT", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]))
            kill.WaitForExit();
        process.WaitForExit(30_000);
    }

    private bool Compacted() => Directory.GetFiles(Path.Combine(_root, "home"), "events.jsonl", SearchOption.AllDirectories)
        .Any(f => File.ReadAllText(f).Contains("\"compaction\"", StringComparison.Ordinal));

    private static async Task<string> SessionIdAsync() =>
        Assert.Single(await new JsonSessionStore(NullLogger<JsonSessionStore>.Instance).ListIndexAsync()).SessionId;
}
