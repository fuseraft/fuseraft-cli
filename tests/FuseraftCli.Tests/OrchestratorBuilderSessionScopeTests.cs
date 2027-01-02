using System.Text.Json;
using fuseraft.Cli;
using fuseraft.Core;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Context;
using fuseraft.Infrastructure.Plugins;
using Microsoft.Extensions.Logging.Abstractions;

namespace FuseraftCli.Tests;

/// <summary>
/// A serve daemon builds once, before any session, and binds each task's session in turn (#416): every record a task
/// writes lands in its own session's folder, and nothing of one task is in another's.
/// </summary>
[Collection("ProcessWide")]
public sealed class OrchestratorBuilderSessionScopeTests : IDisposable
{
    private readonly string _cwd = Directory.GetCurrentDirectory();
    private readonly string? _home = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fuseraft-scope-{Guid.NewGuid():N}");
    private readonly string _dir;

    public OrchestratorBuilderSessionScopeTests()
    {
        _dir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_root, "home"));
        Directory.SetCurrentDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "team.yaml"), $$"""
            team: Scope
            models:
              scripted: { modelId: scripted, provider: openai, endpoint: "http://127.0.0.1:1/v1", apiKey: test-key }
            agents:
              Planner:
                model: scripted
                instructions: Plan.
              Developer:
                model: scripted
                tools: [Shell, FileSystem]
                instructions: Build.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Developer
                    name: build
                Developer:
                  - to: end
                    name: done
            security:
              fileSystemSandboxPath: {{_dir}}
            """);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_cwd);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string SessionDir(string session) =>
        Path.Combine(FuseraftPaths.GlobalProjectSessions(FuseraftPaths.ProjectSlug(_dir)), session);

    private static async Task DoSomeWorkAsync(OrchestratorBuildResult built, string file)
    {
        built.ChangeTracker!.RecordFileChanges("Developer", [new(file, Deleted: false)]);
        await built.ChangeTracker.FlushTurnAsync("Developer", 0);
        await built.EventEmitter!.EmitAsync(EventTypes.Reasoning, "Developer", 0, new { text = $"thinking about {file}" });
    }

    private static async Task BindAsync(OrchestratorBuildResult built, string session)
    {
        await built.ChangeTracker!.SetSessionIdAsync(session);
        built.EventEmitter!.SetSessionId(session);
        built.RebindSessionScopedState!(session);
        built.Orchestrator.SetSessionId(session);
    }

    [Fact]
    public async Task TwoTasksOnOneBuild_KeepEveryRecordInTheirOwnSession()
    {
        var registry = new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults();
        var built = await OrchestratorBuilder.BuildAsync(Path.Combine(_dir, "team.yaml"), NullLoggerFactory.Instance, registry, hitlMode: true, sessionId: null);
        await using var _mcp = built.McpManager;

        await BindAsync(built, "task1");
        await DoSomeWorkAsync(built, "/repo/one.cs");
        await BindAsync(built, "task2");
        await DoSomeWorkAsync(built, "/repo/two.cs");

        foreach (var (session, file, other) in new[] { ("task1", "one.cs", "two.cs"), ("task2", "two.cs", "one.cs") })
        {
            var dir = SessionDir(session);
            foreach (var record in new[] { "changes.json", "evidence.json", "events.jsonl" })
            {
                var text = File.ReadAllText(Path.Combine(dir, record));
                Assert.Contains(file, text);
                Assert.DoesNotContain(other, text);
            }
            Assert.True(File.Exists(Path.Combine(dir, "audit-chain.jsonl")), $"{session} has no audit chain of its own");
        }

        // Task 2's chain starts by naming task 1's tip: one trail, in per-session files.
        Assert.Contains("SessionLinked:prev=", File.ReadLines(Path.Combine(SessionDir("task2"), "audit-chain.jsonl")).First());
        // Nothing went to a shared "default" session, and no folder is named after the unexpanded token.
        Assert.False(Directory.Exists(SessionDir("default")));
        Assert.False(Directory.Exists(SessionDir("{session_id}")));
        // The session-scoped recon writers moved with the session (the rest write the work folder's own deliverables).
        string[] sessionScoped = ["Conventions", "DiscoveryBrief", "Preflight", "Brief", "BriefReview"];
        Assert.All(registry.ArtifactWriters.Where(w => sessionScoped.Contains(w.Plugin)), w => Assert.StartsWith(SessionDir("task2") + Path.DirectorySeparatorChar, w.Path));
        Assert.Equal(5, registry.ArtifactWriters.Count(w => sessionScoped.Contains(w.Plugin)));
    }

    [Fact]
    public async Task ABuildWithNoSessionYet_WritesNothingUntilOneIsBound()
    {
        var built = await OrchestratorBuilder.BuildAsync(Path.Combine(_dir, "team.yaml"), NullLoggerFactory.Instance,
            new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults(), hitlMode: true, sessionId: null);
        await using var _mcp = built.McpManager;

        await built.EventEmitter!.EmitAsync(EventTypes.Reasoning, "Developer", 0, new { text = "idle" });

        Assert.False(Directory.Exists(SessionDir("{session_id}")));
        Assert.False(Directory.Exists(SessionDir("default")));
    }

    // `fuseraft run` binds its session at build time: its records are in its session's folder from the start.
    [Fact]
    public async Task ARunBuiltForItsSession_WritesThere()
    {
        var built = await OrchestratorBuilder.BuildAsync(Path.Combine(_dir, "team.yaml"), NullLoggerFactory.Instance,
            new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults(), sessionId: "run1");
        await using var _mcp = built.McpManager;
        await built.ChangeTracker!.SetSessionIdAsync("run1");
        built.EventEmitter!.SetSessionId("run1");

        await DoSomeWorkAsync(built, "/repo/run.cs");

        var log = JsonSerializer.Deserialize<ChangeLog>(File.ReadAllText(Path.Combine(SessionDir("run1"), "changes.json")))!;
        Assert.Equal(["/repo/run.cs"], log.Entries.SelectMany(e => e.FilesWritten));
    }

    // #417: each build keeps its own record of what its agents have seen, with a view per agent and branch, so two runs
    // in one process (eval cases, serve tasks) and two agents of one run never freshen each other's copy of a file.
    [Fact]
    public async Task EachBuild_HasItsOwnLedger_WithAViewPerAgent()
    {
        var first = await OrchestratorBuilder.BuildAsync(Path.Combine(_dir, "team.yaml"), NullLoggerFactory.Instance,
            new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults(), hitlMode: true, sessionId: "led00001");
        await using var _mcp1 = first.McpManager;
        var second = await OrchestratorBuilder.BuildAsync(Path.Combine(_dir, "team.yaml"), NullLoggerFactory.Instance,
            new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults(), hitlMode: true, sessionId: "led00002");
        await using var _mcp2 = second.McpManager;

        var ledger = first.ChangeTracker!.Ledger!;
        Assert.NotSame(ledger, second.ChangeTracker!.Ledger);
        Assert.NotSame(FileLedger.Shared, ledger);
        Assert.True(ledger.SeparateObservers);
    }

    // Parallel tool calls are evaluated by the governance kernel at the same time. Each evaluation appends to the
    // session's audit chain: the chain's order and the file's order must agree, or `log audit --verify` reports a
    // legitimate run as tampered.
    [Fact]
    public async Task ConcurrentGovernanceEvents_LeaveAChainThatVerifies()
    {
        var built = await OrchestratorBuilder.BuildAsync(Path.Combine(_dir, "team.yaml"), NullLoggerFactory.Instance,
            new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults(), hitlMode: true, sessionId: "aud00001");
        await using var _mcp = built.McpManager;

        using var start = new ManualResetEventSlim();
        var workers = Enumerable.Range(0, 8).Select(w => Task.Run(() =>
        {
            start.Wait();
            for (var i = 0; i < 100; i++)
                built.GovernanceKernel.EvaluateToolCall($"did:mesh:agent{w}", "read_file", new Dictionary<string, object> { ["path"] = $"f{i}.cs" });
        })).ToList();
        start.Set();
        await Task.WhenAll(workers);

        var chain = Path.Combine(SessionDir("aud00001"), "audit-chain.jsonl");
        var (ok, checkedCount, failure, _) = await fuseraft.Cli.Commands.Log.AuditChainViewer.VerifyFileAsync(chain, CancellationToken.None);
        Assert.True(ok, failure);
        Assert.True(checkedCount >= 800, $"only {checkedCount} entries");
    }

    // A process killed part way through appending to its chain leaves a torn last line. Resuming the session must pick
    // the chain up from its last whole entry, so a crash never reads as tampering.
    [Fact]
    public async Task ResumingAfterATornAuditWrite_LeavesAChainThatVerifies()
    {
        var first = await OrchestratorBuilder.BuildAsync(Path.Combine(_dir, "team.yaml"), NullLoggerFactory.Instance,
            new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults(), hitlMode: true, sessionId: "tor00001");
        await using (first.McpManager)
            for (var i = 0; i < 3; i++)
                first.GovernanceKernel.EvaluateToolCall("did:mesh:dev", "read_file", new Dictionary<string, object> { ["path"] = $"f{i}.cs" });
        var chain = Path.Combine(SessionDir("tor00001"), "audit-chain.jsonl");
        var whole = File.ReadAllLines(chain).Length;
        File.AppendAllText(chain, "{\"seq\":3,\"timestamp\":\"2027-01-0");

        var resumed = await OrchestratorBuilder.BuildAsync(Path.Combine(_dir, "team.yaml"), NullLoggerFactory.Instance,
            new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults(), hitlMode: true, sessionId: "tor00001");
        await using (resumed.McpManager)
            resumed.GovernanceKernel.EvaluateToolCall("did:mesh:dev", "read_file", new Dictionary<string, object> { ["path"] = "g.cs" });

        var (ok, _, failure, _) = await fuseraft.Cli.Commands.Log.AuditChainViewer.VerifyFileAsync(chain, CancellationToken.None);
        Assert.True(ok, failure);
        // Every whole entry from before the crash is still there, and the fragment is recorded, not silently dropped.
        var lines = File.ReadAllLines(chain);
        Assert.True(lines.Length > whole);
        Assert.Contains(lines, l => l.Contains("TornWriteSetAside", StringComparison.Ordinal));
        Assert.Single(Directory.GetFiles(SessionDir("tor00001"), "audit-chain.jsonl.torn-*"));
    }
}
