using A2A;
using fuseraft.Infrastructure.Agents;
using Microsoft.Agents.AI;
using fuseraft.Core;
using Xunit.Abstractions;

namespace FuseraftCli.Tests;

/// <summary>The processes a real `fuseraft serve` starts for its tasks: what each task owns, what the daemon keeps, and what its shutdown leaves.</summary>
[Collection("ProcessWide")]
public sealed class ServeHostProcessLifecycleTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fuseraft-life-{Guid.NewGuid():N}");
    private readonly string _dir;
    private readonly string _home;
    private readonly string _tmp;
    private readonly string _acp = $"acp-{Guid.NewGuid():N}";
    private readonly string _mcp = $"mcp-{Guid.NewGuid():N}";
    // A number no other process uses, so /proc finds this test's commands only.
    private readonly string _sleep = $"sleep {Random.Shared.Next(700_000, 800_000)}";

    public ServeHostProcessLifecycleTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(_root, "work");
        _home = Path.Combine(_root, "home");
        _tmp = Path.Combine(_root, "tmp");
        foreach (var d in new[] { _dir, _home, _tmp }) Directory.CreateDirectory(d);
    }

    public void Dispose()
    {
        foreach (var pid in ProcFs.Matching(_acp).Concat(ProcFs.Matching(_mcp)).Concat(ProcFs.Matching(_sleep)))
            try { System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private int Running(string marker) => ProcFs.Matching(marker).Count;

    // One daemon, a hundred tasks, each its own session. Each task sets a variable, leaves a background job and a temp
    // folder, and starts an ACP agent program; none of that survives into the next task, the one MCP server is kept
    // for the daemon's life, and what the daemon holds stops growing.
    [Fact]
    public async Task AHundredTasks_EachReleaseWhatTheyStarted_AndTheDaemonStopsGrowing()
    {
        if (!OperatingSystem.IsLinux()) return;
        const int Tasks = 100;
        var task = 0;
        var steps = new Dictionary<int, int>();
        var shellSaw = new List<string>();
        ScriptedLlmServer.Turn Reply(ScriptedLlmServer.Request req)
        {
            if (req.SystemMentions("AGENT_PLANNER")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            var step = steps.GetValueOrDefault(task);
            steps[task] = step + 1;
            if (step == 1) lock (shellSaw) shellSaw.Add(LastToolResult(req) ?? "");
            return step switch
            {
                0 => ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo LEAKY=[$LEAKY]" }),
                1 => ScriptedLlmServer.Turn.Call("shell_set_env", new { name = "LEAKY", value = $"task-{task}" }),
                2 => ScriptedLlmServer.Turn.Call("shell_run_background", new { command = _sleep }),
                3 => ScriptedLlmServer.Turn.Call("shell_get_session_temp_dir", new { }),
                4 => ScriptedLlmServer.Turn.Call("ping", new { }),
                _ => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review" }),
            };
        }
        await using var model = new ScriptedLlmServer(Reply);
        using var daemon = await StartAsync(model.Endpoint);

        int? mcpPid = null;
        // Open files swing with when the daemon's collector frees finished processes' pipes: a leak raises the floor,
        // the collector only the peaks. So compare each half's lowest reading.
        var early = new List<(int Fds, int Threads, long Rss, int Tcp)>();
        var late  = new List<(int Fds, int Threads, long Rss, int Tcp)>();
        for (task = 1; task <= Tasks; task++)
        {
            var (_, result) = await daemon.RunTaskAsync($"Task {task}.");
            Assert.True(result["succeeded"]?.GetValue<bool>() == true, $"task {task}: {result.ToJsonString()}\n{daemon.Output}");
            // The ACP agent was started for this task, after the last task set its variable.
            Assert.Contains("ACP_SAW LEAKY=[]", result["lastMessage"]?.ToString());

            Assert.Equal(0, Running(_acp));
            Assert.Equal(0, Running(_sleep));
            var mcp = Assert.Single(ProcFs.Matching(_mcp));
            Assert.Equal(mcpPid ??= mcp, mcp);
            // Nothing else of the daemon's is left running between tasks.
            Assert.Equal([mcp], ProcFs.Descendants(daemon.Process.Id).Where(p => !ProcFs.Descendants(mcp).Contains(p)));
            // Only the hook's unpack folder is kept: a cache of one fuseraft per version, shared on purpose.
            Assert.Empty(TempEntries().Where(p => p != "fuseraft/bundle" && !p.StartsWith("fuseraft/bundle/", StringComparison.Ordinal)));

            var now = (ProcFs.OpenFiles(daemon.Process.Id), ProcFs.Threads(daemon.Process.Id), ProcFs.Rss(daemon.Process.Id), ProcFs.TcpSockets(daemon.Process.Id));
            if (task > 10) (task <= 55 ? early : late).Add(now);
            if (task % 10 == 0) _output.WriteLine($"after task {task}: fds={now.Item1} threads={now.Item2} rss={now.Item3}kB tcp={now.Item4}");
        }

        lock (shellSaw) Assert.All(shellSaw, saw => Assert.Contains("LEAKY=[]", saw));
        Assert.Equal(Tasks, shellSaw.Count);
        // A leak of one of anything per task would add 45 between the halves.
        Assert.True(late.Min(m => m.Fds) <= early.Min(m => m.Fds) + 15, $"open files: at least {early.Min(m => m.Fds)} in tasks 11-55, {late.Min(m => m.Fds)} in 56-100");
        Assert.True(late.Min(m => m.Threads) <= early.Min(m => m.Threads) + 5, $"threads: at least {early.Min(m => m.Threads)}, then {late.Min(m => m.Threads)}");
        Assert.True(late.Min(m => m.Tcp) <= early.Min(m => m.Tcp) + 2, $"TCP sockets: at least {early.Min(m => m.Tcp)}, then {late.Min(m => m.Tcp)}");
        Assert.True(late.Min(m => m.Rss) <= early.Min(m => m.Rss) + 64_000, $"resident memory: at least {early.Min(m => m.Rss)} kB, then {late.Min(m => m.Rss)} kB");

        Assert.True(daemon.Stop(), daemon.Output);
        Assert.Equal(0, Running(_mcp));
    }

    // Stopping the daemon while a task waits on a command: the command's whole tree goes, and so does the ACP agent.
    [Fact]
    public async Task StoppingTheDaemon_DuringAForegroundCommand_LeavesNothingRunning()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var model = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_PLANNER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." })
            : req.ToolResults == 0 ? ScriptedLlmServer.Turn.Call("shell_run", new { command = $"trap '' TERM INT; {_sleep}; echo done", timeoutSeconds = 600 })
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review" }));
        using var daemon = await StartAsync(model.Endpoint);

        var running = daemon.RunTaskAsync("Task.");
        await WaitUntilAsync(() => Running(_sleep) > 0, daemon, "the command never started");

        Assert.True(daemon.Stop(within: TimeSpan.FromSeconds(30)), $"serve didn't stop:\n{daemon.Output}");
        await Assert.ThrowsAnyAsync<Exception>(() => running);
        Assert.Equal(0, Running(_sleep));
        Assert.Equal(0, Running(_acp));
        Assert.Equal(0, Running(_mcp));
    }

    // An ACP agent that ignores signals and never answers its turn: stopping the daemon still ends it and what it started.
    [Fact]
    public async Task StoppingTheDaemon_DuringAnAcpTurnThatNeverEnds_StopsTheAgentAndItsChildren()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var model = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_PLANNER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." })
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review" }));
        using var daemon = await StartAsync(model.Endpoint, acpMode: "hang");

        var running = daemon.RunTaskAsync("Task.");
        await WaitUntilAsync(() => File.Exists(Path.Combine(_root, "prompted")) && Running(_sleep) > 0, daemon, "the ACP agent never got its turn");

        Assert.True(daemon.Stop(within: TimeSpan.FromSeconds(30)), $"serve didn't stop:\n{daemon.Output}");
        await Assert.ThrowsAnyAsync<Exception>(() => running);
        Assert.Equal(0, Running(_acp));
        Assert.Equal(0, Running(_sleep));
    }

    // A task that fails (an ACP turn past its time limit, then the turn cap) releases what it started, like one that succeeds.
    [Fact]
    public async Task AFailedTask_ReleasesWhatItStarted()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var model = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_PLANNER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." })
            : req.ToolResults == 0 ? ScriptedLlmServer.Turn.Call("shell_run_background", new { command = _sleep })
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review" }));
        using var daemon = await StartAsync(model.Endpoint, acpMode: "hang", acpTimeoutSeconds: 2, maxTurns: 4);

        var (_, result) = await daemon.RunTaskAsync("Task.");

        Assert.False(result["succeeded"]?.GetValue<bool>() ?? true, result.ToJsonString());
        Assert.Equal(0, Running(_acp));
        Assert.Equal(0, Running(_sleep));
        Assert.Single(ProcFs.Matching(_mcp));
    }

    private IEnumerable<string> TempEntries() => Directory.Exists(Path.Combine(_tmp, "fuseraft"))
        ? Directory.GetFileSystemEntries(Path.Combine(_tmp, "fuseraft"), "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(_tmp, p))
        : [];

    // An A2A call is its own session through the daemon's one build: it releases what it started before it answers, and
    // the next call, another caller's maybe, inherits none of it.
    [Fact]
    public async Task AnA2ACall_ReleasesWhatItStarted_BeforeItAnswers()
    {
        if (!OperatingSystem.IsLinux()) return;
        string? secondSaw = null;
        await using var model = new ScriptedLlmServer(req =>
        {
            if (req.Saw("first call"))
                return req.ToolResults switch
                {
                    0 => ScriptedLlmServer.Turn.Call("shell_set_env", new { name = "LEAKY", value = "first-caller" }),
                    1 => ScriptedLlmServer.Turn.Call("shell_run_background", new { command = _sleep }),
                    _ => ScriptedLlmServer.Turn.Say("done"),
                };
            if (req.ToolResults == 0) return ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo LEAKY=[$LEAKY]" });
            secondSaw = LastToolResult(req);
            return ScriptedLlmServer.Turn.Say("done");
        });
        var port = ServeDaemon.FreePort();
        using var daemon = await StartAsync(model.Endpoint, extraArgs: ["--a2a", "--a2a-port", port.ToString(), "--a2a-agent", "Developer", "--unattended-policy", "allow"]);
        var remote = new fuseraft.Core.Models.Agents.RemoteAgentConfig { Url = $"http://localhost:{port}/Developer" };
        using var http = fuseraft.Infrastructure.Agents.RemoteAgentHttpClient.Create(remote);
        var resolver = new A2ACardResolver(fuseraft.Infrastructure.Agents.RemoteAgentHttpClient.CardBaseUri(remote.Url), http);
#pragma warning disable MAAI001
        var options = new Microsoft.Agents.AI.A2A.A2AAgentOptions { Name = "Developer", AllowAgentCardHostsInsecureHttp = true };
#pragma warning restore MAAI001
        var agent = await resolver.GetAIAgentAsync(fuseraft.Infrastructure.Agents.RemoteAgentHttpClient.CardHosts(remote), options, http);

        Assert.Equal("done", (await agent.RunAsync("first call")).Text);
        Assert.Equal(0, Running(_sleep));

        Assert.Equal("done", (await agent.RunAsync("second call")).Text);
        Assert.Contains("LEAKY=[]", secondSaw);
    }

    private static string? LastToolResult(ScriptedLlmServer.Request req) =>
        req.Messages.LastOrDefault(m => m?["role"]?.GetValue<string>() == "tool")?["content"]?.ToString();

    private static async Task WaitUntilAsync(Func<bool> condition, ServeDaemon daemon, string failure)
    {
        var deadline = DateTime.UtcNow + ServeDaemon.Wait;
        while (!condition())
        {
            if (daemon.Process.HasExited || DateTime.UtcNow > deadline) throw new TimeoutException($"{failure}:\n{daemon.Output}");
            await Task.Delay(20);
        }
    }

    private Task<ServeDaemon> StartAsync(string endpoint, string acpMode = "ok", int acpTimeoutSeconds = 1800, int maxTurns = 20, IEnumerable<string>? extraArgs = null)
    {
        var acp = Path.Combine(_root, "acp-agent.py");
        File.WriteAllText(acp, AcpStub);
        var mcp = Path.Combine(_root, "mcp-server.py");
        File.WriteAllText(mcp, McpStub);
        var team = Path.Combine(_dir, "team.yaml");
        File.WriteAllText(team, $$"""
            team: Lifecycle
            models:
              scripted: { modelId: scripted, provider: openai, endpoint: "{{endpoint}}", apiKey: test-key }
            mcpServers:
              - name: stub
                command: python3
                args: ["{{mcp}}", "{{_mcp}}"]
            agents:
              Planner:
                model: scripted
                instructions: AGENT_PLANNER. Plan.
              Developer:
                model: scripted
                tools: [Shell, stub]
                instructions: AGENT_DEVELOPER. Build.
              Coder:
                instructions: Review it.
                acpAgent:
                  command: python3
                  args: ["{{acp}}", "{{_acp}}", "{{acpMode}}", "{{_root}}", "{{_sleep}}"]
                  sandbox: none
                  timeoutSeconds: {{acpTimeoutSeconds}}
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Developer
                    name: build
                Developer:
                  - to: Coder
                    name: review
                Coder:
                  - to: end
                    name: approve
                  - to: Developer
                    name: rework
            limits:
              maxTurns: {{maxTurns}}
            security:
              fileSystemSandboxPath: {{_dir}}
            """);
        return ServeDaemon.StartAsync(_dir, _home, team, Path.Combine(_root, "s.sock"), new Dictionary<string, string> { ["TMPDIR"] = _tmp }, extraArgs);
    }

    // An ACP agent. "ok" answers each prompt with what it sees of the environment and the route `approve`. "hang" ignores
    // signals, starts a child, marks that it was prompted, and never answers.
    internal const string AcpStub = """
        import json, os, signal, subprocess, sys, time
        marker, mode, root, sleep = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4]
        def send(obj):
            sys.stdout.write(json.dumps(obj) + "\n"); sys.stdout.flush()
        for line in sys.stdin:
            msg = json.loads(line)
            if "id" not in msg or "method" not in msg: continue
            m, i = msg["method"], msg["id"]
            if m == "initialize": send({"jsonrpc": "2.0", "id": i, "result": {"protocolVersion": 1, "agentCapabilities": {}}})
            elif m == "session/new": send({"jsonrpc": "2.0", "id": i, "result": {"sessionId": "s-%d" % os.getpid()}})
            elif m == "session/prompt" and mode == "hang":
                signal.signal(signal.SIGTERM, signal.SIG_IGN); signal.signal(signal.SIGINT, signal.SIG_IGN)
                subprocess.Popen(["sh", "-c", sleep])
                open(os.path.join(root, "prompted"), "w").close()
                while True: time.sleep(1)
            elif m == "session/prompt":
                text = "ACP_SAW LEAKY=[%s]\napprove" % os.environ.get("LEAKY", "")
                send({"jsonrpc": "2.0", "method": "session/update", "params": {"sessionId": msg["params"]["sessionId"],
                      "update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": text}}}})
                send({"jsonrpc": "2.0", "id": i, "result": {"stopReason": "end_turn"}})
            else: send({"jsonrpc": "2.0", "id": i, "result": {}})
        """;

    // An MCP server with one tool, `ping`.
    private const string McpStub = """
        import json, sys
        def send(obj):
            sys.stdout.write(json.dumps(obj) + "\n"); sys.stdout.flush()
        for line in sys.stdin:
            msg = json.loads(line)
            if "id" not in msg: continue
            m, i = msg.get("method"), msg["id"]
            if m == "initialize":
                send({"jsonrpc": "2.0", "id": i, "result": {"protocolVersion": msg["params"]["protocolVersion"],
                      "capabilities": {"tools": {}}, "serverInfo": {"name": "stub", "version": "1"}}})
            elif m == "tools/list":
                send({"jsonrpc": "2.0", "id": i, "result": {"tools": [{"name": "ping", "description": "Ping.",
                      "inputSchema": {"type": "object", "properties": {}}}]}})
            elif m == "tools/call": send({"jsonrpc": "2.0", "id": i, "result": {"content": [{"type": "text", "text": "pong"}]}})
            elif m == "ping": send({"jsonrpc": "2.0", "id": i, "result": {}})
            else: send({"jsonrpc": "2.0", "id": i, "error": {"code": -32601, "message": "Method not found"}})
        """;
}
