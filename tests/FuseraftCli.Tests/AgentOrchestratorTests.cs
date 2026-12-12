using System.Text.Json;
using fuseraft.Cli.Team;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure.Agents;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration;
using fuseraft.Orchestration.Contracts;
using fuseraft.Orchestration.Strategies;
using fuseraft.Orchestration.Tracking;
using Microsoft.Extensions.Logging.Abstractions;

namespace FuseraftCli.Tests;

public sealed class AgentOrchestratorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fuseraft-orch-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public AgentOrchestratorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
        BotTestHome.Delete(_dir);
    }

    // The session runner stops reading the stream after a message when it must compact. A turn whose
    // change log was written after the yield then went unrecorded: its commands were invisible to the
    // next gate check (commandSucceeded, testReport's "command that never ran") and were credited to
    // whichever agent flushed next.
    [Fact]
    public async Task StreamAsync_ConsumerStopsAfterAMessage_TheTurnIsAlreadyInTheChangeLog()
    {
        await using var llm = new ScriptedLlmServer(req => req.ToolResults == 0
            ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo recorded" })
            : ScriptedLlmServer.Turn.Say("Ran it."));

        var orchestrator = Build(llm, """
            team: Solo
            agents:
              Dev:
                tools: [Shell]
                instructions: Run the command.
            flow:
              start: Dev
              steps:
                Dev:
                  - to: end
            """);

        await foreach (var msg in orchestrator.StreamAsync("Run echo."))
        {
            Assert.Equal("Dev", msg.AgentName);
            break;
        }

        var entry = Assert.Single(ReadLog().Entries);
        Assert.Equal("Dev", entry.Agent);
        Assert.Contains(entry.CommandsRun, c => c.Command.Contains("echo recorded"));
    }

    // The verifier's turn was never flushed: its commands stayed queued and were credited to the next
    // agent's turn, where they could satisfy that agent's commandSucceeded gate.
    [Fact]
    public async Task StreamAsync_Verifier_ItsCommandsAreRecordedUnderItsOwnName()
    {
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("You audit") ? (req.ToolResults == 0
                ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo verifier-ran" })
                : ScriptedLlmServer.Turn.Say("All consistent."))
            : req.SystemMentions("You plan") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Dev" })
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "end" }));

        var orchestrator = Build(llm, """
            team: Audited
            agents:
              Planner:
                instructions: You plan.
              Dev:
                instructions: You build.
              Verifier:
                tools: [Shell]
                instructions: You audit.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Dev
                Dev:
                  - to: end
            advanced:
              verifier:
                agentName: Verifier
                everyNTurns: 1
            """);

        await foreach (var _ in orchestrator.StreamAsync("Build it.")) { }

        var verifier = Assert.Single(ReadLog().Entries, e => e.CommandsRun.Any(c => c.Command.Contains("verifier-ran")));
        Assert.Equal("Verifier", verifier.Agent);
    }

    // Branches run at once and share one tracker; a consumer that stops after the first branch (to compact)
    // must still find every branch's commands, each under its own agent.
    [Fact]
    public async Task StreamAsync_ParallelBranches_EachIsRecordedUnderItsOwnName()
    {
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("You lead") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Backend+Frontend" })
            : req.SystemMentions("You build the backend") ? (!req.Saw("backend-ran")
                ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo backend-ran" })
                : ScriptedLlmServer.Turn.Say("Backend done."))
            : req.SystemMentions("You build the frontend") ? (!req.Saw("frontend-ran")
                ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo frontend-ran" })
                : ScriptedLlmServer.Turn.Say("Frontend done."))
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "end" }));

        var orchestrator = Build(llm, """
            team: Split
            agents:
              Lead:
                instructions: You lead.
              Backend:
                tools: [Shell]
                instructions: You build the backend.
              Frontend:
                tools: [Shell]
                instructions: You build the frontend.
              Integrator:
                instructions: You integrate.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: [Backend, Frontend]
                    join: Integrator
                Integrator:
                  - to: end
            """);

        await foreach (var msg in orchestrator.StreamAsync("Build it."))
            if (msg.AgentName is "Backend" or "Frontend") break;

        var commands = ReadLog().Entries.SelectMany(e => e.CommandsRun.Select(c => (e.Agent, c.Command))).ToList();
        Assert.Contains(commands, c => c.Agent == "Backend" && c.Command.Contains("backend-ran"));
        Assert.Contains(commands, c => c.Agent == "Frontend" && c.Command.Contains("frontend-ran"));
    }

    // A writer's bad overwrite of a gated artifact is refused in its own turn, not found at the next agent's gate.
    [Fact]
    public async Task StreamAsync_OverwritingAGatedArtifactWithoutItsFields_IsRefusedInTheWritersTurn()
    {
        var brief = Path.Combine(_dir, "brief.json");
        const string good = """{"files_to_change":[]}""";
        string? refusal = null;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("You plan"))
            {
                if (req.ToolResults == 0) return ScriptedLlmServer.Turn.Call("write_file", new { path = brief, content = good });
                if (req.ToolResults == 1) return ScriptedLlmServer.Turn.Call("write_file", new { path = brief, content = """{"blocking_issues":[]}""" });
                refusal ??= req.Messages.Last()!.ToJsonString();
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "end" });
            }
            return ScriptedLlmServer.Turn.Say("?");
        });

        var orchestrator = Build(llm, $"""
            team: Planned
            artifacts:
              brief:
                path: {brief}
            agents:
              Planner:
                tools: [FileSystem]
                instructions: You plan.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: end
                    requires:
                      - filesWritten: brief.files_to_change
            """);

        await foreach (var _ in orchestrator.StreamAsync("Plan it.")) { }

        Assert.Equal(good, File.ReadAllText(brief));
        Assert.Contains("previous version is kept", refusal);
    }

    // In evals, a Developer that got "outside the configured FileSystem write permissions" for the Planner's
    // brief took it as the sandbox blocking the task and bounced the run until the Planner declared a blocker.
    [Fact]
    public async Task StreamAsync_WritingAnotherAgentsArtifact_IsToldWhoseItIsAndThatItExists()
    {
        var brief = Path.Combine(_dir, "state", "brief.json");
        Directory.CreateDirectory(Path.GetDirectoryName(brief)!);
        File.WriteAllText(brief, """{"files_to_change":[]}""");
        var registry = new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults();
        registry.RegisterArtifact("Brief", brief, ArtifactFormat.Json, "write_file_brief", "Write the brief.");
        string? result = null;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.ToolResults == 0) return ScriptedLlmServer.Turn.Call("write_file", new { path = brief, content = "{}" });
            result ??= req.Messages.Last()!.ToJsonString();
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "end" });
        });

        var orchestrator = Build(llm, $"""
            team: Built
            agents:
              Developer:
                tools: [FileSystem]
                instructions: You build.
            flow:
              start: Developer
              steps:
                Developer:
                  - to: end
            security:
              fileSystemSandboxPath: {_dir}
              fileSystemPermissions:
                write: [workspace/**]
            """, registry);

        await foreach (var _ in orchestrator.StreamAsync("Build it.")) { }

        Assert.Contains("written by another agent with write_file_brief", result);
        Assert.Contains("read it with read_file", result);
        Assert.Equal("""{"files_to_change":[]}""", File.ReadAllText(brief));
    }

    private string LogPath => Path.Combine(_dir, "changes.json");

    private ChangeLog ReadLog() => JsonSerializer.Deserialize<ChangeLog>(File.ReadAllText(LogPath),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private AgentOrchestrator Build(ScriptedLlmServer llm, string teamYaml, PluginRegistry? registry = null)
    {
        var teamPath = Path.Combine(_dir, "team.yaml");
        File.WriteAllText(teamPath, teamYaml);
        var config = TeamConfigLoader.LoadAndCompile(teamPath);
        var model = new fuseraft.Core.Models.Config.ModelConfig
        {
            ModelId = "scripted", Provider = "openai", Endpoint = llm.Endpoint, ApiKey = "test-key",
        };
        config = config with { Agents = [.. config.Agents.Select(a => a with { Model = model })] };

        var tracker = new ChangeTracker(LogPath);
        var chat = new ChatClientFactory();
        _disposables.Add(chat);
        return new AgentOrchestrator(
            config,
            new AgentFactory(chat, registry ?? new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults(), config.Security, changeTracker: tracker,
                artifactGuard: ArtifactWriteGuard.For(config.Contracts, config.Validation?.BriefPath)),
            new StrategyFactory(),
            NullLogger<AgentOrchestrator>.Instance,
            changeTracker: tracker);
    }

    private readonly List<IDisposable> _disposables = [];
}
