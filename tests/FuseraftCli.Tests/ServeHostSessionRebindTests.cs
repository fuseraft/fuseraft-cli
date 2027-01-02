using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using fuseraft.Core;
using fuseraft.Core.Models;

namespace FuseraftCli.Tests;

/// <summary>One real `fuseraft serve` runs task A, then task B, through one build: B inherits nothing of A, and A's records are untouched.</summary>
[Collection("ProcessWide")]
public sealed class ServeHostSessionRebindTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(90);
    private const string AlphaTask = "ALPHA_TASK_MARKER build the flag.";
    private const string BravoTask = "BRAVO build the flag.";
    private const string AlphaFile = "ALPHA_FILE_MARKER secret contents";
    private const string BravoFile = "BRAVO_FILE secret contents";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fuseraft-rebind-{Guid.NewGuid():N}");
    private readonly string _dir;
    private readonly string _home;
    private readonly string? _homeOverride = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);

    public ServeHostSessionRebindTests()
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

    private string Slug => FuseraftPaths.ProjectSlug(_dir);
    private string SessionDir(string session) => Path.Combine(FuseraftPaths.GlobalProjectSessions(Slug), session);

    [Fact]
    public async Task TaskB_OnTheSameDaemon_InheritsNothingOfTaskA_AndLeavesTaskAsRecordsAlone()
    {
        if (OperatingSystem.IsWindows()) return;

        // Each agent's requests, by task. The daemon runs one task at a time, so the phase is the task being served.
        var phase = "A";
        var steps = new Dictionary<string, int>();
        var requests = new List<(string Phase, string Agent, ScriptedLlmServer.Request Request)>();
        ScriptedLlmServer.Turn Reply(ScriptedLlmServer.Request req)
        {
            var agent = req.SystemMentions("AGENT_PLANNER") ? "Planner" : req.SystemMentions("AGENT_REVIEWER") ? "Reviewer" : "Developer";
            lock (requests) requests.Add((phase, agent, req));
            var key = $"{phase}/{agent}";
            var step = steps.GetValueOrDefault(key);
            steps[key] = step + 1;
            return (phase, agent, step) switch
            {
                (_, "Planner", _) => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." }),
                (_, "Reviewer", _) => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "approve" }),
                // A reads a file, writes one and runs the tests: it fills the ledger, the read cache, the change log and
                // the evidence graph, and (with a tiny tool-result budget) the Reviewer's tombstones.
                ("A", _, 0) => ScriptedLlmServer.Turn.CallAs("call_read", "read_file", new { path = "secret.txt" }),
                ("A", _, 1) => ScriptedLlmServer.Turn.CallAs("call_write", "write_file", new { path = "notes.txt", content = "alpha notes\n" }),
                ("A", _, 2) => ScriptedLlmServer.Turn.CallAs("call_shell", "shell_run", new { command = "sh test.sh" }),
                ("A", _, _) => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review" }),
                // B makes the same calls, with the same ids, but hands off before testing: its gate must not pass on A's
                // test run. Then it tests and goes on.
                ("B", _, 0) => ScriptedLlmServer.Turn.CallAs("call_read", "read_file", new { path = "secret.txt" }),
                ("B", _, 1) => ScriptedLlmServer.Turn.CallAs("call_write", "write_file", new { path = "notes.txt", content = "bravo notes\n" }),
                ("B", _, 2) => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review" }),
                ("B", _, 3) => ScriptedLlmServer.Turn.CallAs("call_shell", "shell_run", new { command = "sh test.sh" }),
                _ => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review" }),
            };
        }
        await using var model = new ScriptedLlmServer(Reply);
        WriteTeam(model.Endpoint);
        File.WriteAllText(Path.Combine(_dir, "secret.txt"), AlphaFile + "\n");

        var socket = Path.Combine(_root, "s.sock");
        using var daemon = StartServe(socket);
        try
        {
            await WaitForSocketAsync(socket, daemon);

            var (sessionA, resultA) = await RunTaskAsync(socket, AlphaTask);
            Assert.True(resultA["succeeded"]?.GetValue<bool>() == true, $"task A failed: {resultA.ToJsonString()}\n{Output(daemon)}");
            var changesA = File.ReadAllText(Path.Combine(SessionDir(sessionA), "changes.json"));
            var evidenceA = File.ReadAllText(Path.Combine(SessionDir(sessionA), "evidence.json"));
            var auditA = File.ReadAllText(Path.Combine(SessionDir(sessionA), "audit-chain.jsonl"));
            // The Reviewer's context had A's results evicted: without that this test wouldn't exercise the tombstones.
            // (Request text is JSON, where the tombstone's dash and the notice's apostrophe are escaped: match ASCII.)
            Assert.Contains(requests, r => r.Phase == "A" && r.Agent == "Reviewer" && r.Request.Saw("evicted: read_file(secret.txt)"));

            // Between the tasks both files A saw change, as another process's edit would change them.
            File.WriteAllText(Path.Combine(_dir, "secret.txt"), BravoFile + "\n");
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "edited between tasks\n");
            phase = "B";
            var (sessionB, resultB) = await RunTaskAsync(socket, BravoTask);
            Assert.True(resultB["succeeded"]?.GetValue<bool>() == true, $"task B failed: {resultB.ToJsonString()}\n{Output(daemon)}");
            Assert.NotEqual(sessionA, sessionB);

            List<ScriptedLlmServer.Request> b;
            lock (requests) b = [.. requests.Where(r => r.Phase == "B").Select(r => r.Request)];
            Assert.NotEmpty(b);
            foreach (var req in b)
            {
                var sent = req.Body.ToJsonString();
                // Nothing of A's task, files or tool results (a tombstone's preview, an anchored manifest) reaches B.
                Assert.DoesNotContain("ALPHA_", sent);
                // A's ledger: the files A saw changed between the tasks, but B never saw them before, so it's told nothing
                // about them and its full write isn't refused as stale.
                Assert.DoesNotContain("changed outside fuseraft", sent);
                Assert.DoesNotContain("WRITE BLOCKED", sent);
                Assert.DoesNotContain(sessionA, sent);
            }
            // A's read cache: B reads the file as it is now, not as A read it.
            Assert.Contains(b, r => r.Saw("BRAVO_FILE"));
            Assert.Equal("bravo notes\n", File.ReadAllText(Path.Combine(_dir, "notes.txt")));
            // A's evidence: B's first handoff came before it ran the tests, and its gate sent it back.
            Assert.Contains(b, r => r.Saw("not been verified"));

            // A's records are exactly as A left them; B's hold only B's.
            Assert.Equal(changesA, File.ReadAllText(Path.Combine(SessionDir(sessionA), "changes.json")));
            Assert.Equal(evidenceA, File.ReadAllText(Path.Combine(SessionDir(sessionA), "evidence.json")));
            Assert.Equal(auditA, File.ReadAllText(Path.Combine(SessionDir(sessionA), "audit-chain.jsonl")));
            var logB = JsonSerializer.Deserialize<ChangeLog>(File.ReadAllText(Path.Combine(SessionDir(sessionB), "changes.json")), JsonOpts)!;
            Assert.NotEmpty(logB.Entries);
            Assert.All(logB.Entries, e => Assert.Equal(sessionB, e.SessionId));
            Assert.All(File.ReadLines(Path.Combine(SessionDir(sessionB), "events.jsonl")),
                line => Assert.Equal(sessionB, JsonNode.Parse(line)?["session"]?.GetValue<string>()));
            foreach (var session in new[] { sessionA, sessionB })
            {
                var (ok, _, failure, _) = await fuseraft.Cli.Commands.Log.AuditChainViewer.VerifyFileAsync(
                    Path.Combine(SessionDir(session), "audit-chain.jsonl"), CancellationToken.None);
                Assert.True(ok, $"{session}: {failure}");
            }
            Assert.Equal(Path.Combine(SessionDir(sessionA), "audit-chain.jsonl"),
                fuseraft.Cli.Commands.Log.AuditChainViewer.FindSiblingWithHash(Path.Combine(SessionDir(sessionB), "audit-chain.jsonl"),
                    JsonNode.Parse(File.ReadLines(Path.Combine(SessionDir(sessionB), "audit-chain.jsonl")).First())!["action"]!.GetValue<string>()["SessionLinked:prev=".Length..]));
            // Nothing was written anywhere but the two sessions' folders: no shared `default`, no unresolved template.
            Assert.Equal(new HashSet<string> { sessionA, sessionB },
                Directory.GetDirectories(FuseraftPaths.GlobalProjectSessions(Slug)).Select(d => Path.GetFileName(d)).ToHashSet());
        }
        finally
        {
            if (!daemon.HasExited)
            {
                using (var term = Process.Start("kill", ["-TERM", daemon.Id.ToString()])) term.WaitForExit();
                if (!daemon.WaitForExit(30_000)) daemon.Kill(entireProcessTree: true);
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    // Sends the task on its own connection, approves what it asks, and returns its session and result.
    private static async Task<(string Session, JsonObject Result)> RunTaskAsync(string socketPath, string task)
    {
        using var timeout = new CancellationTokenSource(Wait);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeout.Token);
        await using var stream = new NetworkStream(client, ownsSocket: false);
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { AutoFlush = true };
        await writer.WriteLineAsync(task.AsMemory(), timeout.Token);
        string? session = null;
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (JsonNode.Parse(line) is not JsonObject message) continue;
            switch (message["type"]?.GetValue<string>())
            {
                case "queued":
                    session = message["sessionId"]?.GetValue<string>();
                    break;
                case "approval_request":
                    await writer.WriteLineAsync("{\"type\":\"approval_response\",\"approved\":true}".AsMemory(), timeout.Token);
                    break;
                case "result":
                    return (session ?? message["sessionId"]!.GetValue<string>(), message);
            }
        }
        throw new InvalidOperationException("the daemon closed the connection before the task's result");
    }

    private static async Task WaitForSocketAsync(string socketPath, Process daemon)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!File.Exists(socketPath))
        {
            if (daemon.HasExited) throw new InvalidOperationException($"serve exited with {daemon.ExitCode}:\n{Output(daemon)}");
            if (DateTime.UtcNow > deadline) throw new TimeoutException("serve never opened its socket");
            await Task.Delay(100);
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Process, System.Text.StringBuilder> Logs = new();

    private static string Output(Process daemon)
    {
        var log = Logs.GetOrCreateValue(daemon);
        lock (log) return log.ToString();
    }

    private void WriteTeam(string endpoint) =>
        File.WriteAllText(Path.Combine(_dir, "team.yaml"), $$"""
            team: Rebind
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
              Reviewer:
                model: scripted
                sees: conversation
                instructions: AGENT_REVIEWER. Review.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Developer
                    name: build
                Developer:
                  - to: Reviewer
                    name: review
                    requires: [ { acceptanceCriteriaPassed: brief } ]
                Reviewer:
                  - to: end
                    name: approve
            limits:
              maxTurns: 14
            security:
              fileSystemSandboxPath: {{_dir}}
            advanced:
              contextBudget:
                maxToolResultTokens: 20
                inTurnToolWindow: 1
            """);

    // `fuseraft serve` as its own process, with only the variables it needs.
    private Process StartServe(string socketPath)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "fuseraft"))
        {
            WorkingDirectory = _dir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "serve", "-c", Path.Combine(_dir, "team.yaml"), "--socket", socketPath, "--http-port", FreePort().ToString() })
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
        var log = Logs.GetOrCreateValue(process);
        process.OutputDataReceived += (_, e) => { lock (log) log.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (log) log.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
