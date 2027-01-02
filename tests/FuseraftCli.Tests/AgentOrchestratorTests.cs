using System.Text.Json;
using Microsoft.Extensions.AI;
using fuseraft.Core.Models;
using fuseraft.Cli.Team;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure.Agents;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration;
using fuseraft.Orchestration.Context;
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

    // The session runner stops reading after a turn to compact, before the turn's handoff is checked, and
    // resumes from the checkpoint. The replayed turn had no tool calls, so anyFileWritten blocked a handoff
    // whose agent had written its files.
    [Fact]
    public async Task StreamAsync_ResumedAfterTheTurnThatHandedOff_ItsGateStillSeesTheWrites()
    {
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("You plan") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "end" })
            : req.Saw("Handoff blocked") ? ScriptedLlmServer.Turn.Say("blocked")
            : req.ToolResults == 0 ? ScriptedLlmServer.Turn.Call("write_file", new { path = Path.Combine(_dir, "notes.md"), content = "recon" })
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Planner" }));

        var orchestrator = Build(llm, """
            team: Recon
            agents:
              Recon:
                tools: [FileSystem]
                instructions: You recon.
              Planner:
                instructions: You plan.
            flow:
              start: Recon
              steps:
                Recon:
                  - to: Planner
                    requires: [anyFileWritten]
                Planner:
                  - to: end
            """);

        var prior = new List<AgentMessage>();
        await foreach (var msg in orchestrator.StreamAsync("Recon the project."))
        {
            prior.Add(msg);
            break;
        }

        var resumed = new List<AgentMessage>();
        await foreach (var msg in orchestrator.StreamAsync("Recon the project.", prior))
            resumed.Add(msg);

        Assert.True(File.Exists(Path.Combine(_dir, "notes.md")));
        Assert.Equal("Planner", Assert.Single(resumed).AgentName);
        Assert.True(orchestrator.ReachedEnd);
    }

    [Fact]
    public void EvidenceOf_KeepsCallsAndShortenedResults_DropsReasoning()
    {
        var bulk = new string('x', AgentOrchestrator.EvidenceResultChars * 3);
        var kept = AgentOrchestrator.EvidenceOf(
        [
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("thinking"), new FunctionCallContent("c1", "read_file")]) { AuthorName = "Dev" },
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", bulk)]),
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("only thinking")]),
        ]);

        Assert.Equal(2, kept.Count);
        Assert.Equal("Dev", kept[0].AuthorName);
        Assert.IsType<FunctionCallContent>(Assert.Single(kept[0].Contents));
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(kept[1].Contents));
        Assert.True(result.Result!.ToString()!.Length < bulk.Length);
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

    // Branches run at once and share one tracker; a consumer that stops once the batch is whole (to compact)
    // must find every branch's commands, each under its own agent.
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
            if (msg.Parallel is { History: not null }) break;

        var commands = ReadLog().Entries.SelectMany(e => e.CommandsRun.Select(c => (e.Agent, c.Command))).ToList();
        Assert.Contains(commands, c => c.Agent == "Backend" && c.Command.Contains("backend-ran"));
        Assert.Contains(commands, c => c.Agent == "Frontend" && c.Command.Contains("frontend-ran"));
    }

    // Each run starts its own ACP agent programs. A compaction restart, a second `fuseraft run` in one build or a `serve`
    // daemon's next task kept the last run's running too, one more each time; the next run stops them first.
    [Fact]
    public async Task StreamAsync_StopsTheLastRunsAcpAgents_BeforeStartingItsOwn()
    {
        if (!OperatingSystem.IsLinux()) return;
        var marker = $"acp-{Guid.NewGuid():N}";
        var stub = Path.Combine(_dir, "acp-agent.py");
        File.WriteAllText(stub, ServeHostProcessLifecycleTests.AcpStub);
        await using var llm = new ScriptedLlmServer(_ => ScriptedLlmServer.Turn.Say("?"));
        var orchestrator = Build(llm, $$"""
            team: Remote
            agents:
              Coder:
                instructions: Code.
                acpAgent:
                  command: python3
                  args: ["{{stub}}", "{{marker}}", "ok", "{{_dir}}", "sleep 1"]
                  sandbox: none
            flow:
              start: Coder
              steps:
                Coder:
                  - to: end
                    name: approve
            """);
        try
        {
            await foreach (var _ in orchestrator.StreamAsync("First.")) { }
            Assert.Single(ProcFs.Matching(marker));

            await foreach (var _ in orchestrator.StreamAsync("Second.")) { }

            Assert.Single(ProcFs.Matching(marker));
        }
        finally
        {
            foreach (var pid in ProcFs.Matching(marker))
                try { System.Diagnostics.Process.GetProcessById(pid).Kill(); } catch { }
        }
    }

    // A writer's bad overwrite of a gated artifact is refused in its own turn, not found at the next agent's gate. A
    // per-session artifact too: a serve build's path keeps {session_id} until the task's session is bound.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamAsync_OverwritingAGatedArtifactWithoutItsFields_IsRefusedInTheWritersTurn(bool perSession)
    {
        var artifactPath = perSession ? Path.Combine(_dir, "{session_id}", "brief.json") : Path.Combine(_dir, "brief.json");
        var brief = perSession ? Path.Combine(_dir, "abcd1234", "brief.json") : artifactPath;
        Directory.CreateDirectory(Path.GetDirectoryName(brief)!);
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
                path: {artifactPath}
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
        if (perSession) orchestrator.SetSessionId("abcd1234");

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

    // A provider caches a request's prefix. Each request an agent sends, on this turn or a later one, must start with
    // every message of the one before, with the same tool_choice, and name the session so a gateway keeps it on the
    // server holding that cache. A fork agent's directive came after the conversation and was dropped on its next
    // turn; a required agent sent tool_choice only on a turn's first request; neither named the session.
    [Fact]
    public async Task EachAgentRequest_ExtendsItsPreviousOne_AndNamesTheSession()
    {
        var checks = 0;
        await using var llm = new ScriptedLlmServer(req =>
        {
            var writer = req.SystemMentions("AGENT_W");
            var round = req.Messages.Reverse().TakeWhile(m => m?["role"]?.GetValue<string>() != "user")
                .Count(m => m?["role"]?.GetValue<string>() == "assistant");
            if (round == 0) return ScriptedLlmServer.Turn.Call("shell_run", new { command = $"echo {(writer ? "write" : "check")}" });
            if (writer) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Checker", goal = $"check pass {checks}" });
            return ScriptedLlmServer.Turn.Call("handoff", checks++ < 2
                ? new { route_keyword = "again", goal = $"redo pass {checks}" }
                : new { route_keyword = "done", goal = "finished" });
        });

        var orchestrator = Build(llm, """
            team: Pair
            agents:
              Writer:
                tools: [Shell]
                sees: fork
                instructions: AGENT_W. Write it.
                advanced:
                  functionChoice: required
              Checker:
                tools: [Shell]
                sees: fork
                instructions: AGENT_C. Check it.
            flow:
              start: Writer
              steps:
                Writer:
                  - to: Checker
                Checker:
                  - to: Writer
                    name: again
                  - to: end
                    name: done
            """);
        orchestrator.SetSessionId("cache-session");

        await foreach (var _ in orchestrator.StreamAsync("Write and check.")) { }

        Assert.Equal(3, checks);
        Assert.All(llm.Requests, r => Assert.Equal("cache-session", r.Headers["x-litellm-session-id"]));
        foreach (var agent in new[] { "AGENT_W", "AGENT_C" })
        {
            var requests = llm.Requests.Where(r => r.SystemMentions(agent)).ToList();
            Assert.True(requests.Count >= 6, $"{agent}: {requests.Count} requests");
            for (var i = 1; i < requests.Count; i++)
            {
                var before = requests[i - 1].Messages.Select(m => m!.ToJsonString()).ToList();
                var after = requests[i].Messages.Select(m => m!.ToJsonString()).ToList();
                Assert.True(after.Count > before.Count && before.SequenceEqual(after.Take(before.Count)),
                    $"{agent} request {i} doesn't extend request {i - 1}");
                Assert.Equal(requests[0].Body["tool_choice"]?.ToJsonString(), requests[i].Body["tool_choice"]?.ToJsonString());
            }
        }
    }

    // A reviewer with the default `sees: handoff` must judge the work from the handoff and the artifact, not from the
    // generator's transcript: the generator's own text, its tool calls and results, its instructions and an earlier
    // agent's turns must never reach the reviewer's request. Its own earlier verdict is the one thing it keeps.
    [Fact]
    public async Task HandoffReviewer_IsSentTheHandoffAndArtifact_NeverTheGeneratorsTranscript()
    {
        var patch = Path.Combine(_dir, "patch.md");
        var reviews = 0;
        await using var llm = new ScriptedLlmServer(req =>
        {
            var done = req.Messages.Reverse().TakeWhile(m => m?["role"]?.GetValue<string>() != "user")
                .Count(m => m?["role"]?.GetValue<string>() == "tool");
            if (req.SystemMentions("AGENT_PLANNER"))
                return new ScriptedLlmServer.Turn("PLANNER_PRIVATE musing about options.",
                    [("handoff", JsonSerializer.Serialize(new { route_keyword = "Coder", goal = "Implement the parser fix." }))]);
            if (req.SystemMentions("AGENT_CODER"))
                return done switch
                {
                    0 => ScriptedLlmServer.Turn.Call("write_file", new { path = patch, content = "ARTIFACT_DIFF_BODY" }),
                    1 => ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo CODER_TOOL_OUTPUT" }),
                    _ => new ScriptedLlmServer.Turn("CODER_PRIVATE_THOUGHT: I skipped the edge case, hope nobody notices.",
                        [("handoff", JsonSerializer.Serialize(new { route_keyword = "Reviewer", goal = $"REVIEW_GOAL_{reviews}" }))]),
                };
            return reviews++ == 0
                ? new ScriptedLlmServer.Turn("REVIEWER_OWN_VERDICT: needs the edge case.",
                    [("handoff", JsonSerializer.Serialize(new { route_keyword = "revise", goal = "Handle the edge case." }))])
                : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "approve" });
        });

        var orchestrator = Build(llm, $$"""
            team: Review
            artifacts:
              patch:
                path: {{patch}}
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan it.
              Coder:
                tools: [FileSystem, Shell]
                writes: [patch]
                instructions: AGENT_CODER. Write the patch.
              Reviewer:
                reads: [patch]
                instructions: AGENT_REVIEWER. Review the patch.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                Coder:
                  - to: Reviewer
                Reviewer:
                  - to: Coder
                    name: revise
                  - to: end
                    name: approve
            """, productionContext: true);

        await foreach (var _ in orchestrator.StreamAsync("Fix the parser.")) { }

        var reviewer = llm.Requests.Where(r => r.SystemMentions("AGENT_REVIEWER")).ToList();
        foreach (var r in reviewer)
        {
            Assert.True(r.Saw("ARTIFACT_DIFF_BODY"), "reviewer wasn't sent the patch artifact");
            foreach (var leak in new[] { "CODER_PRIVATE_THOUGHT", "CODER_TOOL_OUTPUT", "echo CODER", "PLANNER_PRIVATE", "AGENT_CODER", "AGENT_PLANNER" })
                Assert.False(r.Saw(leak) || r.SystemMentions(leak), $"reviewer request carried {leak}");
            Assert.DoesNotContain(r.Messages, m => m?["role"]?.GetValue<string>() == "tool");
            Assert.DoesNotContain(r.Messages, m => m?["tool_calls"] is not null);
        }

        Assert.True(orchestrator.ReachedEnd);
        Assert.Equal(2, reviewer.Count);
        Assert.True(reviewer[0].Saw("REVIEW_GOAL_0"));
        Assert.DoesNotContain(reviewer[0].Messages, m => m?["role"]?.GetValue<string>() == "assistant");
        Assert.True(reviewer[1].Saw("REVIEW_GOAL_1"));
        Assert.True(reviewer[1].Saw("REVIEWER_OWN_VERDICT"), "reviewer lost its own earlier verdict");
    }

    // A critique escalation is injected after the Reviewer's turn, for the Coder it sends back. A handoff agent picks up
    // corrections that follow its own turn, so the escalation reached the Reviewer and never the Coder.
    [Fact]
    public async Task CritiqueEscalation_ReachesTheReviseTarget_NotTheReviewer()
    {
        var reviews = 0;
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_CODER")
                ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Reviewer", goal = "Review the patch." })
                : ScriptedLlmServer.Turn.Call("handoff", reviews++ < 2
                    ? new { route_keyword = "revise", goal = "Handle the edge case." }
                    : new { route_keyword = "approve", goal = "done" }));

        var orchestrator = Build(llm, """
            team: Review
            agents:
              Coder:
                instructions: AGENT_CODER. Write the patch.
              Reviewer:
                instructions: AGENT_REVIEWER. Review the patch.
            flow:
              start: Coder
              steps:
                Coder:
                  - to: Reviewer
                Reviewer:
                  - to: Coder
                    name: revise
                    maxRevisits: 1
                  - to: end
                    name: approve
            """, productionContext: true);

        await foreach (var _ in orchestrator.StreamAsync("Fix the parser.")) { }

        var coder = llm.Requests.Where(r => r.SystemMentions("AGENT_CODER")).ToList();
        var reviewer = llm.Requests.Where(r => r.SystemMentions("AGENT_REVIEWER")).ToList();
        Assert.DoesNotContain(reviewer, r => r.Saw("CRITIQUE ESCALATION"));
        Assert.True(orchestrator.ReachedEnd);
        Assert.Equal(3, coder.Count);
        Assert.False(coder[1].Saw("CRITIQUE ESCALATION"), "escalation reached the Coder before the limit");
        Assert.True(coder[2].Saw("CRITIQUE ESCALATION"), "the Coder sent back past maxRevisits wasn't told");
    }

    // RECOVERY ACTIVATED follows the stuck agent's turn but is written for the onStuck agent called in.
    [Fact]
    public async Task RecoveryCorrection_ReachesTheOnStuckAgent_NotTheStuckOne()
    {
        var file = Path.Combine(_dir, "fix.txt");
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_TESTER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done", goal = "done" })
            : req.ToolResults == 0 ? ScriptedLlmServer.Turn.Call("write_file", new { path = file, content = "fixed" })
            : ScriptedLlmServer.Turn.Say("Fixed it."));

        var orchestrator = Build(llm, """
            team: Rescue
            agents:
              Tester:
                instructions: AGENT_TESTER. Test it.
              Developer:
                tools: [FileSystem]
                instructions: AGENT_DEVELOPER. Fix what the tester can't.
            flow:
              start: Tester
              steps:
                Tester:
                  - to: end
                    name: done
                    requires: [anyFileWritten]
                    onStuck: Developer
            limits:
              maxTurns: 8
            """, productionContext: true);

        try { await foreach (var _ in orchestrator.StreamAsync("Test the parser.")) { } }
        catch (fuseraft.Core.Exceptions.ValidatorStuckException) { }

        var developer = llm.Requests.Where(r => r.SystemMentions("AGENT_DEVELOPER")).ToList();
        var tester = llm.Requests.Where(r => r.SystemMentions("AGENT_TESTER")).ToList();
        Assert.NotEmpty(developer);
        Assert.True(developer[0].Saw("RECOVERY ACTIVATED"), "the onStuck agent wasn't told why it was called in");
        Assert.DoesNotContain(tester, r => r.Saw("RECOVERY ACTIVATED"));
    }

    // A verifier finding follows the verifier's turn but is for the agent it audited.
    [Fact]
    public async Task VerifierFinding_ReachesTheAuditedAgent_NotTheVerifierOrReviewer()
    {
        var reviews = 0;
        var audits = 0;
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_CODER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Reviewer", goal = "Review the patch." })
            : req.SystemMentions("AGENT_VERIFIER") ? ScriptedLlmServer.Turn.Say(audits++ == 0 ? "INCONSISTENCY: the Coder claimed tests ran." : "All consistent.")
            : ScriptedLlmServer.Turn.Call("handoff", reviews++ < 2
                ? new { route_keyword = "revise", goal = "Handle the edge case." }
                : new { route_keyword = "approve", goal = "done" }));

        var orchestrator = Build(llm, """
            team: Audited
            agents:
              Coder:
                instructions: AGENT_CODER. Write the patch.
              Reviewer:
                instructions: AGENT_REVIEWER. Review the patch.
              Verifier:
                instructions: AGENT_VERIFIER. Audit claims.
            flow:
              start: Coder
              steps:
                Coder:
                  - to: Reviewer
                Reviewer:
                  - to: Coder
                    name: revise
                  - to: end
                    name: approve
            advanced:
              verifier:
                agentName: Verifier
                everyNTurns: 2
                findingsKeyword: INCONSISTENCY
            """, productionContext: true);

        await foreach (var _ in orchestrator.StreamAsync("Fix the parser.")) { }

        Assert.True(orchestrator.ReachedEnd);
        var coder = llm.Requests.Where(r => r.SystemMentions("AGENT_CODER")).ToList();
        var verifier = llm.Requests.Where(r => r.SystemMentions("AGENT_VERIFIER")).ToList();
        Assert.Equal(3, coder.Count);
        Assert.True(verifier.Count >= 2, $"{verifier.Count} verifier runs");
        Assert.True(coder[2].Saw("VERIFICATION FINDING"), "the audited Coder wasn't sent the finding");
        Assert.DoesNotContain(verifier, r => r.Saw("VERIFICATION FINDING"));
        Assert.DoesNotContain(llm.Requests.Where(r => r.SystemMentions("AGENT_REVIEWER")), r => r.Saw("VERIFICATION FINDING"));
        Assert.DoesNotContain(llm.Requests, r => r.Body.ToJsonString().Contains("correction_for"));
    }

    // A run restarts from its checkpoint after a turn, to compact or on `run --resume`, and the checkpoint held turns
    // only: a correction still waiting for its agent was gone. Here the verifier's finding for the Coder is pending
    // when the run restarts; it must reach the Coder's next turn exactly once, on the same orchestrator or a new one,
    // however many restarts come first, and never come back once the Coder has had it.
    public static TheoryData<string, bool> RestartPoints => new()
    {
        { "after the finding", false }, { "after the finding", true },
        { "twice before the Coder runs", false }, { "twice before the Coder runs", true },
        { "after the Coder had it", false }, { "after the Coder had it", true },
    };

    [Theory]
    [MemberData(nameof(RestartPoints))]
    public async Task PendingCorrection_SurvivesARestart_AndReachesItsAgentOnce(string restart, bool newProcess)
    {
        var reviews = 0;
        var audits = 0;
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_CODER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Reviewer", goal = "Review the patch." })
            : req.SystemMentions("AGENT_VERIFIER") ? ScriptedLlmServer.Turn.Say(audits++ == 0 ? "INCONSISTENCY: the Coder claimed tests ran." : "All consistent.")
            : ScriptedLlmServer.Turn.Call("handoff", reviews++ < 3
                ? new { route_keyword = "revise", goal = "Handle the edge case." }
                : new { route_keyword = "approve", goal = "done" }));

        var found = false;
        var reviewedAfter = false;
        var coderAfter = false;
        bool RestartAfter(AgentMessage m)
        {
            if (!found && m.Content.Contains("INCONSISTENCY"))
                return (found = true) && restart != "after the Coder had it";
            if (found && restart == "twice before the Coder runs" && !reviewedAfter && m.AgentName == "Reviewer")
                return reviewedAfter = true;
            if (found && restart == "after the Coder had it" && !coderAfter && m.AgentName == "Coder")
                return coderAfter = true;
            return false;
        }

        var orchestrator = await RunWithRestartsAsync(llm, """
            team: Audited
            agents:
              Coder:
                instructions: AGENT_CODER. Write the patch.
              Reviewer:
                instructions: AGENT_REVIEWER. Review the patch.
              Verifier:
                instructions: AGENT_VERIFIER. Audit claims.
            flow:
              start: Coder
              steps:
                Coder:
                  - to: Reviewer
                Reviewer:
                  - to: Coder
                    name: revise
                  - to: end
                    name: approve
            advanced:
              verifier:
                agentName: Verifier
                everyNTurns: 2
                findingsKeyword: INCONSISTENCY
            """, "Fix the parser.", RestartAfter, newProcess);

        static int Count(ScriptedLlmServer.Request r, string text) =>
            r.Messages.Sum(m => m!.ToJsonString().Split(text).Length - 1);

        Assert.True(found && orchestrator.ReachedEnd);
        var coder = llm.Requests.Where(r => r.SystemMentions("AGENT_CODER")).ToList();
        Assert.Equal(4, coder.Count);
        Assert.Equal([0, 0, 1, 0], coder.Select(r => Count(r, "VERIFICATION FINDING")));
        Assert.DoesNotContain(llm.Requests.Where(r => !r.SystemMentions("AGENT_CODER")), r => r.Saw("VERIFICATION FINDING"));
    }

    // The last agent turn's set is what was still waiting: a human message saved after it doesn't hide it, and an older
    // turn's set is never restored once a later turn shows it was delivered.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Resume_RestoresOnlyTheLastAgentTurnsPendingCorrections(bool lastTurnHasIt, int expected)
    {
        await using var llm = new ScriptedLlmServer(_ => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "end" }));
        var orchestrator = Build(llm, """
            team: Solo
            agents:
              Dev:
                instructions: AGENT_DEV. Do it.
            flow:
              start: Dev
              steps:
                Dev:
                  - to: end
            """, productionContext: true);

        PendingCorrection[] pending = [new("Dev", "VERIFICATION FINDING [Verifier]: PENDING_FOR_DEV")];
        List<AgentMessage> prior =
        [
            new() { AgentName = "Dev", Content = "first pass", TurnIndex = 0, PendingCorrections = pending },
            new() { AgentName = "Dev", Content = "second pass", TurnIndex = 1, PendingCorrections = lastTurnHasIt ? pending : null },
            new() { AgentName = AgentNames.Human, Content = "keep going", Role = MessageRole.User, TurnIndex = 2 },
        ];

        await foreach (var _ in orchestrator.StreamAsync("Do it.", prior)) { }

        var dev = llm.Requests.First(r => r.SystemMentions("AGENT_DEV"));
        Assert.Equal(expected, dev.Messages.Sum(m => m!.ToJsonString().Split("PENDING_FOR_DEV").Length - 1));
    }

    // A periodic verifier runs after a turn and before that turn's handoff is checked, so a gate failure's correction
    // came right after the verifier's turn: it went to the Verifier, and the Coder ran again without being told why.
    [Fact]
    public async Task GateCorrection_AfterAVerifierTurn_StillReachesTheAgentThatFailed()
    {
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_VERIFIER") ? ScriptedLlmServer.Turn.Say("All consistent.")
            : req.SystemMentions("AGENT_PLANNER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Coder", goal = "Write it." })
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done", goal = "done" }));

        var orchestrator = Build(llm, """
            team: Gated
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan it.
              Coder:
                instructions: AGENT_CODER. Write the patch.
              Verifier:
                instructions: AGENT_VERIFIER. Audit claims.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                Coder:
                  - to: end
                    name: done
                    requires: [anyFileWritten]
            limits:
              maxTurns: 6
            advanced:
              verifier:
                agentName: Verifier
                everyNTurns: 1
            """, productionContext: true);

        try { await foreach (var _ in orchestrator.StreamAsync("Fix the parser.")) { } }
        catch (fuseraft.Core.Exceptions.ValidatorStuckException) { }

        var coder = llm.Requests.Where(r => r.SystemMentions("AGENT_CODER")).ToList();
        Assert.True(coder.Count >= 2, $"{coder.Count} Coder requests");
        Assert.All(coder.Skip(1), r => Assert.True(r.Saw("fuseraft:blocked Coder"), "a re-run Coder wasn't told its handoff failed"));
        Assert.DoesNotContain(llm.Requests.Where(r => r.SystemMentions("AGENT_VERIFIER")), r => r.Saw("fuseraft:blocked Coder") || r.Saw("is blocked"));
    }

    // The missing-handoff nudge looked only at the last message: a verifier turn there, or a correction for another agent
    // put back after a restart, stopped it, so an agent that forgot to hand off ran again without being told.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingHandoffNudge_IsSentPastAVerifierTurnOrARestoredCorrection(bool restoredCorrectionLast)
    {
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_VERIFIER") ? ScriptedLlmServer.Turn.Say("INCONSISTENCY: no tests ran.")
            : req.SystemMentions("AGENT_PLANNER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Coder", goal = "Write it." })
            : ScriptedLlmServer.Turn.Say("I wrote it."));

        var orchestrator = Build(llm, $$"""
            team: Forgetful
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan it.
              Coder:
                instructions: AGENT_CODER. Write the patch.
              Verifier:
                instructions: AGENT_VERIFIER. Audit claims.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                Coder:
                  - to: end
                    name: done
            limits:
              maxTurns: 6
            {{(restoredCorrectionLast ? "" : "advanced:\n  verifier:\n    agentName: Verifier\n    everyNTurns: 1\n    findingsKeyword: INCONSISTENCY")}}
            """, productionContext: true);

        List<AgentMessage>? prior = null;
        if (restoredCorrectionLast)
        {
            orchestrator.SetResumeStateName("Coder");
            prior =
            [
                new() { AgentName = "Planner", Content = "Coder", TurnIndex = 0 },
                new() { AgentName = "Coder", Content = "I wrote it.", TurnIndex = 1,
                    PendingCorrections = [new("Planner", "CRITIQUE ESCALATION: for the planner")] },
            ];
        }

        try { await foreach (var _ in orchestrator.StreamAsync("Fix the parser.", prior)) { } }
        catch (fuseraft.Core.Exceptions.ValidatorStuckException) { }

        var coder = llm.Requests.Where(r => r.SystemMentions("AGENT_CODER")).ToList();
        Assert.NotEmpty(coder);
        var rerun = restoredCorrectionLast ? coder[0] : coder[1];
        Assert.True(rerun.Saw("ended without a handoff"), "the Coder ran again without the missing-handoff nudge");
    }

    // Routes may be written as a line of their own in a user message so a person can redirect. A correction is not a
    // person: the verifier's finding quoted a route name on its own line and took that route over the Coder's handoff.
    [Fact]
    public async Task CorrectionText_NeverTakesARoute()
    {
        var audits = 0;
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_VERIFIER") ? ScriptedLlmServer.Turn.Say(audits++ == 0 ? "INCONSISTENCY: should it be dropped?\nabandon" : "All consistent.")
            : req.SystemMentions("AGENT_PLANNER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Coder", goal = "Write it." })
            : req.SystemMentions("AGENT_CODER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Reviewer", goal = "Review it." })
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "approve", goal = "done" }));

        var orchestrator = Build(llm, """
            team: Audited
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan it.
              Coder:
                instructions: AGENT_CODER. Write the patch.
              Reviewer:
                instructions: AGENT_REVIEWER. Review the patch.
              Verifier:
                instructions: AGENT_VERIFIER. Audit claims.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                Coder:
                  - to: Reviewer
                  - to: end
                    name: abandon
                Reviewer:
                  - to: end
                    name: approve
            advanced:
              verifier:
                agentName: Verifier
                everyNTurns: 1
                findingsKeyword: INCONSISTENCY
            """, productionContext: true);

        await foreach (var _ in orchestrator.StreamAsync("Fix the parser.")) { }

        Assert.True(audits > 0);
        Assert.True(orchestrator.ReachedEnd);
        Assert.Equal("Reviewer", orchestrator.FinishedBy);
    }

    // What SessionRunner does at a restart: stop reading after the message, save the checkpoint with the state
    // machine's position (CompactionCoordinator), load it, and point the orchestrator at it (RunCommand.ApplyResumeState).
    private async Task<AgentOrchestrator> RunWithRestartsAsync(
        ScriptedLlmServer llm, string teamYaml, string task, Func<AgentMessage, bool> restartAfter, bool newProcess)
    {
        var store = new fuseraft.Infrastructure.Memory.JsonSessionStore(
            NullLogger<fuseraft.Infrastructure.Memory.JsonSessionStore>.Instance, Path.Combine(_dir, "sessions"));
        var checkpoint = new SessionCheckpoint { SessionId = "0e5ca1ab", Task = task, ConfigPath = "team.yaml" };
        var orchestrator = Build(llm, teamYaml, productionContext: true);
        for (var restarts = 0; restarts < 10; restarts++)
        {
            var stopped = false;
            await foreach (var msg in orchestrator.StreamAsync(task, checkpoint.Messages))
            {
                checkpoint.Messages.Add(msg);
                await store.SaveAsync(checkpoint);
                if (stopped = restartAfter(msg)) break;
            }
            if (!stopped) return orchestrator;

            if (orchestrator.CurrentSnapshotter is StateMachineSelectionStrategy machine)
            {
                checkpoint.CurrentStateName = (await machine.SnapshotAsync()).CurrentStateName;
                checkpoint.StateMachineState = machine.TakeCheckpointState();
                await store.SaveAsync(checkpoint);
            }
            checkpoint = (await store.LoadAsync("0e5ca1ab"))!;
            if (newProcess) orchestrator = Build(llm, teamYaml, productionContext: true);
            fuseraft.Cli.Commands.RunCommand.ApplyResumeState(orchestrator, checkpoint);
        }
        throw new InvalidOperationException("the run kept restarting");
    }

    private string LogPath => Path.Combine(_dir, "changes.json");

    private ChangeLog ReadLog() => JsonSerializer.Deserialize<ChangeLog>(File.ReadAllText(LogPath),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private AgentOrchestrator Build(ScriptedLlmServer llm, string teamYaml, PluginRegistry? registry = null, bool productionContext = false)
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
        // As OrchestratorBuilder wires it: one ContextAssembler shared by the orchestrator and the pipeline.
        var assembler = productionContext ? new ContextAssembler(changeLogPath: LogPath) : null;
        return new AgentOrchestrator(
            config,
            new AgentFactory(chat, registry ?? new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults(), config.Security, changeTracker: tracker,
                artifactGuard: ArtifactWriteGuard.For(config.Contracts, config.Validation?.BriefPath)),
            new StrategyFactory(),
            NullLogger<AgentOrchestrator>.Instance,
            changeTracker: tracker,
            contextAssembler: assembler,
            contextPipeline: assembler is null ? null : new ContextAssemblyPipeline(contextAssembler: assembler));
    }

    private readonly List<IDisposable> _disposables = [];
}
