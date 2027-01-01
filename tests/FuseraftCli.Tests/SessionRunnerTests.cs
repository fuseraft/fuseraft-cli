using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli;
using fuseraft.Core;
using fuseraft.Core.Exceptions;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Config;
using fuseraft.Orchestration;
using fuseraft.Orchestration.Context;
using Moq;

namespace FuseraftCli.Tests;

/// <summary>
/// Tests for <see cref="SessionRunner"/> error-handling paths that do not require live LLM calls.
///
/// <para>
/// Isolates <c>FUSERAFT_HOME</c> to a throwaway temp dir for the crash-dump test below. Without
/// this, the test read/wrote the real user's <c>~/.fuseraft/crashdump</c>, and — because
/// <see cref="FuseraftPaths.GlobalCrashDumps"/> re-reads the env var on every access rather than
/// caching it — a concurrently-running test in a different xUnit collection that also mutates
/// <c>FUSERAFT_HOME</c> (e.g. <see cref="ReplForkTodoPersistenceTests"/>) could flip the resolved
/// path between this test's "before" snapshot, the actual dump write, and its "after" assertion,
/// so the dump landed somewhere the assertion never looked. That produced an intermittent
/// "Assert.NotEmpty() Failure: Collection was empty" with no relation to the code under test.
/// </para>
/// </summary>
[Collection("FuseraftHomeEnv")]
public sealed class SessionRunnerTests : IDisposable
{
    private readonly Mock<ISessionStore>         _store    = new();
    private readonly Mock<IHumanApprovalService> _approval = new();

    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string  _tempHome     = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");

    public SessionRunnerTests()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _tempHome);

        _store.Setup(s => s.SaveAsync(It.IsAny<SessionCheckpoint>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true);
    }

    private SessionRunner MakeRunner(IOrchestrator orchestrator) => new(
        orchestrator,
        compactor:      null,
        _store.Object,
        _approval.Object,
        eventEmitter:   null,
        telemetry:      null,
        modelIdByAgent: new Dictionary<string, string>());

    private SessionRunner MakeRunnerWithEmitter(
        IOrchestrator orchestrator,
        EventEmitter emitter,
        int maxIterations = 0) => new(
        orchestrator,
        compactor:      null,
        _store.Object,
        _approval.Object,
        eventEmitter:   emitter,
        telemetry:      null,
        modelIdByAgent: new Dictionary<string, string>(),
        maxIterations:  maxIterations,
        quiet:          true);

    private static SessionCheckpoint MakeCheckpoint() => new()
    {
        SessionId  = Guid.NewGuid().ToString("N")[..8],
        Task       = "test task",
        ConfigPath = string.Empty,
    };

    // -----------------------------------------------------------------------
    // Unexpected exception in StreamAsync → crash dump written
    // -----------------------------------------------------------------------

    [Fact]
    public async Task RunAsync_UnexpectedException_WritesCrashDump()
    {
        var runner = MakeRunner(new ThrowingOrchestrator(new InvalidOperationException("plugin exploded")));

        await runner.RunAsync("task", MakeCheckpoint(), hitlMode: false, showTools: false, CancellationToken.None);

        // _tempHome is a fresh directory this test instance owns exclusively, so any dump
        // found here is unambiguously the one this run wrote — no before/after diffing needed.
        Assert.True(Directory.Exists(FuseraftPaths.GlobalCrashDumps));
        Assert.NotEmpty(Directory.GetFiles(FuseraftPaths.GlobalCrashDumps, "*.json"));
    }

    [Fact]
    public void FaultResumeLine_NoCompletedTurns_DoesNotClaimProgressWasSaved()
    {
        var line = SessionRunner.FaultResumeLine("abc123", completedTurns: 0, "fuseraft run --resume abc123");

        Assert.DoesNotContain("saved", line);
        Assert.Contains("No agent turns ran", line);
        Assert.Contains("fuseraft run --resume abc123", line);
    }

    [Fact]
    public void FaultResumeLine_AfterCompletedTurns_SaysTheSessionWasSaved()
    {
        var line = SessionRunner.FaultResumeLine("abc123", completedTurns: 2, "fuseraft run --resume abc123");

        Assert.Contains("saved — resume with", line);
        Assert.Contains("fuseraft run --resume abc123", line);
    }

    [Fact]
    public async Task RunAsync_UnexpectedException_ReturnsFailureWithMessage()
    {
        const string message = "something broke";
        var runner = MakeRunner(new ThrowingOrchestrator(new InvalidOperationException(message)));

        var result = await runner.RunAsync("task", MakeCheckpoint(), hitlMode: false, showTools: false, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(message, result.ErrorMessage);
    }

    // -----------------------------------------------------------------------
    // Event wiring: emitted EventTypes constants
    // -----------------------------------------------------------------------

    [Fact]
    public async Task RunAsync_OperationCancelled_EmitsCancellationRequested()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            using var emitter = new EventEmitter(tmp);
            var tcs = new TaskCompletionSource();
            emitter.RegisterHook(new SignalOnEventHook(EventTypes.CancellationRequested, tcs));

            var runner = MakeRunnerWithEmitter(
                new ThrowingOrchestrator(new OperationCanceledException()), emitter);

            await runner.RunAsync("task", MakeCheckpoint(), hitlMode: false, showTools: false, CancellationToken.None);

            // CancellationRequested is fire-and-forget; wait for the hook to signal completion.
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    [Fact]
    public async Task RunAsync_MaxIterationsHit_EmitsMaxTurnsExceeded()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            using var emitter = new EventEmitter(tmp);
            var runner = MakeRunnerWithEmitter(new EmptyOrchestrator(), emitter, maxIterations: 1);

            var checkpoint = MakeCheckpoint();
            checkpoint.Messages.Add(new AgentMessage
            {
                AgentName = "Agent",
                Content   = "done",
                Role      = "assistant",
                TurnIndex = 0,
            });

            await runner.RunAsync("task", checkpoint, hitlMode: false, showTools: false, CancellationToken.None);

            var events = await ReadEventTypesAsync(tmp);
            Assert.Contains(EventTypes.MaxTurnsExceeded, events);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    private static AgentMessage Turn(int index, int? fanOutItem = null) =>
        new() { AgentName = "Agent", Content = "done", Role = "assistant", TurnIndex = index, FanOutItem = fanOutItem };

    [Fact]
    public async Task RunAsync_FlowEndsOnTheLastAllowedTurn_Succeeds()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            using var emitter = new EventEmitter(tmp);
            var runner = MakeRunnerWithEmitter(new EmptyOrchestrator(reachedEnd: true), emitter, maxIterations: 1);
            var checkpoint = MakeCheckpoint();
            checkpoint.Messages.Add(Turn(0));

            var result = await runner.RunAsync("task", checkpoint, hitlMode: false, showTools: false, CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.DoesNotContain(EventTypes.MaxTurnsExceeded, await ReadEventTypesAsync(tmp));
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    [Fact]
    public async Task RunAsync_FanOutItems_CountAsOneTurn()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            using var emitter = new EventEmitter(tmp);
            var runner = MakeRunnerWithEmitter(new EmptyOrchestrator(), emitter, maxIterations: 2);
            var checkpoint = MakeCheckpoint();
            checkpoint.Messages.AddRange([Turn(0, 1), Turn(1, 2), Turn(2, 3)]);

            await runner.RunAsync("task", checkpoint, hitlMode: false, showTools: false, CancellationToken.None);

            Assert.DoesNotContain(EventTypes.MaxTurnsExceeded, await ReadEventTypesAsync(tmp));
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    // A ContextExceeded-classified failure that recovers via compaction (HandleContextExceededAsync's
    // withCompactor:true branch) never calls RecordMessageAsync — no AgentMessage was produced —
    // so _totalAssistantTurnCount would never advance if this cycle didn't count toward
    // MaxIterations, letting an unfixable-by-compaction config (e.g. tool-schema overhead alone
    // already over budget) retry forever. Uses a real ThrowingOrchestrator that always throws the
    // same ContextExceeded-classified exception, proving the loop still terminates via
    // MaxIterations rather than hanging (the test itself would time out if the fix regressed).
    [Fact]
    public async Task RunAsync_ContextExceededEveryTurn_StillTerminatesViaMaxIterations()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            using var emitter = new EventEmitter(tmp);
            var compactor = new ConversationCompactor(
                new NoOpChatClient(),
                new CompactionConfig { Mode = "window", TokenBudget = 1 },
                NullLogger<ConversationCompactor>.Instance);

            var runner = new SessionRunner(
                new ThrowingOrchestrator(new InvalidOperationException("maximum context exceeded")),
                compactor,
                _store.Object,
                _approval.Object,
                eventEmitter:   emitter,
                telemetry:      null,
                modelIdByAgent: new Dictionary<string, string>(),
                maxIterations:  3,
                quiet:          true);

            await runner.RunAsync("task", MakeCheckpoint(), hitlMode: false, showTools: false, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));

            var events = await ReadEventTypesAsync(tmp);
            Assert.Contains(EventTypes.MaxTurnsExceeded, events);
            Assert.True(events.Count(e => e == EventTypes.ContextExceededRecovery) >= 3);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    private sealed class NoOpChatClient : IChatClient
    {
        public ChatClientMetadata Metadata => new("test", null!, "stub");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Not expected to be called by this test.");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Not expected to be called by this test.");

        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task RunAsync_AgentBlocked_WithRedirect_EmitsHitlResolved()
    {
        _approval
            .SetupSequence(a => a.PromptBlockerResolutionAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync("proceed")
            .ReturnsAsync((string?)null);

        var tmp = Path.GetTempFileName();
        try
        {
            using var emitter = new EventEmitter(tmp);
            var runner = MakeRunnerWithEmitter(
                new ThrowingOrchestrator(new AgentBlockedException("TestAgent", "stuck")), emitter);

            await runner.RunAsync("task", MakeCheckpoint(), hitlMode: false, showTools: false, CancellationToken.None);

            var events = await ReadEventTypesAsync(tmp);
            Assert.Contains(EventTypes.HitlResolved, events);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    [Fact]
    public async Task RunAsync_ValidatorStuck_WithRedirect_EmitsHitlResolved()
    {
        _approval
            .SetupSequence(a => a.PromptValidatorStuckAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>()))
            .ReturnsAsync("try again")
            .ReturnsAsync((string?)null);

        var tmp = Path.GetTempFileName();
        try
        {
            using var emitter = new EventEmitter(tmp);
            var runner = MakeRunnerWithEmitter(
                new ThrowingOrchestrator(new ValidatorStuckException("TestAgent", "RequireBrief", 3, "no brief")), emitter);

            await runner.RunAsync("task", MakeCheckpoint(), hitlMode: false, showTools: false, CancellationToken.None);

            var events = await ReadEventTypesAsync(tmp);
            Assert.Contains(EventTypes.HitlResolved, events);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    private static async Task<List<string>> ReadEventTypesAsync(string path)
    {
        if (!File.Exists(path)) return [];
        var result = new List<string>();
        foreach (var line in await File.ReadAllLinesAsync(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("event_type", out var et))
                result.Add(et.GetString() ?? "");
        }
        return result;
    }

    // -----------------------------------------------------------------------
    // Stub orchestrator that throws during StreamAsync
    // -----------------------------------------------------------------------

    private sealed class ThrowingOrchestrator(Exception ex) : IOrchestrator
    {
        // No-op event implementations: SessionRunner subscribes/unsubscribes these
        // during the spinner iteration; the throw happens before any events fire.
        public event Action<string>?                  AgentStarting    { add { } remove { } }
        public event Action<string, string, string?>? ToolCalling      { add { } remove { } }
        public event Action<string, int, int>?        TokenBudgetWarning { add { } remove { } }

        public Task<OrchestrationResult> RunAsync(
            string task,
            IReadOnlyList<AgentMessage>? priorHistory = null,
            CancellationToken cancellationToken = default)
            => Task.FromException<OrchestrationResult>(ex);

        public async IAsyncEnumerable<AgentMessage> StreamAsync(
            string task,
            IReadOnlyList<AgentMessage>? priorHistory = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
#pragma warning disable CS0162 // yield break is unreachable but required to make this an iterator
            throw ex;
            yield break;
#pragma warning restore CS0162
        }

        public void SetSessionId(string sessionId) { }
    }

    // Orchestrator that completes immediately without yielding any messages.
    private sealed class EmptyOrchestrator(bool reachedEnd = false) : IOrchestrator
    {
        public bool ReachedEnd => reachedEnd;

        public event Action<string>?                  AgentStarting    { add { } remove { } }
        public event Action<string, string, string?>? ToolCalling      { add { } remove { } }
        public event Action<string, int, int>?        TokenBudgetWarning { add { } remove { } }

        public Task<OrchestrationResult> RunAsync(
            string task,
            IReadOnlyList<AgentMessage>? priorHistory = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new OrchestrationResult { SessionId = "test", Succeeded = true });

        public async IAsyncEnumerable<AgentMessage> StreamAsync(
            string task,
            IReadOnlyList<AgentMessage>? priorHistory = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public void SetSessionId(string sessionId) { }
    }

    // Signals a TaskCompletionSource when a specific event type is observed via a hook.
    private sealed class SignalOnEventHook(string watchFor, TaskCompletionSource tcs) : IOrchestrationHook
    {
        public Task OnEventAsync(OrchestrationEvent evt, CancellationToken cancellationToken = default)
        {
            if (evt.EventType == watchFor) tcs.TrySetResult();
            return Task.CompletedTask;
        }
    }

    // A run continues where it stopped. A person's redirect restarts the stream in the same process, and a
    // cancelled session is resumed by a new one; both started the flow over from its first step, which ran
    // the Planner and Coder again (their replayed handoffs fired once more, with no turn markers to stop them).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedRun_ContinuesAtTheStepItStopped(bool cancelledAndResumed)
    {
        using var cts = new CancellationTokenSource();
        var cancelled = false;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Coder", goal = "Write it." });
            if (req.SystemMentions("AGENT_CODER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Reviewer", goal = "Review it." });
            if (cancelledAndResumed && !cancelled) { cancelled = true; cts.Cancel(); }
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "approve", goal = "done" });
        });

        var dir = Path.Combine(_tempHome, "run");
        Directory.CreateDirectory(dir);
        var teamPath = Path.Combine(dir, "team.yaml");
        File.WriteAllText(teamPath, """
            team: Pipeline
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Coder:
                instructions: AGENT_CODER. Code.
              Reviewer:
                instructions: AGENT_REVIEWER. Review.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                Coder:
                  - to: Reviewer
                Reviewer:
                  - to: end
                    name: approve
            """);
        var store = new fuseraft.Infrastructure.Memory.JsonSessionStore(
            NullLogger<fuseraft.Infrastructure.Memory.JsonSessionStore>.Instance, Path.Combine(dir, "sessions"));
        var checkpoint = new SessionCheckpoint { SessionId = "0e5ca1ab", Task = "Add a flag.", ConfigPath = teamPath };
        await store.SaveAsync(checkpoint);

        string? last = null;
        _approval.Setup(a => a.PromptContinueAsync())
                 .ReturnsAsync(() => last == "Coder" && !cancelledAndResumed ? "Keep the old flag working." : null);

        var orchestrator = BuildOrchestrator(llm, teamPath, dir);
        var result = await Runner(orchestrator, store, (m, _) => last = m.AgentName)
            .RunAsync(checkpoint.Task, checkpoint, hitlMode: !cancelledAndResumed, showTools: false, cts.Token);

        if (cancelledAndResumed)
        {
            Assert.Equal("Cancelled.", result.ErrorMessage);
            checkpoint = (await store.LoadAsync("0e5ca1ab"))!;
            orchestrator = BuildOrchestrator(llm, teamPath, dir);
            fuseraft.Cli.Commands.RunCommand.ApplyResumeState(orchestrator, checkpoint);
            result = await Runner(orchestrator, store).RunAsync(checkpoint.Task, checkpoint, hitlMode: false, showTools: false, CancellationToken.None);
        }

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("Reviewer", orchestrator.FinishedBy);
        // The cancelled Reviewer request is sent again on resume: one turn, two requests.
        var agents = llm.Requests
            .Select(r => r.SystemMentions("AGENT_PLANNER") ? "Planner" : r.SystemMentions("AGENT_CODER") ? "Coder" : "Reviewer")
            .ToList();
        Assert.Equal(["Planner", "Coder", "Reviewer"], agents.Where((a, i) => i == 0 || a != agents[i - 1]));
    }

    // A person who answers a stuck gate gives the agent another try. The restart checks the same handoff again, so the
    // count it saves must be the one the stuck check cleared, not the one it had before: that one stopped the run again
    // at once, before the agent saw the answer. The cap holds whatever type the re-check is classified as.
    [Fact]
    public async Task StuckGate_RedirectGivesTheAgentAnotherTry()
    {
        var answered = false;
        var dir = Path.Combine(_tempHome, "stuck");
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_PLANNER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Coder", goal = "Write it." })
            : answered && req.ToolResults == 0 ? ScriptedLlmServer.Turn.Call("write_file", new { path = Path.Combine(dir, "out.txt"), content = "done" })
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done", goal = "done" }));
        var (orchestrator, store, checkpoint) = await StartTeamAsync(llm, dir, """
            team: Gated
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Coder:
                tools: [FileSystem]
                instructions: AGENT_CODER. Code.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                Coder:
                  - to: end
                    name: done
                    requires: [anyFileWritten]
            advanced:
              failureHandling:
                maxConsecutiveContractFailures: 2
            """);
        var prompts = 0;
        _approval.Setup(a => a.PromptValidatorStuckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>()))
                 .ReturnsAsync(() => prompts++ == 0 && (answered = true) ? "Write the file before you hand off." : null);

        var result = await Runner(orchestrator, store).RunAsync(checkpoint.Task, checkpoint, hitlMode: false, showTools: false, CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(1, prompts);
        Assert.Equal("Coder", orchestrator.FinishedBy);
        Assert.Single(llm.Requests, r => r.SystemMentions("AGENT_PLANNER"));
    }

    // A person who answers a blocker has answered it: the restart must not stop again on the BLOCKED the agent wrote
    // before the answer. The flow's first agent already looped this way; any later one did once the restart kept the step.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedAgent_RedirectLetsItRunAgain(bool blockedAgentStarts)
    {
        var answered = false;
        var dir = Path.Combine(_tempHome, "blocked");
        await using var llm = new ScriptedLlmServer(req =>
            req.SystemMentions("AGENT_PLANNER") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "Coder", goal = "Write it." })
            : answered ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done", goal = "done" })
            : ScriptedLlmServer.Turn.Say("BLOCKED\nThere is no API key."));
        var (orchestrator, store, checkpoint) = await StartTeamAsync(llm, dir, $"""
            team: Blocked
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Coder:
                instructions: AGENT_CODER. Code.
            flow:
              start: {(blockedAgentStarts ? "Coder" : "Planner")}
              steps:
                Planner:
                  - to: Coder
                Coder:
                  - to: end
                    name: done
            """);
        var prompts = 0;
        _approval.Setup(a => a.PromptBlockerResolutionAsync(It.IsAny<string>(), It.IsAny<string>()))
                 .ReturnsAsync(() => prompts++ == 0 && (answered = true) ? "Use the sandbox key." : null);

        var result = await Runner(orchestrator, store).RunAsync(checkpoint.Task, checkpoint, hitlMode: false, showTools: false, CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(1, prompts);
        Assert.Equal("Coder", orchestrator.FinishedBy);
        Assert.Equal(blockedAgentStarts ? 0 : 1, llm.Requests.Count(r => r.SystemMentions("AGENT_PLANNER")));
    }

    // A run that stops between a parallel batch and its join gives the join agent what an unbroken run gives it: every
    // branch's result once, under its branch's name. Lost before: the merged results and the parallel marker were never
    // saved, and a stop after the first branch's message dropped the later branches' messages as well.
    [Theory]
    [InlineData("none", "handoff")]
    [InlineData("redirect", "handoff")]
    [InlineData("cancel", "handoff")]
    [InlineData("none", "conversation")]
    [InlineData("redirect", "conversation")]
    [InlineData("cancel", "conversation")]
    public async Task ParallelBatch_JoinGetsEveryBranchResultOnce_AcrossAStop(string stop, string joinSees)
    {
        var (llm, joins) = ParallelLlm(req =>
            req.SystemMentions("AGENT_A") ? "RESULT_FROM_A" : req.SystemMentions("AGENT_B") ? "RESULT_FROM_B" : null);
        await using var _ = llm;
        var (result, checkpoint) = await RunWithStopAsync(llm, stop, $"""
            team: Split
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              BranchA:
                instructions: AGENT_A. Do part A.
              BranchB:
                instructions: AGENT_B. Do part B.
              Joiner:
                sees: {joinSees}
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: [BranchA, BranchB]
                    name: split
                    join: Joiner
                Joiner:
                  - to: end
                    name: done
            """);

        Assert.True(result.Succeeded, result.ErrorMessage);
        var join = Assert.Single(joins);
        Assert.Equal(1, Occurrences(join, "--- BranchA ---\nRESULT_FROM_A"));
        Assert.Equal(1, Occurrences(join, "--- BranchB ---\nRESULT_FROM_B"));
        Assert.Equal(1, Occurrences(join, "RESULT_FROM_A"));
        Assert.Equal(1, Occurrences(join, "RESULT_FROM_B"));
        Assert.Single(llm.Requests, r => r.SystemMentions("AGENT_A"));
        Assert.Single(llm.Requests, r => r.SystemMentions("AGENT_B"));
        // Branch replies are saved as the branches finish, in whichever order that is.
        var turns = checkpoint.Messages.Where(m => m.Role == MessageRole.Assistant).Select(m => m.AgentName).ToList();
        Assert.Equal(["Lead", "BranchA", "BranchB", "Joiner"], [turns[0], .. turns[1..^1].Order(), turns[^1]]);
    }

    // A fan-out keeps each item's result with its item across a stop, and each item runs once.
    [Theory]
    [InlineData("none")]
    [InlineData("redirect")]
    [InlineData("cancel")]
    public async Task FanOut_JoinGetsEachItemsResultUnderItsItem_AcrossAStop(string stop)
    {
        var dir = Path.Combine(_tempHome, "fanout");
        Directory.CreateDirectory(dir);
        var plan = Path.Combine(dir, "plan.json");
        File.WriteAllText(plan, """{ "items": ["alpha", "beta", "gamma"] }""");
        var (llm, joins) = ParallelLlm(req =>
            !req.SystemMentions("AGENT_MAP") ? null
            : "MAPPED " + System.Text.RegularExpressions.Regex.Match(Text(req), @"Work on item \d of 3 from plan\.items:\n(\w+)").Groups[1].Value);
        await using var _ = llm;
        var (result, checkpoint) = await RunWithStopAsync(llm, stop, $"""
            team: Fan
            artifacts:
              plan: {"{"} path: {plan}, shape: {"{"} items: [string] {"}"} {"}"}
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              Mapper:
                instructions: AGENT_MAP. Map one item.
              Joiner:
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: Mapper
                    name: split
                    each: plan.items
                    join: Joiner
                Joiner:
                  - to: end
                    name: done
            """, dir);

        Assert.True(result.Succeeded, result.ErrorMessage);
        var join = Assert.Single(joins);
        string[] items = ["alpha", "beta", "gamma"];
        for (int i = 0; i < items.Length; i++)
        {
            Assert.Equal(1, Occurrences(join, $"--- Mapper (item {i + 1} of 3) ---\nMAPPED {items[i]}"));
            Assert.Equal(1, Occurrences(join, $"MAPPED {items[i]}"));
        }
        Assert.Equal(3, llm.Requests.Count(r => r.SystemMentions("AGENT_MAP")));
        Assert.Equal([(1, "MAPPED alpha"), (2, "MAPPED beta"), (3, "MAPPED gamma")],
            checkpoint.Messages.Where(m => m.AgentName == "Mapper").Select(m => (m.FanOutItem ?? 0, m.Content)).Order());
    }

    // Compaction after the batch, and again while the join agent is still on it, keeps the join's branch results: its
    // second compaction drops the reply that carried them, which used to leave the join agent's next try without them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelBatch_JoinKeepsItsBranchResults_ThroughCompaction(bool compacting)
    {
        var joinTurns = 0;
        var (llm, joins) = ParallelLlm(req =>
            req.SystemMentions("AGENT_A") ? "RESULT_FROM_A" : req.SystemMentions("AGENT_B") ? "RESULT_FROM_B" : null,
            joinReply: () => ++joinTurns < 3 ? ScriptedLlmServer.Turn.Say("Still combining.") : null);
        await using var _ = llm;
        var (orchestrator, store, checkpoint) = await StartTeamAsync(llm, Path.Combine(_tempHome, "compact"), """
            team: Split
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              BranchA:
                instructions: AGENT_A. Do part A.
              BranchB:
                instructions: AGENT_B. Do part B.
              Joiner:
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: [BranchA, BranchB]
                    name: split
                    join: Joiner
                Joiner:
                  - to: end
                    name: done
            """);
        var compactor = compacting
            ? new ConversationCompactor(new NoOpChatClient(), new CompactionConfig { Mode = "window", TokenBudget = 1 },
                NullLogger<ConversationCompactor>.Instance)
            : null;
        var events = Path.Combine(_tempHome, "compact", "events.jsonl");
        using var emitter = new EventEmitter(events);
        var runner = new SessionRunner(
            orchestrator, compactor, store, _approval.Object, emitter, telemetry: null,
            modelIdByAgent: new Dictionary<string, string>(), quiet: true);

        var result = await runner.RunAsync(checkpoint.Task, checkpoint, hitlMode: false, showTools: false, CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(compacting ? 2 : 0, (File.Exists(events) ? File.ReadLines(events) : []).Count(l => l.Contains($"\"{EventTypes.Compaction}\"", StringComparison.Ordinal)));
        Assert.Equal(3, joins.Count);
        Assert.All(joins, join =>
        {
            Assert.Equal(1, Occurrences(join, "--- BranchA ---\nRESULT_FROM_A"));
            Assert.Equal(1, Occurrences(join, "--- BranchB ---\nRESULT_FROM_B"));
        });
        Assert.Single(llm.Requests, r => r.SystemMentions("AGENT_A"));
        Assert.Single(llm.Requests, r => r.SystemMentions("AGENT_B"));
    }

    // A batch stopped while a branch is still working resumes with the goal the Lead handed off: replayed, the Lead's
    // handoff is only its route name, and the branches started again from that lost the goal.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelBatch_ResumedMidBatch_KeepsTheHandoffGoal(bool interrupted)
    {
        using var cts = new CancellationTokenSource();
        var cancelled = false;
        var joins = new List<string>();
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_LEAD"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "split", goal = "GOAL_7f3e: split the parser." });
            if (req.SystemMentions("AGENT_JOIN"))
            {
                lock (joins) joins.Add(Text(req));
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done", goal = "done" });
            }
            if (interrupted && req.SystemMentions("AGENT_B") && !cancelled) { cancelled = true; cts.Cancel(); }
            return ScriptedLlmServer.Turn.Say(req.SystemMentions("AGENT_A") ? "RESULT_FROM_A" : "RESULT_FROM_B");
        });
        var dir = Path.Combine(_tempHome, "goal");
        var checkpoint = await RunThenResumeAsync(llm, dir, cts, """
            team: Split
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              BranchA:
                instructions: AGENT_A. Do part A.
              BranchB:
                instructions: AGENT_B. Do part B.
              Joiner:
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: [BranchA, BranchB]
                    name: split
                    join: Joiner
                Joiner:
                  - to: end
                    name: done
            """);

        Assert.Equal(interrupted, cancelled);
        Assert.All(llm.Requests.Where(r => r.SystemMentions("AGENT_A") || r.SystemMentions("AGENT_B")),
            r => Assert.Contains("GOAL_7f3e", Text(r)));
        var join = Assert.Single(joins);
        Assert.Equal(1, Occurrences(join, "--- BranchA ---\nRESULT_FROM_A"));
        Assert.Equal(1, Occurrences(join, "--- BranchB ---\nRESULT_FROM_B"));
        Assert.Single(checkpoint.Messages, m => m.AgentName == "BranchA");
        Assert.Single(checkpoint.Messages, m => m.AgentName == "BranchB");
    }

    // A fan-out stopped part way resumes with the items it started with, though the list changed on disk since, and
    // doesn't run again an item whose result was saved. Before: the resume read the list again and ran every item anew.
    // A compaction before the resume (the checkpoint is over the per-turn budget) keeps the batch's snapshot.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FanOut_ResumedMidBatch_UsesItsOriginalItems_AndSkipsFinishedOnes(bool interrupted, bool compactOnResume)
    {
        var dir = Path.Combine(_tempHome, "drift");
        Directory.CreateDirectory(dir);
        var plan = Path.Combine(dir, "plan.json");
        File.WriteAllText(plan, """{ "items": ["alpha", "beta", "gamma"] }""");
        using var cts = new CancellationTokenSource();
        var cancelled = false;
        var joins = new List<string>();
        var mapped = new List<string>();
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_LEAD"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "split", goal = "GOAL_9c1d: map the docs." });
            if (req.SystemMentions("AGENT_JOIN"))
            {
                lock (joins) joins.Add(Text(req));
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done", goal = "done" });
            }
            var item = System.Text.RegularExpressions.Regex.Match(Text(req), @"Work on item \d of \d from plan\.items:\n(\w+)").Groups[1].Value;
            lock (mapped) mapped.Add(item);
            if (interrupted && item == "beta" && !cancelled)
            {
                cancelled = true;
                File.WriteAllText(plan, """{ "items": ["delta", "epsilon"] }""");
                cts.Cancel();
            }
            return ScriptedLlmServer.Turn.Say("MAPPED " + item);
        });
        var checkpoint = await RunThenResumeAsync(llm, dir, cts, $$"""
            team: Fan
            artifacts:
              plan: { path: {{plan}}, shape: { items: [string] } }
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              Mapper:
                instructions: AGENT_MAP. Map one item.
              Joiner:
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: Mapper
                    name: split
                    each: plan.items
                    join: Joiner
                    maxConcurrency: 1
                Joiner:
                  - to: end
                    name: done
            """, compactOnResume
                ? (orchestrator, store) => new SessionRunner(
                    orchestrator,
                    new ConversationCompactor(new NoOpChatClient(), new CompactionConfig { Mode = "window", TokenBudget = 1 },
                        NullLogger<ConversationCompactor>.Instance),
                    store, _approval.Object, eventEmitter: null, telemetry: null,
                    modelIdByAgent: new Dictionary<string, string>(), quiet: true,
                    contextBudget: new fuseraft.Core.Models.Context.ContextBudgetConfig { MaxSingleTurnInputTokens = 1 })
                : null);

        Assert.Equal(interrupted, cancelled);
        Assert.Equal(interrupted ? ["alpha", "beta", "beta", "gamma"] : ["alpha", "beta", "gamma"], mapped);
        Assert.All(llm.Requests.Where(r => r.SystemMentions("AGENT_MAP")), r => Assert.Contains("GOAL_9c1d", Text(r)));
        var join = Assert.Single(joins);
        string[] items = ["alpha", "beta", "gamma"];
        for (int i = 0; i < items.Length; i++)
            Assert.Equal(1, Occurrences(join, $"--- Mapper (item {i + 1} of 3) ---\nMAPPED {items[i]}"));
        Assert.DoesNotContain("delta", join);
        if (!compactOnResume)
            Assert.Equal([(1, "MAPPED alpha"), (2, "MAPPED beta"), (3, "MAPPED gamma")],
                checkpoint.Messages.Where(m => m.AgentName == "Mapper").Select(m => (m.FanOutItem ?? 0, m.Content)).Order());
    }

    // A handoff's goal, background and constraints reach the agent it hands to after a crash and a resume in a new
    // process, as in an unbroken run: before, a replayed handoff was only its route name, and the agent got no
    // directive. Each agent gets the directive of the handoff it was handed by, once; one handed off to without a goal
    // gets none (not an older agent's), and one that sees the conversation gets none either way.
    [Theory]
    [InlineData("none", true, "handoff", false)]
    [InlineData("afterPlanner", true, "handoff", false)]
    [InlineData("afterPlanner", true, "handoff", true)]
    [InlineData("afterCoder", true, "handoff", false)]
    [InlineData("afterCoder", true, "handoff", true)]
    [InlineData("afterCoder", false, "handoff", false)]
    [InlineData("afterCoder", false, "handoff", true)]
    [InlineData("none", true, "conversation", false)]
    [InlineData("afterCoder", true, "conversation", false)]
    [InlineData("afterCoder", true, "fork", false)]
    [InlineData("afterCoder", false, "fork", true)]
    public async Task Handoff_DirectiveReachesTheNextAgent_AcrossACrashAndResume(string crash, bool coderGoal, string reviewerSees, bool compactOnResume)
    {
        var requests = new List<(string Agent, string Text)>();
        await using var llm = new ScriptedLlmServer(req =>
        {
            var agent = req.SystemMentions("AGENT_PLANNER") ? "Planner" : req.SystemMentions("AGENT_CODER") ? "Coder" : "Reviewer";
            lock (requests) requests.Add((agent, Text(req)));
            return agent switch
            {
                "Planner" => ScriptedLlmServer.Turn.Call("handoff", new
                {
                    route_keyword = "build", goal = "GOAL_P: add the flag.", background = "BG_P: the parser is in src/p.",
                    constraints = "C_P1: keep the API.\nC_P2: no new packages.",
                }),
                "Coder" => coderGoal
                    ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review", goal = "GOAL_C: review the flag." })
                    : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review" }),
                _ => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" }),
            };
        });
        var (checkpoint, crashed) = await CrashThenResumeAsync(llm, Path.Combine(_tempHome, "directive"), $"""
            team: Chain
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Coder:
                instructions: AGENT_CODER. Code.
              Reviewer:
                sees: {reviewerSees}
                instructions: AGENT_REVIEWER. Review.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                    name: build
                Coder:
                  - to: Reviewer
                    name: review
                Reviewer:
                  - to: end
                    name: done
            """,
            crash switch
            {
                "afterPlanner" => (m => m.AgentName == "Planner", true),
                "afterCoder" => (m => m.AgentName == "Coder", true),
                _ => null,
            },
            compactOnResume: compactOnResume);

        Assert.Equal(crash != "none", crashed);
        Assert.Equal(["Planner", "Coder", "Reviewer"], requests.Select(r => r.Agent));
        var coder = requests[1].Text;
        Assert.Equal(1, Occurrences(coder,
            "GOAL_P: add the flag.\n\nBackground:\nBG_P: the parser is in src/p.\n\nConstraints:\n- C_P1: keep the API.\n- C_P2: no new packages."));
        var reviewer = requests[2].Text;
        Assert.Equal(coderGoal && reviewerSees != "conversation" ? 1 : 0, Occurrences(reviewer, "GOAL_C: review the flag."));
        Assert.Equal(0, Occurrences(reviewer, "GOAL_P"));
        Assert.Equal(0, Occurrences(reviewer, "BG_P"));
        if (!compactOnResume)
            Assert.Equal(["Planner", "Coder", "Reviewer"], checkpoint.Messages.Where(m => m.Role == MessageRole.Assistant).Select(m => m.AgentName));
    }

    // A person's reply after a handoff, then a crash, then a compaction on resume that would drop the handoff's turn:
    // the turn is kept, since its handoff is still to be routed, and the next agent gets its directive, as it does
    // without compaction.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handoff_DirectiveSurvivesACompactionThatWouldDropItsTurn(bool compactOnResume)
    {
        var coder = new List<string>();
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "GOAL_P: add the flag.", background = "BG_P: the parser is in src/p." });
            if (req.SystemMentions("AGENT_CODER")) lock (coder) coder.Add(Text(req));
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        var prompts = 0;
        _approval.Setup(a => a.PromptContinueAsync()).ReturnsAsync(() => prompts++ == 0 ? "NOTE_7: keep the change small." : null);
        var (_, crashed) = await CrashThenResumeAsync(llm, Path.Combine(_tempHome, "pinned"), """
            team: Chain
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Coder:
                instructions: AGENT_CODER. Code.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                    name: build
                Coder:
                  - to: end
                    name: done
            """,
            (m => m.Role == MessageRole.User && m.Content.Contains("NOTE_7"), true),
            compactOnResume: compactOnResume, hitl: true);

        Assert.True(crashed);
        var request = Assert.Single(coder);
        Assert.Equal(1, Occurrences(request, "GOAL_P: add the flag.\n\nBackground:\nBG_P: the parser is in src/p."));
    }

    // The review gate on an approving handoff decides the same after a crash before it ran and a resume in a new
    // process as it does in an unbroken run. It reads the reviewer's review (in its reply, or only in handoff's
    // `report`) and a shell command that succeeded in the reviewer's visit; a replayed turn had lost both.
    [Theory]
    [InlineData("report", "none", false)]
    [InlineData("report", "afterReview", false)]
    [InlineData("report", "afterReview", true)]
    [InlineData("text", "none", false)]
    [InlineData("text", "afterReview", false)]
    [InlineData("text", "afterReview", true)]
    public async Task ReviewGate_DecidesTheSameAfterACrashBeforeItRan(string where, string crash, bool compactOnResume)
    {
        var reviewer = new List<string>();
        await using var llm = ReviewLlm(reviewer, req =>
            !req.Saw("verified-ok") ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo verified-ok" })
            : Approve(where, Review("PASS")));
        var (checkpoint, crashed) = await CrashThenResumeAsync(llm, Path.Combine(_tempHome, "review"), ReviewTeam,
            crash == "afterReview" ? (m => m.AgentName == "Reviewer", true) : null,
            compactOnResume: compactOnResume);

        Assert.Equal(crash != "none", crashed);
        Assert.Equal(2, reviewer.Count);
        Assert.All(reviewer, r => Assert.DoesNotContain("Approval blocked", r));
        Assert.Single(checkpoint.Messages, m => m.AgentName == "Reviewer" && m.Role == MessageRole.Assistant);
    }

    // Each thing the review gate reads decides the same after a crash before the gate ran and a resume, one at a time:
    // - `reportOnly`: a review with no PASS verdict needs no command, so only handoff's `report` is read;
    // - `longReply`: the review (again needing no command) ends a reply too long to replay whole;
    // - `earlierTurn`: sent back for running nothing, the reviewer runs a command and hands off with no text, and is
    //   judged by the review it wrote the turn before;
    // - `failedCommand`: a command that failed doesn't count, so the approval is sent back in both runs.
    // The number of reviewer requests is what each decision leads to: one more, or one fewer, is a different decision.
    [Theory]
    [InlineData("reportOnly", false, 1)]
    [InlineData("reportOnly", true, 1)]
    [InlineData("longReply", false, 1)]
    [InlineData("longReply", true, 1)]
    [InlineData("earlierTurn", false, 3)]
    [InlineData("earlierTurn", true, 3)]
    [InlineData("failedCommand", false, 3)]
    [InlineData("failedCommand", true, 3)]
    public async Task ReviewGate_EachThingItReads_DecidesTheSameAfterACrash(string reads, bool crash, int reviewerRequests)
    {
        var reviewer = new List<string>();
        await using var llm = ReviewLlm(reviewer, req => reads switch
        {
            "reportOnly" => Approve("report", Review("N/A")),
            "longReply" => new ScriptedLlmServer.Turn(new string('x', 3000) + $"\n```json\n{Review("N/A")}\n```",
                [("handoff", JsonSerializer.Serialize(new { route_keyword = "approve" }))]),
            "earlierTurn" => !req.Saw("Approval blocked") ? Approve("text", Review("PASS"))
                : !req.Saw("verified-ok") ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo verified-ok" })
                : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "approve" }),
            _ => req.Saw("Approval blocked") ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "revise" })
                : !req.Saw("[EXIT 3]") ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "exit 3" })
                : Approve("report", Review("PASS")),
        });
        var (_, crashed) = await CrashThenResumeAsync(llm, Path.Combine(_tempHome, "gate"), ReviewTeam,
            crash ? (m => m.AgentName == "Reviewer" && m.ToolCalls?.Any(t => t.Name == "handoff") == true
                && (reads != "earlierTurn" || m.ToolCalls.Any(t => t.Name == "shell_run")), true) : null);

        Assert.Equal(crash, crashed);
        Assert.Equal(reviewerRequests, reviewer.Count);
    }

    // A person's reply after the reviewer's approval, a crash, then a compaction on resume that drops the reviewer's
    // turns: the gate still reads the review and the command from them, as it does without the compaction. In
    // `earlierTurn`, the review and the command are in two turns of the reviewer's visit.
    [Theory]
    [InlineData("report", false)]
    [InlineData("report", true)]
    [InlineData("earlierTurn", false)]
    [InlineData("earlierTurn", true)]
    public async Task ReviewGate_DecidesTheSame_WhenCompactionDropsTheReviewersTurns(string reads, bool compactOnResume)
    {
        var reviewer = new List<string>();
        await using var llm = ReviewLlm(reviewer, req => reads == "report"
            ? !req.Saw("verified-ok") ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo verified-ok" }) : Approve("report", Review("PASS"))
            : !req.Saw("Approval blocked") ? Approve("text", Review("PASS"))
            : !req.Saw("verified-ok") ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo verified-ok" })
            : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "approve" }));
        var prompts = 0;
        _approval.Setup(a => a.PromptContinueAsync()).ReturnsAsync(() =>
            reviewer.Count == (reads == "report" ? 2 : 3) && prompts++ == 0 ? "NOTE_9: looks fine to me." : null);
        var (checkpoint, crashed) = await CrashThenResumeAsync(llm, Path.Combine(_tempHome, "gatecompact"), ReviewTeam,
            (m => m.Role == MessageRole.User && m.Content.Contains("NOTE_9"), true),
            compactOnResume: compactOnResume, hitl: true);

        Assert.True(crashed);
        Assert.Equal(reads == "report" ? 2 : 3, reviewer.Count);
        Assert.Equal(reads == "report" ? 0 : 2, reviewer.Count(r => r.Contains("Approval blocked", StringComparison.Ordinal)));
        // The reviewer's turns are kept, once each, and the Coder's (whose handoff was routed) only without compaction.
        Assert.Equal(reads == "report" ? 1 : 2, checkpoint.Messages.Count(m => m.AgentName == "Reviewer" && m.Role == MessageRole.Assistant));
        Assert.Equal(compactOnResume ? 0 : 1, checkpoint.Messages.Count(m => m.AgentName == "Coder" && m.Role == MessageRole.Assistant));
    }

    // A reviewer's second visit is judged by what it does in that visit: the review it passed in `report`, and the
    // command it ran, the first time belong to that visit. Sent back to the Coder the first time, it approves the
    // second time with a review but no command, which the gate sends back in an unbroken run and after a crash before
    // the gate ran alike; then it runs one and is let through. The Archivist, which sees the conversation, then gets
    // the replayed turns without the first visit's `report`, which was never in the conversation's text.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReviewGate_ASecondVisitIsJudgedByItsOwnTurns_AcrossACrash(bool crash, bool compactOnResume)
    {
        var reviewer = new List<string>();
        var visits = 0;
        var archivist = new List<string>();
        var coderTurns = 0;
        var secondVisit = false;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_CODER"))
                return ScriptedLlmServer.Turn.Call("handoff", new
                {
                    route_keyword = "review",
                    goal = Interlocked.Increment(ref coderTurns) == 1 ? "Review the flag." : "SECOND_VISIT: review the tidied flag.",
                });
            if (req.SystemMentions("AGENT_ARCHIVIST"))
            {
                lock (archivist) archivist.Add(Text(req));
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
            }
            lock (reviewer) reviewer.Add(Text(req));
            var text = Text(req);
            secondVisit |= req.Saw("SECOND_VISIT");
            if (!secondVisit)
            {
                // First visit: a command, then back to the Coder with a passing review in `report`.
                if (!req.Saw("verified-ok")) return ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo verified-ok" });
                visits++;
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "revise", report = Review("PASS").Replace("ran the check", "REPORT_V1"), goal = "Tidy it." });
            }
            if (!text.Contains("Approval blocked", StringComparison.Ordinal)) return Approve("text", Review("PASS"));
            if (!req.Saw("again-ok")) return ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo again-ok" });
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "approve" });
        });
        var (checkpoint, crashed) = await CrashThenResumeAsync(llm, Path.Combine(_tempHome, "chain"), """
            team: Review
            agents:
              Coder:
                instructions: AGENT_CODER. Code.
              Reviewer:
                tools: [Shell]
                instructions: AGENT_REVIEWER. Review.
              Archivist:
                sees: conversation
                instructions: AGENT_ARCHIVIST. Record the outcome.
            flow:
              start: Coder
              steps:
                Coder:
                  - to: Reviewer
                    name: review
                Reviewer:
                  - to: Archivist
                    name: approve
                    requires: [reviewJudgement]
                  - to: Coder
                    name: revise
                Archivist:
                  - to: end
                    name: done
            """,
            crash ? (m => m.AgentName == "Reviewer" && m.Content.Contains("\"review\""), true) : null,
            compactOnResume: compactOnResume);

        Assert.Equal(crash, crashed);
        Assert.Equal(1, visits);
        // First visit: 2 requests; second: the review, then the command and the approval after the gate sent it back.
        Assert.Equal(5, reviewer.Count);
        Assert.Equal(1, reviewer.Count(r => r.Contains("no shell command has succeeded since you took over", StringComparison.Ordinal)
            && !r.Contains("again-ok", StringComparison.Ordinal)));
        Assert.DoesNotContain(reviewer, r => r.Contains("RETRY", StringComparison.Ordinal));
        var record = Assert.Single(archivist);
        Assert.DoesNotContain("REPORT_V1", record);
        Assert.Contains("Reviewed.", record); // it does see the reviewer's replies
        if (!compactOnResume)
            Assert.Equal(3, checkpoint.Messages.Count(m => m.AgentName == "Reviewer" && m.Role == MessageRole.Assistant));
    }

    // A handoff's route reaches the resumed run whatever order the model wrote its arguments in, and however long the
    // route's name: before, replay read it from the call's one-line summary, which names the first argument when no
    // well-known one is present, and cuts it at 60 characters. `text` turns also reply in prose.
    [Theory]
    [InlineData("routeFirst", false, false)]
    [InlineData("goalFirst", false, false)]
    [InlineData("goalFirst", false, true)]
    [InlineData("goalFirst", true, false)]
    [InlineData("reportFirst", true, false)]
    [InlineData("longRoute", false, false)]
    [InlineData("longRoute", true, true)]
    [InlineData("routeFirst", false, false, true)]
    [InlineData("goalFirst", false, false, true)]
    public async Task Handoff_RouteSurvivesAResume_WhateverItsArgumentOrder(string args, bool text, bool compactOnResume,
        bool coderSeesConversation = false)
    {
        var route = args == "longRoute" ? "hand_the_flag_to_the_coder_once_the_plan_lists_every_file_it_touches" : "build";
        var requests = new List<(string Agent, string Text)>();
        await using var llm = new ScriptedLlmServer(req =>
        {
            var agent = req.SystemMentions("AGENT_PLANNER") ? "Planner" : "Coder";
            lock (requests) requests.Add((agent, Text(req)));
            if (agent == "Coder") return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
            var call = JsonSerializer.Serialize<object>(args switch
            {
                "goalFirst" => new { goal = "GOAL_P: add the flag.", route_keyword = route },
                "reportFirst" => new { report = "planned", goal = "GOAL_P: add the flag.", route_keyword = route },
                _ => new { route_keyword = route, goal = "GOAL_P: add the flag." },
            });
            return new ScriptedLlmServer.Turn(text ? "Planned it." : null, [("handoff", call)]);
        });
        var (_, crashed) = await CrashThenResumeAsync(llm, Path.Combine(_tempHome, "route"), $"""
            team: Chain
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Coder:
                sees: {(coderSeesConversation ? "conversation" : "handoff")}
                instructions: AGENT_CODER. Code.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                    name: {route}
                Coder:
                  - to: end
                    name: done
            """,
            (m => m.AgentName == "Planner", true), compactOnResume: compactOnResume);

        Assert.True(crashed);
        Assert.Equal(["Planner", "Coder"], requests.Select(r => r.Agent));
        // A conversation agent reads the turn itself, not a directive built from it.
        Assert.Equal(coderSeesConversation ? 0 : 1, Occurrences(requests[1].Text, "GOAL_P: add the flag."));
        // A text-less handoff turn replays as its route, whichever argument came first.
        if (coderSeesConversation) Assert.Contains("\"content\":\"build\"", llm.Requests[^1].Messages.ToJsonString());
    }

    // Each history- and log-reading gate decides the same after a crash before it ran and a resume in a new process:
    // the Developer's turn passes it (or, for `repeatedFailures`, is stopped by it) in both runs alike. The number of
    // Developer requests is what each decision leads to.
    [Theory]
    [InlineData("sessionContext", false, 2)]
    [InlineData("sessionContext", true, 2)]
    [InlineData("shellFallback", false, 2)]
    [InlineData("shellFallback", true, 2)]
    [InlineData("fileWritten", false, 2)]
    [InlineData("fileWritten", true, 2)]
    [InlineData("acceptance", false, 2)]
    [InlineData("acceptance", true, 2)]
    [InlineData("repeatedFailures", false, 7)]
    [InlineData("repeatedFailures", true, 7)]
    public async Task Gate_DecidesTheSameAfterACrashBeforeItRan(string gate, bool crash, int developerRequests)
    {
        var dir = Path.Combine(_tempHome, "gates");
        Directory.CreateDirectory(dir);
        var brief = Path.Combine(dir, "brief.json");
        File.WriteAllText(brief, """{ "acceptance_criteria": [ { "criterion": "it prints", "test_command": "echo AC_OK_7", "expected_output_contains": "AC_OK_7" } ] }""");
        var developer = 0;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            var n = Interlocked.Increment(ref developer);
            if (gate == "repeatedFailures")
                // Three turns whose command fails; the third hands off and is stopped; then it asks for a new plan.
                return n switch
                {
                    1 or 3 or 5 => ScriptedLlmServer.Turn.Call("shell_run", new { command = "exit 2" }),
                    2 or 4 => ScriptedLlmServer.Turn.Say("Still failing."),
                    6 => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" }),
                    _ => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" }),
                };
            if (req.ToolResults > 0) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
            return gate switch
            {
                "sessionContext" => ScriptedLlmServer.Turn.Call("session_context_write", new { summary = "Built the flag." }),
                "shellFallback" => ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo deps-installed" }),
                "fileWritten" => ScriptedLlmServer.Turn.Call("write_file", new { path = Path.Combine(dir, "out.txt"), content = "done" }),
                _ => ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo AC_OK_7" }),
            };
        });
        var requires = gate switch
        {
            "sessionContext" => "[sessionContextWritten]",
            "shellFallback" => "[ { anyFileWritten: null, fallback: echo deps } ]",
            "fileWritten" => "[anyFileWritten]",
            "acceptance" => "[ { acceptanceCriteriaPassed: brief } ]",
            _ => "[noRepeatedShellFailures]",
        };
        var (_, crashed) = await CrashThenResumeAsync(llm, dir, $$"""
            team: Gated
            artifacts:
              brief: { path: {{brief}} }
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Developer:
                tools: [Shell, FileSystem, SessionContext]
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
                    requires: {{requires}}
                  - to: end
                    name: replan
            """,
            crash ? (m => m.AgentName == "Developer" && m.ToolCalls?.Any(t => t.Name == "handoff") == true, true) : null);

        Assert.Equal(crash, crashed);
        Assert.Equal(developerRequests, developer);
    }

    // A turn the checkpoint never saved left its commands in the change log, and its re-run on resume added them again:
    // the log then held one more failing turn than the run had, and noRepeatedShellFailures stopped a handoff the
    // uninterrupted run let through. Two failing turns of three allowed pass either way; so does a passing criterion.
    [Theory]
    [InlineData("repeatedFailures", null)]
    [InlineData("repeatedFailures", true)]
    [InlineData("repeatedFailures", false)]
    [InlineData("acceptance", null)]
    [InlineData("acceptance", false)]
    public async Task ChangeLogGate_CountsATurnOnce_WhenItRanAgainAfterACrash(string gate, bool? crashAfterSaving)
    {
        var dir = Path.Combine(_tempHome, "dup");
        Directory.CreateDirectory(dir);
        var brief = Path.Combine(dir, "brief.json");
        File.WriteAllText(brief, """{ "acceptance_criteria": [ { "criterion": "it prints", "test_command": "echo AC_OK_7", "expected_output_contains": "AC_OK_7" } ] }""");
        var blocked = 0;
        var developerRuns = 0;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            var text = Text(req);
            if (req.Messages[^1]?["role"]?.GetValue<string>() == "tool") return ScriptedLlmServer.Turn.Say("Still failing.");
            if (text.Contains("consecutive turns", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref blocked);
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" });
            }
            if (gate == "acceptance")
            {
                // The first try runs the check and is lost to the crash; the re-run only claims it.
                if (Interlocked.Increment(ref developerRuns) == 1)
                    return ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo AC_OK_7" });
                if (text.Contains("not been verified", StringComparison.Ordinal)) Interlocked.Increment(ref blocked);
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = text.Contains("not been verified", StringComparison.Ordinal) ? "replan" : "done" });
            }
            return Occurrences(text, "Still failing.") < 2
                ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "exit 2" })
                : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        var (_, crashed) = await CrashThenResumeAsync(llm, dir, $$"""
            team: Gated
            artifacts:
              brief: { path: {{brief}} }
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Developer:
                tools: [Shell]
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
                    requires: [{{(gate == "acceptance" ? "{ acceptanceCriteriaPassed: brief }" : "noRepeatedShellFailures")}}]
                  - to: end
                    name: replan
            """,
            crashAfterSaving is { } after ? (m => m.AgentName == "Developer" && m.Content == "Still failing.", after) : null);

        Assert.Equal(crashAfterSaving is not null, crashed);
        // The acceptance run's lost try is the only one that ran the check: once it's gone, the claim is checked as made.
        Assert.Equal(gate == "acceptance" && crashAfterSaving is not null ? 1 : 0, blocked);
    }

    // Every gate of a chained flow decides as it did without a stop, wherever the run stops and however the resume
    // compacts: the handoffs put their goal before the route, the Developer's gates read its calls (a shell command
    // standing in for a file, and a session summary), and the Reviewer's read the change log. The saved command never
    // reaches a request as text.
    [Theory]
    [InlineData(null, false, false)]
    [InlineData("Planner", true, false)]
    [InlineData("Planner", false, true)]
    [InlineData("Developer", true, false)]
    [InlineData("Developer", true, true)]
    [InlineData("Developer", false, false)]
    [InlineData("Developer", false, true)]
    [InlineData("Reviewer", true, false)]
    [InlineData("Reviewer", true, true)]
    [InlineData("Reviewer", false, false)]
    [InlineData("Developer", true, false, true)]
    public async Task ChainedGates_DecideTheSame_WhereverTheRunStops(string? stopAfter, bool afterSaving, bool compactOnResume,
        bool personSpokeLast = false)
    {
        var dir = Path.Combine(_tempHome, "chain");
        Directory.CreateDirectory(dir);
        var brief = Path.Combine(dir, "brief.json");
        File.WriteAllText(brief, """{ "acceptance_criteria": [ { "criterion": "it prints", "test_command": "echo AC_OK_7 # CMD_MARK_42", "expected_output_contains": "AC_OK_7" } ] }""");
        var visits = new List<string>();
        var texts = new List<string>();
        await using var llm = new ScriptedLlmServer(req =>
        {
            var agent = req.SystemMentions("AGENT_PLANNER") ? "Planner" : req.SystemMentions("AGENT_DEVELOPER") ? "Developer" : "Reviewer";
            lock (visits) { if (visits.Count == 0 || visits[^1] != agent) visits.Add(agent); texts.Add(Text(req)); }
            static ScriptedLlmServer.Turn HandOff(string route) => new(null,
                [("handoff", JsonSerializer.Serialize(new { goal = $"GOAL_{route}: carry on.", background = "none", route_keyword = route }))]);
            if (agent == "Planner") return HandOff("build");
            if (agent == "Reviewer") return HandOff("done");
            return req.ToolResults > 0
                ? HandOff("review")
                : new ScriptedLlmServer.Turn(null,
                [
                    ("shell_run", JsonSerializer.Serialize(new { command = "echo AC_OK_7 # CMD_MARK_42" })),
                    ("session_context_write", JsonSerializer.Serialize(new { summary = "Ran the check." })),
                ]);
        });
        var (checkpoint, crashed) = await CrashThenResumeAsync(llm, dir, $$"""
            team: Chain
            artifacts:
              brief: { path: {{brief}} }
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Developer:
                tools: [Shell, SessionContext]
                instructions: AGENT_DEVELOPER. Build.
              Reviewer:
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
                    requires: [ { anyFileWritten: null, fallback: echo AC }, sessionContextWritten ]
                Reviewer:
                  - to: end
                    name: done
                    requires: [ { acceptanceCriteriaPassed: brief }, noRepeatedShellFailures ]
            """,
            stopAfter is null ? null : (m => m.AgentName == stopAfter && OrchestratorHelpers.IsHandoff(m), afterSaving),
            compactOnResume: compactOnResume,
            // A person's message is saved under the count of messages kept, which compaction can make lower than the
            // turns run: what the log keeps must not follow it.
            beforeResume: !personSpokeLast ? null : () =>
            {
                var file = Path.Combine(dir, "sessions", "0e5ca1ab.json");
                var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
                json["Messages"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["AgentName"] = "Human", ["Role"] = "user", ["Content"] = "Carry on.", ["TurnIndex"] = 0,
                });
                File.WriteAllText(file, json.ToJsonString());
            });

        Assert.Equal(stopAfter is not null, crashed);
        Assert.Equal(["Planner", "Developer", "Reviewer"], visits);
        Assert.DoesNotContain(texts, t => t.Contains("blocked", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(texts, t => t.Contains("CMD_MARK_42", StringComparison.Ordinal));
        Assert.Contains(checkpoint.Messages, m => m.ToolCalls?.Any(tc => tc.Command == "echo AC_OK_7 # CMD_MARK_42") == true);
        Assert.Contains(checkpoint.Messages, m => m.Handoff is { Route: "review", Directive.Goal: "GOAL_review: carry on." });
    }

    // A checkpoint saved before HandoffRecord still resumes on the route its call's summary names: the summary is all
    // such a turn kept, and names the route when the model wrote it first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handoff_FromACheckpointSavedBeforeHandoffRecords_StillRoutes(bool compactOnResume)
    {
        var dir = Path.Combine(_tempHome, "old");
        var agents = new List<string>();
        await using var llm = new ScriptedLlmServer(req =>
        {
            var agent = req.SystemMentions("AGENT_PLANNER") ? "Planner" : "Coder";
            lock (agents) agents.Add(agent);
            return ScriptedLlmServer.Turn.Call("handoff", agent == "Planner"
                ? new { route_keyword = "build", goal = "GOAL_P: add the flag." }
                : new { route_keyword = "done", goal = "done" });
        });
        var (_, crashed) = await CrashThenResumeAsync(llm, dir, """
            team: Chain
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Coder:
                instructions: AGENT_CODER. Code.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Coder
                    name: build
                Coder:
                  - to: end
                    name: done
            """,
            (m => m.AgentName == "Planner", true),
            beforeResume: () =>
            {
                // What an older fuseraft wrote: the same turn, without the record.
                var file = Path.Combine(dir, "sessions", "0e5ca1ab.json");
                var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
                foreach (var m in json["Messages"]!.AsArray()) { m!.AsObject().Remove("Handoff"); }
                Assert.DoesNotContain("\"Handoff\"", json.ToJsonString());
                File.WriteAllText(file, json.ToJsonString());
            },
            compactOnResume: compactOnResume);

        Assert.True(crashed);
        Assert.Equal(["Planner", "Coder"], agents);
    }

    // The evidence graph the gates read first holds what the checkpoint does. A turn the stop came before saving left
    // its command and its file in the graph, and the resumed gate passed on them though the re-run did neither. The
    // lost try's file stays on disk, and filesWritten passed on that too: it asks what the run wrote, not what exists.
    [Theory]
    [InlineData("commandSucceeded", false)]
    [InlineData("commandSucceeded", true)]
    [InlineData("commandSucceeded", true, true)]
    [InlineData("filesWritten", false)]
    [InlineData("filesWritten", true)]
    [InlineData("filesWritten", true, true)]
    public async Task EvidenceGraph_HoldsOnlyWorkTheCheckpointSaved(string gate, bool crash, bool compactOnResume = false)
    {
        var dir = Path.Combine(_tempHome, "graph");
        Directory.CreateDirectory(dir);
        var output = Path.Combine(dir, "out.txt");
        var brief = Path.Combine(dir, "brief.json");
        File.WriteAllText(brief, JsonSerializer.Serialize(new { files_to_change = new[] { output } }));
        var developerRuns = 0;
        var blocked = 0;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            if (req.Messages[^1]?["role"]?.GetValue<string>() == "tool") return ScriptedLlmServer.Turn.Say("Did it.");
            // The first try does the work; it's the one a stop loses. Every later one only claims it.
            if (Interlocked.Increment(ref developerRuns) == 1)
                return gate == "commandSucceeded"
                    ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo BUILT_OK" })
                    : ScriptedLlmServer.Turn.Call("write_file", new { path = output, content = "done" });
            var stopped = Text(req).Contains("blocked", StringComparison.OrdinalIgnoreCase);
            if (stopped) Interlocked.Increment(ref blocked);
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = stopped ? "replan" : "done" });
        });
        await CrashThenResumeAsync(llm, dir, $$"""
            team: Gated
            artifacts:
              brief: { path: {{brief}} }
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Developer:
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
                    requires: [{{(gate == "commandSucceeded" ? "{ commandSucceeded: echo BUILT_OK }" : "{ filesWritten: brief.files_to_change }")}}]
                  - to: end
                    name: replan
            """,
            crash ? (m => m.AgentName == "Developer" && m.Content == "Did it.", false) : null,
            compactOnResume: compactOnResume);

        Assert.Equal(crash ? 1 : 0, blocked);
        if (gate == "filesWritten") Assert.True(File.Exists(output));
        Assert.Equal(crash ? 0 : 1, GraphNodes(dir, gate == "commandSucceeded" ? "CommandRun" : "FileWrite").Count);
        Assert.Equal(crash ? 0 : 1, ChangeLogEntries(dir).Count(e => e.Agent == "Developer"));
    }

    // A branch still working when another finished had its calls written under the finished one's flush, before its own
    // reply was saved; a stop then, and the branch's re-run, left its command in the log and graph twice.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelBranch_EvidenceIsCountedOnce_WhenAnotherBranchFinishedFirstAndTheRunStopped(bool crash)
    {
        var dir = Path.Combine(_tempHome, "branches");
        Directory.CreateDirectory(dir);
        var resumed = false;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_LEAD")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "split" });
            if (req.SystemMentions("AGENT_JOIN")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
            var results = req.ToolResults;
            if (req.SystemMentions("AGENT_A"))
                // A finishes while B is still busy.
                return results == 0 ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "sleep 1; echo A_WORK" }) : ScriptedLlmServer.Turn.Say("A done.");
            return results switch
            {
                0 => ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo B_WORK" }),
                1 when !Volatile.Read(ref resumed) && crash => ScriptedLlmServer.Turn.Call("shell_run", new { command = "sleep 8" }),
                _ => ScriptedLlmServer.Turn.Say("B done."),
            };
        });
        var (checkpoint, crashed) = await CrashThenResumeAsync(llm, dir, """
            team: Split
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              BranchA:
                tools: [Shell]
                instructions: AGENT_A. Do part A.
              BranchB:
                tools: [Shell]
                instructions: AGENT_B. Do part B.
              Joiner:
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: [BranchA, BranchB]
                    name: split
                    join: Joiner
                Joiner:
                  - to: end
                    name: done
            """,
            crash ? (m => m.AgentName == "BranchA", true) : null,
            beforeResume: () => Volatile.Write(ref resumed, true));

        Assert.Equal(crash, crashed);
        Assert.Equal(1, LoggedCommands(dir).Count(c => c.Contains("B_WORK")));
        Assert.Equal(1, GraphNodes(dir, "CommandRun").Count(n => n.Command!.Contains("B_WORK")));
        Assert.Equal(1, LoggedCommands(dir).Count(c => c.Contains("A_WORK")));
        // Each branch's calls are its own, under its agent and its number in the batch.
        var batch = checkpoint.Messages.Single(m => m.Batch is not null).Batch!.Id;
        Assert.All(ChangeLogEntries(dir).Where(e => e.CommandsRun.Any(c => c.Command.Contains("_WORK"))), e =>
            Assert.Equal(e.CommandsRun[0].Command.Contains("A_WORK") ? ("BranchA", 1) : ("BranchB", 2), (e.Agent, e.Branch!.Value)));
        Assert.All(ChangeLogEntries(dir).Where(e => e.Branch is not null), e => Assert.Equal(batch, e.Batch));
        // A branch run again after the stop is still recorded at the turn its batch started at.
        var batchTurn = checkpoint.Messages.Single(m => m.Batch is not null).TurnIndex;
        Assert.All(ChangeLogEntries(dir).Where(e => e.Batch == batch), e => Assert.Equal(batchTurn, e.TurnIndex));
        Assert.All(GraphNodes(dir, "CommandRun"), n => Assert.Equal(batchTurn, n.Turn));
        Assert.All(GraphNodes(dir, "CommandRun"), n =>
            Assert.Equal(n.Command!.Contains("A_WORK") ? ("BranchA", 1) : ("BranchB", 2), (n.Agent, n.Branch!.Value)));
    }

    // A join's gate reads what the branches the checkpoint saved did: a branch's first try, lost to the stop, ran the
    // check, and its re-run didn't, so the gate stops the join as it would stop a run that never had the first try.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task JoinGate_ReadsOnlySavedBranches_AfterABatchStoppedPartWay(bool crash, bool compactOnResume)
    {
        var dir = Path.Combine(_tempHome, "joingate");
        Directory.CreateDirectory(dir);
        var resumed = false;
        var blocked = 0;
        var joinRequests = new List<string>();
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_LEAD")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "split" });
            if (req.SystemMentions("AGENT_JOIN"))
            {
                lock (joinRequests) joinRequests.Add(Text(req));
                var stopped = Text(req).Contains("didn't run and exit 0 this run", StringComparison.Ordinal);
                if (stopped) Interlocked.Increment(ref blocked);
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = stopped ? "replan" : "done" });
            }
            var results = req.ToolResults;
            if (req.SystemMentions("AGENT_A"))
                return results == 0 ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "sleep 1; echo A_WORK" }) : ScriptedLlmServer.Turn.Say("A done.");
            // B's first try runs the check and is still busy when A finishes; its re-run only says it's done.
            if (Volatile.Read(ref resumed) || !crash)
                return !crash && results == 0 ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo B_CHECK # TRY_MARK" }) : ScriptedLlmServer.Turn.Say("B done.");
            return results switch
            {
                0 => ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo B_CHECK # TRY_MARK" }),
                _ => ScriptedLlmServer.Turn.Call("shell_run", new { command = "sleep 8" }),
            };
        });
        var (_, crashed) = await CrashThenResumeAsync(llm, dir, """
            team: Split
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              BranchA:
                tools: [Shell]
                instructions: AGENT_A. Do part A.
              BranchB:
                tools: [Shell]
                instructions: AGENT_B. Do part B.
              Joiner:
                instructions: AGENT_JOIN. Combine.
                advanced:
                  context: [ { source: "changes_recent:5" } ]
            flow:
              start: Lead
              steps:
                Lead:
                  - to: [BranchA, BranchB]
                    name: split
                    join: Joiner
                Joiner:
                  - to: end
                    name: done
                    requires: [ { commandSucceeded: "echo B_CHECK # TRY_MARK" } ]
                  - to: end
                    name: replan
            """,
            crash ? (m => m.AgentName == "BranchA", true) : null,
            compactOnResume: compactOnResume,
            beforeResume: () => Volatile.Write(ref resumed, true));

        Assert.Equal(crash, crashed);
        Assert.Equal(crash ? 1 : 0, blocked);
        Assert.Equal(crash ? 0 : 1, GraphNodes(dir, "CommandRun").Count(n => n.Command!.Contains("B_CHECK")));
        // The join agent's recent changes show what the saved branches did, and not the lost try's check.
        Assert.Contains("A_WORK", joinRequests[0]);
        Assert.Equal(!crash, joinRequests[0].Contains("- echo B_CHECK # TRY_MARK [OK]", StringComparison.Ordinal));
    }

    // Each fan-out item's calls are its own: one item finishing used to write the others' calls into its entry.
    [Fact]
    public async Task FanOut_EachItemsEvidenceIsRecordedUnderItsItem()
    {
        var dir = Path.Combine(_tempHome, "fanitems");
        Directory.CreateDirectory(dir);
        var plan = Path.Combine(dir, "plan.json");
        File.WriteAllText(plan, """{ "items": ["alpha", "beta", "gamma"] }""");
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_LEAD")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "split" });
            if (req.SystemMentions("AGENT_JOIN")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
            var item = System.Text.RegularExpressions.Regex.Match(Text(req), @"Work on item (\d) of 3").Groups[1].Value;
            // The first item is slowest, so the others' calls are queued when it finishes.
            return req.ToolResults == 0
                ? ScriptedLlmServer.Turn.Call("shell_run", new { command = item == "1" ? "sleep 1; echo ITEM_1" : $"echo ITEM_{item}" })
                : ScriptedLlmServer.Turn.Say($"Mapped {item}.");
        });
        await CrashThenResumeAsync(llm, dir, $$"""
            team: Fan
            artifacts:
              plan: { path: {{plan}}, shape: { items: [string] } }
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              Mapper:
                tools: [Shell]
                instructions: AGENT_MAP. Map one item.
              Joiner:
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: Mapper
                    name: split
                    each: plan.items
                    join: Joiner
                Joiner:
                  - to: end
                    name: done
            """, null);

        var entries = ChangeLogEntries(dir).Where(e => e.Agent == "Mapper").ToList();
        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.Equal($"ITEM_{e.Branch}", Assert.Single(e.CommandsRun).Command[^6..]));
        Assert.Equal([1, 2, 3], entries.Select(e => e.Branch!.Value).Order());
        Assert.Equal([1, 2, 3], GraphNodes(dir, "CommandRun").Where(n => n.Agent == "Mapper").Select(n => n.Branch!.Value).Order());
    }

    private static List<fuseraft.Core.Models.Repository.EvidenceNode> GraphNodes(string dir, string type) =>
        (JsonSerializer.Deserialize<fuseraft.Core.Models.Repository.EvidenceGraph>(File.ReadAllText(Path.Combine(dir, "evidence.json")))?.Nodes ?? [])
            .Where(n => n.NodeType == type).ToList();

    private static List<fuseraft.Core.Models.Session.ChangeEntry> ChangeLogEntries(string dir) =>
        JsonSerializer.Deserialize<fuseraft.Core.Models.Session.ChangeLog>(File.ReadAllText(Path.Combine(dir, "changes.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.Entries ?? [];

    private static List<string> LoggedCommands(string dir) =>
        [.. ChangeLogEntries(dir).SelectMany(e => e.CommandsRun).Select(c => c.Command)];

    // filesWritten and checklistComplete ask whether this run wrote each listed file: one that was already there before
    // the run, and that the agent never touched, used to pass on existing alone. A file the agent changed through a shell
    // command it had read counts, from the graph as from the log, whether or not it existed before.
    [Theory]
    [InlineData("filesWritten", "untouched", true)]
    [InlineData("filesWritten", "written", false)]
    [InlineData("filesWritten", "shellEdited", false)]
    [InlineData("checklistComplete", "untouched", true)]
    [InlineData("checklistComplete", "written", false)]
    [InlineData("checklistComplete", "shellEdited", false)]
    public async Task WrittenGates_AskWhatTheRunWrote_NotWhatExists(string gate, string work, bool blocks)
    {
        var dir = Path.Combine(_tempHome, "existing");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "config.txt");
        File.WriteAllText(target, "mode=old\n");
        var brief = Path.Combine(dir, "brief.json");
        File.WriteAllText(brief, JsonSerializer.Serialize(new
        {
            files_to_change = new[] { target },
            execution_checklist = new[] { $"Update {target} to the new mode" },
        }));
        var blocked = 0;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Update the config." });
            var text = Text(req);
            var stopped = text.Contains("not written", StringComparison.Ordinal) || text.Contains("not been written", StringComparison.Ordinal)
                || text.Contains("blocked", StringComparison.OrdinalIgnoreCase);
            if (stopped) { Interlocked.Increment(ref blocked); return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" }); }
            return (work, req.ToolResults) switch
            {
                ("written", 0) => ScriptedLlmServer.Turn.Call("write_file", new { path = target, content = "mode=new\n" }),
                ("shellEdited", 0) => ScriptedLlmServer.Turn.Call("read_file", new { path = target }),
                ("shellEdited", 1) => ScriptedLlmServer.Turn.Call("shell_run", new { command = $"sed -i s/old/new/ '{target}'" }),
                _ => ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" }),
            };
        });
        await CrashThenResumeAsync(llm, dir, $$"""
            team: Gated
            artifacts:
              brief: { path: {{brief}} }
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Developer:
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
                    requires: [ { {{gate}}: brief.{{(gate == "filesWritten" ? "files_to_change" : "execution_checklist")}} } ]
                  - to: end
                    name: replan
            """, null);

        Assert.Equal(blocks ? 1 : 0, blocked);
        Assert.Equal(work == "untouched" ? "mode=old\n" : "mode=new\n", File.ReadAllText(target));
        // The graph the gate reads holds every write the log does, a shell's included.
        Assert.Equal(work == "untouched" ? 0 : 1, GraphNodes(dir, "FileWrite").Count(n => n.Path == target));
    }

    // testReport checks each result's command ran this run. With no command recorded at all, the check was skipped: a
    // report the lost try wrote, or one left from an earlier run, passed though nothing in this run ran its command.
    [Theory]
    [InlineData("ran", false)]
    [InlineData("ran", true)]
    [InlineData("ran", true, true)]
    [InlineData("leftOver", false)]
    public async Task TestReport_ChecksItsCommandsRanInThisRun_AfterAStopOrFromAnEarlierRun(string report, bool crash, bool compactOnResume = false)
    {
        var dir = Path.Combine(_tempHome, "report");
        Directory.CreateDirectory(dir);
        var reportPath = Path.Combine(dir, "test-results.json");
        var reportJson = JsonSerializer.Serialize(new { results = new[] { new { criterion = "it builds", status = "PASS", command = "echo SUITE_PASSED" } } });
        if (report == "leftOver") File.WriteAllText(reportPath, reportJson);
        var developerRuns = 0;
        var blocked = 0;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Test it." });
            if (Text(req).Contains("aren't backed by a command this run ran", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref blocked);
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" });
            }
            // The first try runs the suite and writes the report; a stop loses it. Every later try only hands off.
            if (report == "ran" && Volatile.Read(ref developerRuns) == 0)
                switch (req.ToolResults)
                {
                    case 0: return ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo SUITE_PASSED" });
                    case 1: return ScriptedLlmServer.Turn.Call("write_file", new { path = reportPath, content = reportJson });
                    default: Volatile.Write(ref developerRuns, 1); return ScriptedLlmServer.Turn.Say("Tested.");
                }
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        await CrashThenResumeAsync(llm, dir, $$"""
            team: Tested
            artifacts:
              testResults: { path: {{reportPath}} }
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Developer:
                tools: [Shell, FileSystem]
                instructions: AGENT_DEVELOPER. Test.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Developer
                    name: build
                Developer:
                  - to: end
                    name: done
                    requires: [ { testReport: testResults } ]
                  - to: end
                    name: replan
            """,
            crash ? (m => m.AgentName == "Developer" && m.Content == "Tested.", false) : null,
            compactOnResume: compactOnResume);

        Assert.Equal(crash || report == "leftOver" ? 1 : 0, blocked);
        Assert.True(File.Exists(reportPath));
    }

    // A passing run shows the files as they were when it ran. Through the real shell, tools, change log, graph and gates:
    // `test` checks src/calc.sh prints 4, `docs` checks docs/notes.md isn't empty, and `build` copies src/ into out/.
    // Each scenario is a list of the Developer's turns; "run:" runs a command, "write:" writes a file ("src/calc.sh:good"
    // restores the original), "shell-edit:" changes a file with sed after reading it. A `dependsOn` column names the globs
    // (under the work folder) a check depends on. "saved"/"lost" stop after or before the first turn was saved and
    // resume; "compact" also compacts on resume; "parallel" runs turn 1 in the Developer's branch and turn 2 in another.
    [Theory]
    [InlineData("runThenEditCovered", "commandSucceeded", null, "changed after it ran", "plain")]
    [InlineData("runThenEditCovered", "testReport", null, "changed after it ran", "plain")]
    [InlineData("runThenEditCovered", "acceptance", null, "changed after it ran", "plain")]
    [InlineData("runThenEditCovered", "commandSucceeded", "src/**", "changed after it ran", "plain")]
    [InlineData("editThenRun", "commandSucceeded", null, null, "plain")]
    [InlineData("runThenEditCoveredLaterTurn", "commandSucceeded", null, "changed after it ran", "plain")]
    [InlineData("runThenShellEdit", "commandSucceeded", null, "changed after it ran", "plain")]
    [InlineData("runThenEditUnrelated", "commandSucceeded", null, "changed after it ran", "plain")]
    [InlineData("runThenEditUnrelated", "commandSucceeded", "src/**", null, "plain")]
    [InlineData("runThenEditUnrelated", "acceptance", "src/**", null, "plain")]
    [InlineData("runThenEditUnrelated", "testReport", "src/**", null, "plain")]
    [InlineData("runThenWriteReport", "testReport", null, null, "plain")]
    [InlineData("runThenWriteReport", "testReport", "*", null, "plain")]
    [InlineData("failRunThenEdit", "negative", null, "changed after it ran", "plain")]
    [InlineData("failRunThenEditUnrelated", "negative", "src/**", null, "plain")]
    [InlineData("buildThenEditSource", "build", null, "changed after it ran", "plain")]
    [InlineData("runThenEditThenRevert", "commandSucceeded", null, null, "plain")]
    [InlineData("runThenEditThenRevert", "testReport", null, null, "plain")]
    [InlineData("runThenDelete", "commandSucceeded", null, "changed after it ran", "plain")]
    [InlineData("runThenScratchFile", "commandSucceeded", null, null, "plain")]
    [InlineData("ownEditSeen", "ownEdit", null, null, "plain")]
    [InlineData("ownEditSeen", "ownEdit", "src/**", null, "plain")]
    [InlineData("shellEditRunThenWrite", "commandSucceeded", null, "changed after it ran", "plain")]
    [InlineData("runThenShellEditUnseen", "commandSucceeded", "src/**", "changed after it ran", "plain")]
    [InlineData("runThenShellEditUnseen", "testReport", "src/**", "changed after it ran", "plain")]
    [InlineData("runThenShellEditUnseen", "acceptance", "src/**", "changed after it ran", "plain")]
    [InlineData("runThenShellEditUnseen", "commandSucceeded", "docs/**", null, "plain")]
    [InlineData("runThenShellRenameUnseen", "commandSucceeded", "src/**", "changed after it ran", "plain")]
    [InlineData("runThenShellCreateUnseen", "commandSucceeded", "src/**", "changed after it ran", "plain")]
    [InlineData("runThenShellDeleteUnseen", "commandSucceeded", "src/**", "changed after it ran", "plain")]
    [InlineData("runThenShellEditIgnored", "commandSucceeded", "src/**", "changed after it ran", "plain")]
    [InlineData("runThenShellEditRevertUnseen", "commandSucceeded", "src/**", null, "plain")]
    [InlineData("shellEditUnseenThenRun", "commandSucceeded", "src/**", null, "plain")]
    [InlineData("runThenEditOutside", "commandSucceeded", "{shared}/**", "changed after it ran", "plain")]
    [InlineData("runThenEditOutside", "acceptance", "{shared}/**", "outside the work folder", "plain")]
    [InlineData("runThenUnreadable", "commandSucceeded", "src/**", "can't be checked", "plain")]
    [InlineData("runThenBackgroundEditsUnseen", "commandSucceeded", "src/**", "changed after it ran", "plain")]
    [InlineData("runThenBackgroundEditsSeen", "commandSucceeded", null, "changed after it ran", "plain")]
    [InlineData("runThenShellEditUnseenLaterTurn", "commandSucceeded", "src/**", "changed after it ran", "saved")]
    [InlineData("runThenShellEditUnseenLaterTurn", "commandSucceeded", "src/**", "changed after it ran", "compact")]
    [InlineData("runThenShellEditUnseenLaterTurn", "commandSucceeded", "src/**", "changed after it ran", "lost")]
    [InlineData("branchEditsDuringRun", "slow", "src/**", "changed while it ran", "parallel")]
    [InlineData("branchEditStartedBeforeRun", "slow", null, "changed after it ran", "parallel")]
    [InlineData("runThenEditDocs_twoChecks", "twoChecks", null, "`sh {dir}/docs.sh`", "plain")]
    [InlineData("runThenEditCoveredLaterTurn", "commandSucceeded", null, "changed after it ran", "saved")]
    [InlineData("runThenEditCoveredLaterTurn", "commandSucceeded", null, "changed after it ran", "compact")]
    [InlineData("runThenEditCoveredLaterTurn", "acceptance", null, "changed after it ran", "saved")]
    [InlineData("runThenEditLost", "commandSucceeded", null, "changed after it ran", "lost")]
    [InlineData("runThenEditLost", "testReport", null, "changed after it ran", "lost")]
    [InlineData("runThenRevertLost", "commandSucceeded", null, null, "lost")]
    [InlineData("runThenEditUnrelatedLost", "commandSucceeded", "src/**", null, "lost")]
    [InlineData("branchRunsOtherEdits", "commandSucceeded", null, "changed after it ran", "parallel")]
    [InlineData("branchRunsOtherEdits", "testReport", null, "changed after it ran", "parallel")]
    [InlineData("branchRunsOtherEditsDocs", "commandSucceeded", "src/**", null, "parallel")]
    [InlineData("branchRunsOtherEditsFirst", "commandSucceeded", null, null, "parallel")]
    public async Task VerificationEvidence_IsStaleOnceWhatItCheckedChanges(string scenario, string gate, string? dependsOn, string? problem, string mode)
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(_tempHome, "fresh");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        Directory.CreateDirectory(Path.Combine(dir, "docs"));
        const string good = "echo 4\n", bad = "echo 5\n";
        File.WriteAllText(Path.Combine(dir, "src", "calc.sh"), good);
        File.WriteAllText(Path.Combine(dir, "src", "extra.sh"), "echo extra\n");
        File.WriteAllText(Path.Combine(dir, "docs", "notes.md"), "notes\n");
        File.WriteAllText(Path.Combine(dir, "test.sh"), $"out=$(sh {dir}/src/calc.sh)\necho \"got $out\"\n[ \"$out\" = 4 ] && echo TESTS_PASSED\n");
        File.WriteAllText(Path.Combine(dir, "docs.sh"), $"test -s {dir}/docs/notes.md && echo DOCS_BUILT\n");
        File.WriteAllText(Path.Combine(dir, "build.sh"), $"mkdir -p {dir}/out && cp {dir}/src/calc.sh {dir}/out/ && echo BUILD_OK\n");
        // slowtest reads calc.sh, then takes 2s to "check" it: an edit in that window is one the pass never saw.
        File.WriteAllText(Path.Combine(dir, "slowtest.sh"), $"out=$(sh {dir}/src/calc.sh)\nsleep 2\n[ \"$out\" = 4 ] && echo TESTS_PASSED\n");
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "src/gen.sh\n");
        File.WriteAllText(Path.Combine(dir, "src", "gen.sh"), "echo generated\n");
        var shared = Path.Combine(_tempHome, "shared");
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "lib.sh"), "echo lib\n");
        // ownedit rewrites a file the agent has read, then tests: its own edit, which its pass already shows.
        File.WriteAllText(Path.Combine(dir, "ownedit.sh"), $"echo \"echo extra v2\" > {dir}/src/extra.sh\nsh {dir}/test.sh\n");
        string test = $"sh {dir}/test.sh", docs = $"sh {dir}/docs.sh", build = $"sh {dir}/build.sh", slow = $"sh {dir}/slowtest.sh";
        var sh = (string script) => $"run:sh -c '{script}'";
        var reportPath = Path.Combine(dir, "test-results.json");
        var brief = Path.Combine(dir, "brief.json");
        var write = (string rel, string content) => $"write:{Path.Combine(dir, rel)}:{content}";
        var check = gate switch { "build" => build, "slow" => slow, "ownEdit" => $"sh {dir}/ownedit.sh", _ => test };
        var report = $"write:{reportPath}:" + JsonSerializer.Serialize(new { results = new[] { new { criterion = "it adds", status = "PASS", command = test } } });
        var afterRun = gate == "testReport" ? new[] { report } : [];
        var negative = $"write:{reportPath}:" + JsonSerializer.Serialize(new { results = new[] { new
            { criterion = "a wrong sum fails", status = "PASS", command = test, expected_exit_code = 1, expected_output = "got 5" } } });
        string[][] turns = scenario switch
        {
            "runThenEditCovered" => [[$"run:{check}", .. afterRun, write("src/calc.sh", bad)]],
            "editThenRun" => [[write("src/calc.sh", good), $"run:{check}"]],
            "runThenEditCoveredLaterTurn" => [[$"run:{check}", .. afterRun], [write("src/calc.sh", bad)]],
            "runThenShellEdit" => [[$"read:{dir}/src/calc.sh", $"run:{check}", $"run:sed -i s/4/5/ {dir}/src/calc.sh"]],
            "runThenEditUnrelated" => [[$"run:{check}", .. afterRun, write("docs/notes.md", "more notes\n")]],
            "runThenWriteReport" => [[$"run:{check}", report]],
            "failRunThenEdit" => [[write("src/calc.sh", bad), $"run:{check}", negative, write("src/calc.sh", "echo 6\n")]],
            "failRunThenEditUnrelated" => [[write("src/calc.sh", bad), $"run:{check}", negative, write("docs/notes.md", "more notes\n")]],
            "buildThenEditSource" => [[$"run:{build}", write("src/extra.sh", "echo changed\n")]],
            "runThenEditThenRevert" => [[$"run:{check}", .. afterRun, write("src/calc.sh", bad), write("src/calc.sh", good)]],
            "runThenDelete" => [[$"run:{check}", $"delete:{dir}/src/extra.sh"]],
            "runThenShellEditUnseen" => [[$"run:{check}", .. afterRun, sh($"echo \"echo 5\" > {dir}/src/calc.sh")]],
            "runThenShellEditUnseenLaterTurn" => [[$"run:{check}"], [sh($"echo \"echo 5\" > {dir}/src/calc.sh")]],
            "runThenShellRenameUnseen" => [[$"run:{check}", sh($"mv {dir}/src/extra.sh {dir}/src/extra2.sh")]],
            "runThenShellCreateUnseen" => [[$"run:{check}", sh($"echo x > {dir}/src/new.sh")]],
            "runThenShellDeleteUnseen" => [[$"run:{check}", sh($"rm {dir}/src/extra.sh")]],
            "runThenShellEditIgnored" => [[$"run:{check}", sh($"echo changed > {dir}/src/gen.sh")]],
            "runThenShellEditRevertUnseen" => [[$"run:{check}", sh($"echo changed > {dir}/src/extra.sh"), sh($"echo echo extra > {dir}/src/extra.sh")]],
            "shellEditUnseenThenRun" => [[sh($"echo changed > {dir}/src/extra.sh"), $"run:{check}"]],
            "runThenEditOutside" => [[$"run:{check}", sh($"echo changed > {shared}/lib.sh")]],
            "runThenUnreadable" => [[$"run:{check}", $"run:chmod 000 {dir}/src/extra.sh"]],
            "runThenBackgroundEditsUnseen" => [[$"run:{check}", $"bg:sleep 1; echo \"echo 5\" > {dir}/src/calc.sh", $"slow:read:{dir}/docs/notes.md"]],
            "runThenBackgroundEditsSeen" => [[$"read:{dir}/src/calc.sh", $"run:{check}", $"bg:sleep 1; echo \"echo 5\" > {dir}/src/calc.sh", $"slow:read:{dir}/docs/notes.md"]],
            "branchEditsDuringRun" => [[$"run:{check}"], ["run:sleep 1", sh($"echo \"echo 5\" > {dir}/src/calc.sh")]],
            "branchEditStartedBeforeRun" => [[$"read:{dir}/src/calc.sh", "run:sleep 0.5", $"run:{check}"], [sh($"sleep 1.5; echo \"echo 5\" > {dir}/src/calc.sh")]],
            "ownEditSeen" => [[$"read:{dir}/src/extra.sh", $"run:{check}"]],
            "shellEditRunThenWrite" => [[$"read:{dir}/src/calc.sh", sh($"echo \"echo 4 # v2\" > {dir}/src/calc.sh"), $"run:{check}", sh($"echo \"echo 5\" > {dir}/src/calc.sh")]],
            "runThenScratchFile" => [[$"run:{check}", write("src/scratch.sh", "echo tmp\n"), $"delete:{dir}/src/scratch.sh"]],
            "runThenEditDocs_twoChecks" => [[$"run:{test}", $"run:{docs}", write("docs/notes.md", "")]],
            "runThenEditLost" => [[$"run:{check}", .. afterRun], [write("src/calc.sh", bad)]],
            "runThenRevertLost" => [[$"run:{check}"], [write("src/calc.sh", bad), write("src/calc.sh", good)]],
            "runThenEditUnrelatedLost" => [[$"run:{check}"], [write("docs/notes.md", "more notes\n")]],
            "branchRunsOtherEdits" => [[$"run:{check}", .. afterRun], ["run:sleep 2", write("src/calc.sh", bad)]],
            "branchRunsOtherEditsDocs" => [[$"run:{check}"], ["run:sleep 2", write("docs/notes.md", "more notes\n")]],
            "branchRunsOtherEditsFirst" => [["run:sleep 2", $"run:{check}", .. afterRun], [write("src/extra.sh", "echo other\n")]],
            _ => throw new ArgumentException(scenario),
        };
        File.WriteAllText(brief, JsonSerializer.Serialize(new
        {
            acceptance_criteria = new object[]
            {
                dependsOn is null
                    ? new { criterion = "it adds", test_command = check, expected_output_contains = "TESTS_PASSED" }
                    : new { criterion = "it adds", test_command = check, expected_output_contains = "TESTS_PASSED", depends_on = new[] { Dep(dependsOn) } },
            }
        }));
        problem = problem?.Replace("{dir}", dir);
        string Dep(string glob) => glob.StartsWith("{shared}", StringComparison.Ordinal) ? glob.Replace("{shared}", shared) : $"{dir}/{glob}";

        // The lost try's second turn runs once, then a stop loses it; the resumed try only hands off.
        var done = new int[turns.Length];
        string? correction = null;
        ScriptedLlmServer.Turn Act(string action)
        {
            var (kind, rest) = (action[..action.IndexOf(':')], action[(action.IndexOf(':') + 1)..]);
            switch (kind)
            {
                case "run": return ScriptedLlmServer.Turn.Call("shell_run", new { command = rest });
                case "read": return ScriptedLlmServer.Turn.Call("read_file", new { path = rest });
                case "delete": return ScriptedLlmServer.Turn.Call("delete_file", new { path = rest });
                case "bg": return ScriptedLlmServer.Turn.Call("shell_run_background", new { command = rest });
                case "slow": Thread.Sleep(2500); return Act(rest);
                default:
                    var at = rest.IndexOf(':', 1);
                    return ScriptedLlmServer.Turn.Call("write_file", new { path = rest[..at], content = rest[(at + 1)..] });
            }
        }
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Build it." });
            var text = Text(req);
            var at = text.IndexOf("changed after it ran", StringComparison.Ordinal) is var i and >= 0 ? i
                : new[] { "changed while it ran", "can't be checked", "didn't run and exit 0 this run", "aren't backed by a command this run ran", "acceptance criteria have not been verified" }
                    .Select(m => text.IndexOf(m, StringComparison.Ordinal)).FirstOrDefault(n => n >= 0, -1);
            if (at >= 0 && !req.SystemMentions("AGENT_OTHER"))
            {
                correction ??= text[Math.Max(0, at - 400)..];
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" });
            }
            var index = mode == "parallel" ? (req.SystemMentions("AGENT_OTHER") ? 1 : 0)
                : Array.FindIndex(done, d => d == 0);
            if (req.SystemMentions("AGENT_JOIN") || index < 0)
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
            lock (done)
            {
                if (done[index] == 0 && req.ToolResults < turns[index].Length) return Act(turns[index][req.ToolResults]);
                if (done[index] == 0) { done[index] = 1; return ScriptedLlmServer.Turn.Say($"Turn {index + 1} done."); }
            }
            return mode == "parallel" ? ScriptedLlmServer.Turn.Say("Done.") : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        var depends = dependsOn is null ? "" : $", dependsOn: [ \"{Dep(dependsOn)}\" ]";
        var requires = gate switch
        {
            "testReport" or "negative" => $"{{ testReport: testResults{depends} }}",
            "acceptance" => "{ acceptanceCriteriaPassed: brief }",
            "twoChecks" => $"{{ commandSucceeded: \"{test}\", dependsOn: [ \"{dir}/src/**\" ] }}, {{ commandSucceeded: \"{docs}\", dependsOn: [ \"{dir}/docs/**\" ] }}",
            _ => $"{{ commandSucceeded: \"{check}\"{depends} }}",
        };
        var flow = mode == "parallel"
            ? $$"""
                  Other:
                    tools: [Shell, FileSystem]
                    instructions: AGENT_OTHER. Edit.
                  Joiner:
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
        var yaml = $$"""
            team: Fresh
            artifacts:
              testResults: { path: {{reportPath}} }
              brief: { path: {{brief}} }
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Developer:
                tools: [Shell, FileSystem]
                instructions: AGENT_DEVELOPER. Build.
            """ + "\n" + flow;
        var stop = mode switch
        {
            "saved" or "compact" => (m => m.AgentName == "Developer" && m.Content == "Turn 2 done.", true),
            "lost" => (m => m.AgentName == "Developer" && m.Content == "Turn 2 done.", false),
            _ => ((Func<AgentMessage, bool> At, bool AfterSaving)?)null,
        };
        var (_, crashed) = await CrashThenResumeAsync(llm, dir, yaml, stop, compactOnResume: mode == "compact");

        Assert.Equal(stop is not null, crashed);
        if (problem is null)
            Assert.Null(correction);
        else
        {
            Assert.NotNull(correction);
            Assert.Contains(problem, correction);
        }
    }

    // acceptanceCriteriaPassed through the real shell, change tracker, change log and gate. Each criterion is met only by the
    // last saved run of its own test_command; `P` is `weather.sh Paris` (prints "Paris: sunny"), `R` is `weather.sh Rome`.
    // The rows reproduce each way text used to satisfy a criterion it wasn't tied to: another command printing it (even
    // a `cat` of the brief that defines it), a failed or masked run, a stopped try, one run covering several criteria,
    // and another parallel branch's output. "saved"/"savedCompacted"/"lost" stop the run after or before the turn was
    // saved; "parallel" runs the commands in one branch of a fan-out and checks them at the join.
    [Theory]
    [InlineData("exact", "plain", null)]
    [InlineData("whitespace", "plain", null)]
    [InlineData("unrelatedEcho", "plain", "its test_command never ran this run")]
    [InlineData("catBrief", "plain", "its test_command never ran this run")]
    [InlineData("noTestCommand_catBrief", "plain", "names no test_command")]
    [InlineData("noTestCommand_realRun", "plain", "names no test_command")]
    [InlineData("failed", "plain", "its test_command ran but didn't exit 0 (it exited 1)")]
    [InlineData("missing", "plain", "its test_command ran but didn't exit 0 (it exited 127)")]
    [InlineData("maskedTestCommand", "plain", "exits 0 even when it fails")]
    [InlineData("maskedRun", "plain", "`" + "{dir}/weather.sh Paris || true` did")]
    [InlineData("passedThenFailed", "plain", "passed earlier, but its last run didn't exit 0 (it exited 1)")]
    [InlineData("failedThenPassed", "plain", null)]
    [InlineData("otherCase", "plain", "only in another case")]
    [InlineData("longOutput", "plain", null)]
    [InlineData("oneRunTwoCriteria", "plain", "✗ Rome is sunny: its test_command never ran this run")]
    [InlineData("twoCriteriaOneCommand", "plain", null)]
    [InlineData("exact", "saved", null)]
    [InlineData("exact", "savedCompacted", null)]
    [InlineData("exact", "lost", "its test_command never ran this run")]
    [InlineData("exact", "parallel", null)]
    [InlineData("otherBranch", "parallel", "✗ Rome is sunny: its test_command never ran this run")]
    public async Task AcceptanceCriteria_AreMetOnlyByTheirOwnTestCommand(string scenario, string mode, string? problem)
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(_tempHome, "accept");
        Directory.CreateDirectory(dir);
        var program = Path.Combine(dir, "weather.sh");
        File.WriteAllText(program, """
            #!/bin/sh
            case "$1" in
              Atlantis) echo "error: city not found: $1" >&2; exit 1 ;;
              Flips) n=$(cat "$0.count" 2>/dev/null || echo 0); echo $((n + 1)) > "$0.count"; echo "run $n: Paris: sunny"; [ "$n" = "$2" ] && exit 1; exit 0 ;;
              Long) i=0; while [ $i -lt 3000 ]; do echo "line $i of the build log"; i=$((i + 1)); done; echo "BUILD SUCCEEDED" ;;
              *) echo "$1: sunny" ;;
            esac
            """.Replace("\r", ""));
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var brief = Path.Combine(dir, "brief.json");
        string p = $"{program} Paris", r = $"{program} Rome";
        object Criterion(string name, string? command, string expected) => command is null
            ? new { criterion = name, expected_output_contains = expected }
            : new { criterion = name, test_command = command, expected_output_contains = expected };
        var (criteria, runs) = scenario switch
        {
            "otherBranch" => (new[] { Criterion("Paris is sunny", p, "Paris: sunny"), Criterion("Rome is sunny", r, "Rome: sunny") }, new[] { p }),
            "exact" => (new[] { Criterion("Paris is sunny", p, "Paris: sunny") }, new[] { p }),
            "whitespace" => (new[] { Criterion("Paris is sunny", p, "Paris: sunny") }, new[] { $"  {program}   Paris\t" }),
            "unrelatedEcho" => (new[] { Criterion("Paris is sunny", p, "Paris: sunny") }, new[] { "echo 'Paris: sunny'" }),
            "catBrief" => (new[] { Criterion("Paris is sunny", p, "Paris: sunny") }, new[] { $"cat {brief}" }),
            "noTestCommand_catBrief" => (new[] { Criterion("Paris is sunny", null, "Paris: sunny") }, new[] { $"cat {brief}" }),
            "noTestCommand_realRun" => (new[] { Criterion("Paris is sunny", null, "Paris: sunny") }, new[] { p }),
            "failed" => (new[] { Criterion("Atlantis is reported", $"{program} Atlantis", "city not found") }, new[] { $"{program} Atlantis" }),
            "missing" => (new[] { Criterion("Paris is sunny", $"{dir}/wether.sh Paris", "Paris: sunny") }, new[] { $"{dir}/wether.sh Paris" }),
            "maskedTestCommand" => (new[] { Criterion("Atlantis is reported", $"{program} Atlantis; echo 'city not found'", "city not found") }, new[] { $"{program} Atlantis; echo 'city not found'" }),
            "maskedRun" => (new[] { Criterion("Paris is sunny", p, "Paris: sunny") }, new[] { $"{p} || true" }),
            "passedThenFailed" => (new[] { Criterion("Paris is sunny", $"{program} Flips 1", "Paris: sunny") }, new[] { $"{program} Flips 1", $"{program} Flips 1" }),
            "failedThenPassed" => (new[] { Criterion("Paris is sunny", $"{program} Flips 0", "Paris: sunny") }, new[] { $"{program} Flips 0", $"{program} Flips 0" }),
            "otherCase" => (new[] { Criterion("Paris is sunny", p, "PARIS: SUNNY") }, new[] { p }),
            "longOutput" => (new[] { Criterion("It builds", $"{program} Long", "BUILD SUCCEEDED") }, new[] { $"{program} Long" }),
            "oneRunTwoCriteria" => (new[] { Criterion("Paris is sunny", p, "Paris: sunny"), Criterion("Rome is sunny", r, "Rome: sunny") }, new[] { $"{p} && {r}", p }),
            "twoCriteriaOneCommand" => (new[] { Criterion("Paris is sunny", $"{p} && {r}", "Paris: sunny"), Criterion("Rome is sunny", $"{p} && {r}", "Rome: sunny") }, new[] { $"{p} && {r}" }),
            _ => throw new ArgumentException(scenario),
        };
        File.WriteAllText(brief, JsonSerializer.Serialize(new { acceptance_criteria = criteria }));
        problem = problem?.Replace("{dir}", dir);

        var tried = 0;
        string? correction = null;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Check it." });
            if (req.SystemMentions("AGENT_OTHER"))
                return scenario == "otherBranch" && req.ToolResults == 0
                    ? ScriptedLlmServer.Turn.Call("shell_run", new { command = "echo 'Rome: sunny'" })
                    : ScriptedLlmServer.Turn.Say("Nothing to do.");
            var text = Text(req);
            var at = text.IndexOf("acceptance criteria have not been verified", StringComparison.Ordinal);
            if (at >= 0)
            {
                correction ??= text[at..];
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" });
            }
            if (req.SystemMentions("AGENT_DEVELOPER") && Volatile.Read(ref tried) == 0)
            {
                if (req.ToolResults < runs.Length) return ScriptedLlmServer.Turn.Call("shell_run", new { command = runs[req.ToolResults] });
                Volatile.Write(ref tried, 1);
                return ScriptedLlmServer.Turn.Say("Checked.");
            }
            return mode == "parallel" && req.SystemMentions("AGENT_DEVELOPER")
                ? ScriptedLlmServer.Turn.Say("Checked.")
                : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        var yaml = mode == "parallel"
            ? $$"""
                team: Accepted
                artifacts:
                  brief: { path: {{brief}} }
                agents:
                  Planner:
                    instructions: AGENT_PLANNER. Plan.
                  Developer:
                    tools: [Shell]
                    instructions: AGENT_DEVELOPER. Check.
                  Other:
                    instructions: AGENT_OTHER. Wait.
                  Joiner:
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
                        requires: [ { acceptanceCriteriaPassed: brief } ]
                      - to: end
                        name: replan
                """
            : $$"""
                team: Accepted
                artifacts:
                  brief: { path: {{brief}} }
                agents:
                  Planner:
                    instructions: AGENT_PLANNER. Plan.
                  Developer:
                    tools: [Shell]
                    instructions: AGENT_DEVELOPER. Check.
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
                """;
        if (scenario == "otherBranch")
            yaml = yaml.Replace("instructions: AGENT_OTHER. Wait.", "tools: [Shell]\n    instructions: AGENT_OTHER. Wait.");
        var stop = mode switch
        {
            "saved" or "savedCompacted" => (m => m.AgentName == "Developer" && m.Content == "Checked.", true),
            "lost" => (m => m.AgentName == "Developer" && m.Content == "Checked.", false),
            _ => ((Func<AgentMessage, bool> At, bool AfterSaving)?)null,
        };
        var (_, crashed) = await CrashThenResumeAsync(llm, dir, yaml, stop, compactOnResume: mode == "savedCompacted");

        Assert.Equal(stop is not null, crashed);
        if (problem is null)
            Assert.Null(correction);
        else
        {
            Assert.NotNull(correction);
            Assert.Contains(problem, correction);
            Assert.Contains("Run each criterion's test_command exactly as written", correction);
        }
        var saved = ChangeLogEntries(dir).SelectMany(e => e.CommandsRun).Select(c => c.Command).ToList();
        if (mode == "lost") Assert.Empty(saved);
        else Assert.Equal(runs.Length, saved.Count(c => runs.Contains(c)));
        if (scenario == "otherBranch") Assert.Contains("echo 'Rome: sunny'", saved);
    }

    // Both gates through the real shell, change tracker, graph and gate, against a program that fails in each way a test
    // can: the failure it expects (exit 1, "city not found"), a crash with the same code, a path that can't start (127), a
    // kill (137) and an unexpected success. `script:` runs through shell_run_script. "saved" stops the run after the turn
    // was saved and resumes it (compacting with "savedCompacted"); "lost" stops it before, so the resumed try, which only
    // hands off, has no run; "parallel" runs the command in one branch of a fan-out and checks it at the join.
    [Theory]
    [InlineData("commandSucceeded", "echo SUITE_PASSED", "echo SUITE_PASSED", null, null, null, "plain")]
    [InlineData("commandSucceeded", "echo SUITE_PASSED --verbose", "echo SUITE_PASSED", null, null, "didn't run and exit 0", "plain")]
    [InlineData("commandSucceeded", "echo SUITE_PASSED", "echo SUITE_PASSED --verbose", null, null, "didn't run and exit 0", "plain")]
    [InlineData("commandSucceeded", "echo suite_passed", "echo SUITE_PASSED", null, null, "case kept", "plain")]
    [InlineData("commandSucceeded", "echo   SUITE_PASSED\t", "echo SUITE_PASSED", null, null, null, "plain")]
    [InlineData("commandSucceeded", "script:set -e\necho SUITE_PASSED\n", "set -e\necho SUITE_PASSED", null, null, null, "plain")]
    [InlineData("commandSucceeded", "script:set -e\necho SUITE_PASSED\n", "echo SUITE_PASSED", null, null, "ran inside a longer script", "plain")]
    [InlineData("commandSucceeded", "{dir}/wether.sh Paris", "{dir}/wether.sh Paris", null, null, "ran but didn't exit 0", "plain")]
    [InlineData("commandSucceeded", "! {dir}/weather.sh Atlantis", "! {dir}/weather.sh Atlantis", null, null, "for any reason", "plain")]
    [InlineData("commandSucceeded", "echo SUITE_PASSED", "echo SUITE_PASSED", null, null, null, "saved")]
    [InlineData("commandSucceeded", "echo SUITE_PASSED", "echo SUITE_PASSED", null, null, null, "savedCompacted")]
    [InlineData("commandSucceeded", "echo SUITE_PASSED", "echo SUITE_PASSED", null, null, "didn't run and exit 0", "lost")]
    [InlineData("commandSucceeded", "echo SUITE_PASSED", "echo SUITE_PASSED", null, null, null, "parallel")]
    [InlineData("commandSucceeded", "echo SUITE_PASSED --verbose", "echo SUITE_PASSED", null, null, "didn't run and exit 0", "parallel")]
    [InlineData("testReport", "echo SUITE_PASSED", "echo SUITE_PASSED", null, null, null, "plain")]
    [InlineData("testReport", "echo SUITE_PASSED --verbose", "echo SUITE_PASSED", null, null, "never ran this run", "plain")]
    [InlineData("testReport", "echo suite_passed", "echo SUITE_PASSED", null, null, "with its case", "plain")]
    [InlineData("testReport", "echo   SUITE_PASSED\t", "echo SUITE_PASSED", null, null, null, "plain")]
    [InlineData("testReport", "script:set -e\necho SUITE_PASSED\n", "set -e\necho SUITE_PASSED", null, null, null, "plain")]
    [InlineData("testReport", "{dir}/wether.sh Paris", "{dir}/wether.sh Paris", null, null, "ran but didn't exit 0", "plain")]
    [InlineData("testReport", "{dir}/weather.sh Atlantis", "{dir}/weather.sh Atlantis", 1, "city not found", null, "plain")]
    [InlineData("testReport", "{dir}/weather.sh Crash", "{dir}/weather.sh Crash", 1, "city not found", "doesn't contain \"city not found\"", "plain")]
    [InlineData("testReport", "{dir}/wether.sh Atlantis", "{dir}/wether.sh Atlantis", 1, "city not found", "exited 127, not 1: the command couldn't start", "plain")]
    [InlineData("testReport", "{dir}/weather.sh Killed", "{dir}/weather.sh Killed", 1, "city not found", "exited 137, not 1: it was killed by a signal", "plain")]
    [InlineData("testReport", "{dir}/weather.sh Paris", "{dir}/weather.sh Paris", 1, "city not found", "exited 0: the failure it tests didn't happen", "plain")]
    [InlineData("testReport", "{dir}/weather.sh Atlantis", "{dir}/weather.sh Atlantis", null, null, "ran but didn't exit 0", "plain")]
    [InlineData("testReport", "! {dir}/weather.sh Atlantis", "! {dir}/weather.sh Atlantis", null, null, "for any reason", "plain")]
    [InlineData("testReport", "! {dir}/weather.sh Crash", "! {dir}/weather.sh Crash", null, null, "for any reason", "plain")]
    [InlineData("testReport", "! {dir}/wether.sh Atlantis", "! {dir}/wether.sh Atlantis", null, null, "even when it couldn't start", "plain")]
    [InlineData("testReport", "script:{dir}/weather.sh Atlantis\n", "{dir}/weather.sh Atlantis", 1, "city not found", null, "plain")]
    [InlineData("testReport", "{dir}/weather.sh Atlantis", "{dir}/weather.sh Atlantis", 1, "city not found", null, "saved")]
    [InlineData("testReport", "{dir}/weather.sh Atlantis", "{dir}/weather.sh Atlantis", 1, "city not found", null, "savedCompacted")]
    [InlineData("testReport", "{dir}/weather.sh Atlantis", "{dir}/weather.sh Atlantis", 1, "city not found", "never ran this run", "lost")]
    [InlineData("testReport", "{dir}/weather.sh Atlantis", "{dir}/weather.sh Atlantis", 1, "city not found", null, "parallel")]
    [InlineData("testReport", "{dir}/weather.sh Crash", "{dir}/weather.sh Crash", 1, "city not found", "doesn't contain", "parallel")]
    public async Task CommandVerification_ThroughTheRealShell(string gate, string run, string cited, int? code, string? expected, string? problem, string mode)
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(_tempHome, "verify");
        Directory.CreateDirectory(dir);
        var program = Path.Combine(dir, "weather.sh");
        File.WriteAllText(program, """
            #!/bin/sh
            case "$1" in
              Atlantis) echo "error: city not found: $1" >&2; exit 1 ;;
              Crash) echo "Traceback (most recent call last):" >&2; echo "ImportError: No module named requests" >&2; exit 1 ;;
              Killed) kill -9 $$ ;;
              *) echo "$1: sunny" ;;
            esac
            """.Replace("\r", ""));
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        run = run.Replace("{dir}", dir);
        cited = cited.Replace("{dir}", dir);
        var script = run.StartsWith("script:", StringComparison.Ordinal);
        if (script) run = run["script:".Length..];

        var reportPath = Path.Combine(dir, "test-results.json");
        var reportJson = code is null
            ? JsonSerializer.Serialize(new { results = new[] { new { criterion = "it builds", status = "PASS", command = cited } } })
            : JsonSerializer.Serialize(new { results = new[] { new { criterion = "it builds", status = "PASS", command = cited, expected_exit_code = code, expected_output = expected } } });
        var tried = 0;
        string? correction = null;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Test it." });
            if (req.SystemMentions("AGENT_OTHER"))
                return ScriptedLlmServer.Turn.Say("Nothing to do.");
            var text = Text(req);
            var at = Math.Max(text.IndexOf("aren't backed by a command this run ran", StringComparison.Ordinal),
                              text.IndexOf("didn't run and exit 0 this run", StringComparison.Ordinal));
            if (at >= 0)
            {
                correction ??= text[at..];
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" });
            }
            if (req.SystemMentions("AGENT_DEVELOPER") && Volatile.Read(ref tried) == 0)
                switch (req.ToolResults)
                {
                    case 0: return ScriptedLlmServer.Turn.Call(script ? "shell_run_script" : "shell_run", script ? new { script = run } : (object)new { command = run });
                    case 1 when gate == "testReport": return ScriptedLlmServer.Turn.Call("write_file", new { path = reportPath, content = reportJson });
                    default: Volatile.Write(ref tried, 1); return ScriptedLlmServer.Turn.Say("Tested.");
                }
            return mode == "parallel" && req.SystemMentions("AGENT_DEVELOPER")
                ? ScriptedLlmServer.Turn.Say("Tested.")
                : ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        var requires = gate == "testReport" ? "{ testReport: testResults }" : $"{{ commandSucceeded: {JsonSerializer.Serialize(cited)} }}";
        var yaml = mode == "parallel"
            ? $$"""
                team: Tested
                artifacts:
                  testResults: { path: {{reportPath}} }
                agents:
                  Planner:
                    instructions: AGENT_PLANNER. Plan.
                  Developer:
                    tools: [Shell, FileSystem]
                    instructions: AGENT_DEVELOPER. Test.
                  Other:
                    instructions: AGENT_OTHER. Wait.
                  Joiner:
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
                team: Tested
                artifacts:
                  testResults: { path: {{reportPath}} }
                agents:
                  Planner:
                    instructions: AGENT_PLANNER. Plan.
                  Developer:
                    tools: [Shell, FileSystem]
                    instructions: AGENT_DEVELOPER. Test.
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
        var stop = mode switch
        {
            "saved" or "savedCompacted" => (m => m.AgentName == "Developer" && m.Content == "Tested.", true),
            "lost" => (m => m.AgentName == "Developer" && m.Content == "Tested.", false),
            _ => ((Func<AgentMessage, bool> At, bool AfterSaving)?)null,
        };
        var (_, crashed) = await CrashThenResumeAsync(llm, dir, yaml, stop, compactOnResume: mode == "savedCompacted");

        Assert.Equal(stop is not null, crashed);
        if (problem is null)
            Assert.Null(correction);
        else
        {
            Assert.NotNull(correction);
            Assert.Contains(problem, correction);
        }
        // Each run is saved once, whole, as it ran, and the lost try's run isn't saved at all.
        var saved = GraphNodes(dir, "CommandRun").Select(n => n.Command).ToList();
        if (mode == "lost") Assert.Empty(saved);
        else Assert.Equal([run], saved);
    }

    // Each PASS must cite, verbatim, a command this session saved that exited 0. Run through the real shell, change
    // tracker, evidence graph and gate; "earlier" seeds the same change log and graph from another session first.
    [Theory]
    [InlineData("exact", "echo SUITE_PASSED", "echo SUITE_PASSED", null)]
    [InlineData("noCommand", "echo SUITE_PASSED", "", "PASS names no command")]
    [InlineData("failed", "test 1 = 2", "test 1 = 2", "ran but didn't exit 0")]
    [InlineData("partOf", "echo SUITE_PASSED --verbose", "echo SUITE_PASSED", "never ran this run")]
    [InlineData("negated", "! test 1 = 2", "! test 1 = 2", "exits 0 whenever `test 1 = 2` fails, for any reason")]
    [InlineData("case", "echo suite_passed", "echo SUITE_PASSED", "never ran this run")]
    [InlineData("whitespace", "echo   SUITE_PASSED\t", "echo SUITE_PASSED", null)]
    [InlineData("longerCited", "echo SUITE_PASSED", "cd . && echo SUITE_PASSED", "never ran this run")]
    [InlineData("earlier", null, "echo SUITE_PASSED", "never ran this run")]
    public async Task TestReport_APassNeedsTheExactCommandThisSessionRanAndExitedZero(string name, string? run, string cited, string? problem)
    {
        var dir = Path.Combine(_tempHome, "rows-" + name);
        Directory.CreateDirectory(dir);
        var reportPath = Path.Combine(dir, "test-results.json");
        var reportJson = JsonSerializer.Serialize(new { results = new[] { new { criterion = "it builds", status = "PASS", command = cited } } });
        if (name == "earlier")
        {
            var before = new ChangeTracker(Path.Combine(dir, "changes.json"),
                evidenceStore: new fuseraft.Orchestration.Tracking.EvidenceStore(Path.Combine(dir, "evidence.json")));
            await before.SetSessionIdAsync("an-earlier-session");
            await before.TrackAsync("shell_run", new Dictionary<string, object?> { ["command"] = cited },
                _ => ValueTask.FromResult<object?>("SUITE_PASSED"), "Developer", CancellationToken.None);
            await before.FlushTurnAsync("Developer", 1);
            File.WriteAllText(reportPath, reportJson);
        }
        var tried = 0;
        string? correction = null;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Test it." });
            var text = Text(req);
            var at = text.IndexOf("aren't backed by a command this run ran", StringComparison.Ordinal);
            if (at >= 0)
            {
                correction ??= text[at..];
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" });
            }
            if (run is not null && Volatile.Read(ref tried) == 0)
                switch (req.ToolResults)
                {
                    case 0: return ScriptedLlmServer.Turn.Call("shell_run", new { command = run });
                    case 1: return ScriptedLlmServer.Turn.Call("write_file", new { path = reportPath, content = reportJson });
                    default: Volatile.Write(ref tried, 1); break;
                }
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        await CrashThenResumeAsync(llm, dir, $$"""
            team: Tested
            artifacts:
              testResults: { path: {{reportPath}} }
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Developer:
                tools: [Shell, FileSystem]
                instructions: AGENT_DEVELOPER. Test.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: Developer
                    name: build
                Developer:
                  - to: end
                    name: done
                    requires: [ { testReport: testResults } ]
                  - to: end
                    name: replan
            """, null);

        if (problem is null)
            Assert.Null(correction);
        else
        {
            Assert.NotNull(correction);
            Assert.Contains("it builds:", correction);
            Assert.Contains(problem, correction);
            Assert.Contains("exited 0", correction);
        }
        if (run is not null)
            Assert.Contains(LoggedCommands(dir), c => c == run);
    }

    // What a run counts as a command that passed, whichever tool ran it: a command, a script (cited whole, as it ran), a
    // background job (only started, so never a pass), and a command whose exit status can't show a failure.
    [Theory]
    [InlineData("shell_run", "test 1 = 1", "test 1 = 1", "testReport", null)]
    [InlineData("shell_run", "cd . && test 1 = 1", "cd . && test 1 = 1", "testReport", null)]
    [InlineData("shell_run", "test 1 = 1 || exit 1", "test 1 = 1 || exit 1", "testReport", null)]
    [InlineData("shell_run", "set -o pipefail; test 1 = 1 | cat", "set -o pipefail; test 1 = 1 | cat", "testReport", null)]
    [InlineData("shell_run", "test 1 = 2 || true", "test 1 = 2 || true", "testReport", "`|| true`")]
    [InlineData("shell_run", "test 1 = 2 | cat", "test 1 = 2 | cat", "testReport", "pipefail")]
    [InlineData("shell_run", "test 1 = 2; echo done", "test 1 = 2; echo done", "testReport", "`echo done` runs after `test 1 = 2` fails")]
    [InlineData("shell_run", "if test 1 = 2; then echo ok; fi", "if test 1 = 2; then echo ok; fi", "testReport", "picks a branch")]
    [InlineData("shell_run", "cmd='test 1 = 1'; eval \"$cmd\"", "cmd='test 1 = 1'; eval \"$cmd\"", "testReport", "can't be checked: `eval` runs a command built")]
    [InlineData("shell_run", "test -d . || mkdir -p out; test 1 = 1", "test -d . || mkdir -p out; test 1 = 1", "testReport", "`|| mkdir -p out` runs when `test -d .` fails")]
    [InlineData("shell_run_background", "echo SUITE_PASSED", "echo SUITE_PASSED", "testReport", "background")]
    [InlineData("shell_run_script", "set -e\ntest 1 = 1\necho SUITE_PASSED\n", "set -e\ntest 1 = 1\necho SUITE_PASSED\n", "testReport", null)]
    [InlineData("shell_run_script", "set -e\ntest 1 = 1\necho SUITE_PASSED\n", "test 1 = 1", "testReport", "inside")]
    [InlineData("shell_run_script", "test 1 = 2\necho done\n", "test 1 = 2\necho done\n", "testReport", "`echo done` runs after")]
    [InlineData("shell_run_script", "set -e\ntest 1 = 2\necho done\n", "set -e\ntest 1 = 2\necho done\n", "testReport", "didn't exit 0")]
    [InlineData("shell_run", "test 1 = 1", "test 1 = 1", "commandSucceeded", null)]
    [InlineData("shell_run_script", "set -e\ntest 1 = 1\n", "set -e\ntest 1 = 1\n", "commandSucceeded", null)]
    [InlineData("shell_run_script", "set -e\ntest 1 = 1\n", "test 1 = 1", "commandSucceeded", "ran inside a longer script or command")]
    [InlineData("shell_run", "test 1 = 2 || true", "test 1 = 2 || true", "commandSucceeded", "`|| true`")]
    [InlineData("shell_run", "test 1 = 2 || true", "test 1 = 2", "commandSucceeded", "ran, but the check needs `test 1 = 2` itself")]
    [InlineData("shell_run", "c='test 1 = 1'; eval \"$c\"", "c='test 1 = 1'; eval \"$c\"", "commandSucceeded", "can't be checked: `eval` runs a command built")]
    [InlineData("shell_run_background", "echo SUITE_PASSED", "echo SUITE_PASSED", "commandSucceeded", "background")]
    public async Task CommandEvidence_EachMechanismCountsOnlyWhatItsExitStatusShows(string tool, string run, string cited, string gate, string? problem)
    {
        var dir = Path.Combine(_tempHome, "mech");
        Directory.CreateDirectory(dir);
        var reportPath = Path.Combine(dir, "test-results.json");
        var reportJson = JsonSerializer.Serialize(new { results = new[] { new { criterion = "it builds", status = "PASS", command = cited } } });
        var tried = 0;
        string? correction = null;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_PLANNER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "build", goal = "Test it." });
            var text = Text(req);
            var at = Math.Max(text.IndexOf("aren't backed by a command this run ran", StringComparison.Ordinal),
                              text.IndexOf("didn't run and exit 0 this run", StringComparison.Ordinal));
            if (at >= 0)
            {
                correction ??= text[at..];
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" });
            }
            if (Volatile.Read(ref tried) == 0)
                switch (req.ToolResults)
                {
                    case 0: return ScriptedLlmServer.Turn.Call(tool, tool == "shell_run_script" ? new { script = run } : (object)new { command = run });
                    case 1 when gate == "testReport": return ScriptedLlmServer.Turn.Call("write_file", new { path = reportPath, content = reportJson });
                    default: Volatile.Write(ref tried, 1); break;
                }
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        var requires = gate == "testReport" ? "{ testReport: testResults }" : $"{{ commandSucceeded: {JsonSerializer.Serialize(cited)} }}";
        await CrashThenResumeAsync(llm, dir, $$"""
            team: Tested
            artifacts:
              testResults: { path: {{reportPath}} }
            agents:
              Planner:
                instructions: AGENT_PLANNER. Plan.
              Developer:
                tools: [Shell, FileSystem]
                instructions: AGENT_DEVELOPER. Test.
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
            """, null);

        if (problem is null)
            Assert.Null(correction);
        else
        {
            Assert.NotNull(correction);
            Assert.Contains(problem, correction);
        }

        // One record per execution, in the log and the graph alike, saying how it ran and how it ended.
        var exit = problem == "didn't exit 0" ? 1 : 0;
        var logged = ChangeLogEntries(dir);
        if (tool == "shell_run_background")
        {
            Assert.Empty(logged.SelectMany(e => e.CommandsRun));
            Assert.Equal([run], logged.SelectMany(e => e.CommandsStarted ?? []));
            Assert.Empty(GraphNodes(dir, "CommandRun"));
            var startedNode = Assert.Single(GraphNodes(dir, "CommandStarted"));
            Assert.Equal((run, "background", (int?)null), (startedNode.Command, startedNode.Via, startedNode.ExitCode));
        }
        else
        {
            var via = tool == "shell_run_script" ? "script" : null;
            var record = Assert.Single(logged.SelectMany(e => e.CommandsRun));
            Assert.Equal((run, via, (int?)exit, exit == 0), (record.Command, record.Via, record.ExitCode, record.Succeeded));
            var node = Assert.Single(GraphNodes(dir, "CommandRun"));
            Assert.Equal((run, via, (int?)exit), (node.Command, node.Via, node.ExitCode));
            Assert.Null(logged.Single(e => e.CommandsRun.Count > 0).CommandsStarted);
        }
    }

    // A script's run, and a command's, are one execution unit each: recorded under the branch that ran it, and kept only
    // when the checkpoint saved that branch. Branch B's script runs in a try a stop loses; the joiner cites both.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CommandEvidence_ScriptsAndCommandsInBranches_CountOnlyWhenTheirBranchWasSaved(bool crash, bool compactOnResume)
    {
        var dir = Path.Combine(_tempHome, "branchscripts");
        Directory.CreateDirectory(dir);
        var reportPath = Path.Combine(dir, "test-results.json");
        const string scriptA = "set -e\ntest 1 = 1\necho A_SUITE\n";
        const string scriptB = "set -euo pipefail\ntest 2 = 2 | cat\necho B_SUITE\n";
        var reportJson = JsonSerializer.Serialize(new
        {
            results = new[]
            {
                new { criterion = "part A", status = "PASS", command = scriptA },
                new { criterion = "part B", status = "PASS", command = scriptB },
                new { criterion = "lint", status = "PASS", command = "test 3 = 3" },
            }
        });
        var resumed = false;
        string? correction = null;
        var joins = 0;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_LEAD")) return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "split" });
            var results = req.ToolResults;
            if (req.SystemMentions("AGENT_JOIN"))
            {
                var text = Text(req);
                var at = text.IndexOf("aren't backed by a command this run ran", StringComparison.Ordinal);
                if (at >= 0) { correction ??= text[at..]; return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "replan" }); }
                if (Interlocked.Increment(ref joins) == 1)
                    return ScriptedLlmServer.Turn.Call("write_file", new { path = reportPath, content = reportJson });
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
            }
            if (req.SystemMentions("AGENT_A"))
                return results switch
                {
                    0 => ScriptedLlmServer.Turn.Call("shell_run", new { command = "sleep 1; test 3 = 3" }),
                    1 => ScriptedLlmServer.Turn.Call("shell_run", new { command = "test 3 = 3" }),
                    2 => ScriptedLlmServer.Turn.Call("shell_run_script", new { script = scriptA }),
                    _ => ScriptedLlmServer.Turn.Say("A done."),
                };
            // B's first try runs its script and is still busy when A finishes and the run stops; its re-run only reports.
            if (Volatile.Read(ref resumed) || !crash)
                return !crash && results == 0 ? ScriptedLlmServer.Turn.Call("shell_run_script", new { script = scriptB }) : ScriptedLlmServer.Turn.Say("B done.");
            return results switch
            {
                0 => ScriptedLlmServer.Turn.Call("shell_run_script", new { script = scriptB }),
                _ => ScriptedLlmServer.Turn.Call("shell_run", new { command = "sleep 8" }),
            };
        });
        var (_, crashed) = await CrashThenResumeAsync(llm, dir, $$"""
            team: Split
            artifacts:
              testResults: { path: {{reportPath}} }
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              BranchA:
                tools: [Shell]
                instructions: AGENT_A. Do part A.
              BranchB:
                tools: [Shell]
                instructions: AGENT_B. Do part B.
              Joiner:
                tools: [FileSystem]
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: [BranchA, BranchB]
                    name: split
                    join: Joiner
                Joiner:
                  - to: end
                    name: done
                    requires: [ { testReport: testResults } ]
                  - to: end
                    name: replan
            """,
            crash ? (m => m.AgentName == "BranchA", true) : null,
            compactOnResume: compactOnResume,
            beforeResume: () => Volatile.Write(ref resumed, true));

        Assert.Equal(crash, crashed);
        if (crash)
        {
            Assert.NotNull(correction);
            Assert.Contains("part B:", correction);
            Assert.DoesNotContain("part A:", correction);
            Assert.DoesNotContain("lint:", correction);
        }
        else Assert.Null(correction);

        // Each execution is its own node, under the branch that ran it; the lost try's script left nothing.
        var nodes = GraphNodes(dir, "CommandRun");
        var a = Assert.Single(nodes, n => n.Command == scriptA);
        Assert.Equal(("BranchA", "script", (int?)0, (int?)1), (a.Agent, a.Via, a.ExitCode, a.Branch));
        Assert.Equal(2, nodes.Count(n => n.Command!.Contains("test 3 = 3") && n.Branch == 1 && n.Via is null));
        Assert.Equal(crash ? 0 : 1, nodes.Count(n => n.Command == scriptB));
        if (!crash) Assert.Equal(2, nodes.Single(n => n.Command == scriptB).Branch);
        var logged = ChangeLogEntries(dir).SelectMany(e => e.CommandsRun.Select(c => (c.Command, c.Via, e.Branch))).ToList();
        Assert.Contains((scriptA, "script", (int?)1), logged);
        Assert.Equal(crash ? 0 : 1, logged.Count(c => c.Command == scriptB));
    }

    private const string ReviewTeam = """
        team: Review
        agents:
          Coder:
            instructions: AGENT_CODER. Code.
          Reviewer:
            tools: [Shell]
            instructions: AGENT_REVIEWER. Review.
        flow:
          start: Coder
          steps:
            Coder:
              - to: Reviewer
                name: review
            Reviewer:
              - to: end
                name: approve
                requires: [reviewJudgement]
              - to: end
                name: revise
        """;

    private static string Review(string verdict) =>
        $$"""{"review":[{"criterion":"flag parses","verdict":"{{verdict}}","evidence":"ran the check"}]}""";

    // An approving handoff with the review in the reply text, or only in handoff's `report`.
    private static ScriptedLlmServer.Turn Approve(string where, string review) => where == "report"
        ? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "approve", report = review })
        : new ScriptedLlmServer.Turn($"Reviewed.\n```json\n{review}\n```", [("handoff", JsonSerializer.Serialize(new { route_keyword = "approve" }))]);

    // The Coder hands to the Reviewer, whose replies come from `review`; every Reviewer request's text is kept.
    private static ScriptedLlmServer ReviewLlm(List<string> reviewer, Func<ScriptedLlmServer.Request, ScriptedLlmServer.Turn> review) =>
        new(req =>
        {
            if (req.SystemMentions("AGENT_CODER"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "review", goal = "Review the flag." });
            lock (reviewer) reviewer.Add(Text(req));
            return review(req);
        });

    // A batch's merge result is saved as a message of its own, after every branch reply. A crash before it is saved
    // runs the merge again and nothing else; once it is saved, a resume replays it as it was. Before: the last branch's
    // reply waited for the merge, so a stop during a Ranked merge ran that branch again too.
    [Theory]
    [InlineData("Union", "none", false)]
    [InlineData("Union", "beforeMergeSaved", false)]
    [InlineData("Union", "afterMergeSaved", false)]
    [InlineData("Union", "afterMergeSaved", true)]
    [InlineData("Ranked", "none", false)]
    [InlineData("Ranked", "duringMerge", false)]
    [InlineData("Ranked", "beforeMergeSaved", false)]
    [InlineData("Ranked", "afterMergeSaved", false)]
    [InlineData("Ranked", "afterMergeSaved", true)]
    [InlineData("SemanticDiff", "duringMerge", true)]
    [InlineData("SemanticDiff", "afterMergeSaved", false)]
    public async Task ParallelMerge_CrashAroundTheMerge_RunsEachBranchOnce_AndReplaysTheSavedMerge(string strategy, string crash, bool compactOnResume)
    {
        var joins = new List<string>();
        var judgeRequests = new List<string>();
        Action? crashNow = null;
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_LEAD"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "split", goal = "GOAL_4b8a: review the parser." });
            if (req.SystemMentions("AGENT_JOIN"))
            {
                lock (joins) joins.Add(Text(req));
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done", goal = "done" });
            }
            if (req.SystemMentions("AGENT_JUDGE"))
            {
                int call;
                lock (judgeRequests) { judgeRequests.Add(Text(req)); call = judgeRequests.Count; }
                if (crash == "duringMerge" && call == 1) crashNow!();
                // A model's merge differs from one call to the next.
                return ScriptedLlmServer.Turn.Say($"VERDICT_{call}: BranchA is right.");
            }
            return ScriptedLlmServer.Turn.Say(req.SystemMentions("AGENT_A") ? "RESULT_FROM_A" : "RESULT_FROM_B");
        });
        var merge = strategy == "Union" ? "" : $"merge: {{ strategy: {strategy}, agent: Judge }}";
        var dir = Path.Combine(_tempHome, "merge");
        var (checkpoint, crashed) = await CrashThenResumeAsync(llm, dir, $"""
            team: Split
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              BranchA:
                instructions: AGENT_A. Do part A.
              BranchB:
                instructions: AGENT_B. Do part B.
              Judge:
                instructions: AGENT_JUDGE. Pick the best.
              Joiner:
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: [BranchA, BranchB]
                    name: split
                    join: Joiner
                    {merge}
                Joiner:
                  - to: end
                    name: done
            """,
            crash switch
            {
                "beforeMergeSaved" => (m => m.Parallel is { History: not null }, false),
                "afterMergeSaved" => (m => m.Parallel is { History: not null }, true),
                _ => null,
            },
            crashed => crashNow = crashed,
            compactOnResume);

        Assert.Equal(crash != "none", crashed);
        Assert.Single(llm.Requests, r => r.SystemMentions("AGENT_A"));
        Assert.Single(llm.Requests, r => r.SystemMentions("AGENT_B"));
        var expectedJudgeCalls = strategy == "Union" ? 0 : crash is "duringMerge" or "beforeMergeSaved" ? 2 : 1;
        Assert.Equal(expectedJudgeCalls, judgeRequests.Count);
        Assert.All(judgeRequests, j =>
        {
            Assert.Equal(1, Occurrences(j, "--- BranchA ---\nRESULT_FROM_A"));
            Assert.Equal(1, Occurrences(j, "--- BranchB ---\nRESULT_FROM_B"));
        });

        var join = Assert.Single(joins);
        if (strategy == "Union")
        {
            Assert.Equal(1, Occurrences(join, "--- BranchA ---\nRESULT_FROM_A"));
            Assert.Equal(1, Occurrences(join, "--- BranchB ---\nRESULT_FROM_B"));
        }
        else
        {
            // The join gets the merge that was saved, once: the last one the judge gave.
            Assert.Equal(1, Occurrences(join, $"VERDICT_{expectedJudgeCalls}: BranchA is right."));
            Assert.Equal(1, Occurrences(join, "VERDICT_"));
        }
        var merged = Assert.Single(checkpoint.Messages, m => m.Parallel is { History: not null });
        Assert.StartsWith("[fuseraft: Lead → parallel(BranchA, BranchB)", merged.Parallel!.History![0]);
        Assert.All(merged.Parallel.History.Skip(1), text => Assert.Equal(1, Occurrences(join, text)));
        if (!compactOnResume)
        {
            Assert.Single(checkpoint.Messages, m => m.Batch is not null);
            Assert.Single(checkpoint.Messages, m => m.AgentName == "BranchA");
            Assert.Single(checkpoint.Messages, m => m.AgentName == "BranchB");
            Assert.Equal(AgentNames.Orchestrator, merged.AgentName);
        }
    }

    // A crash after the batch is selected but before its snapshot is saved: no branch has started (each waits for the
    // snapshot to be on disk), so the resume selects the batch again from the source's handoff, with the list as it is
    // then, and an approval the edge needs is asked again. The batch then runs once, with the goal the Lead handed off.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FanOut_CrashBeforeTheSnapshotIsSaved_SelectsAgain_AndNoBranchHasRun(bool approve)
    {
        var dir = Path.Combine(_tempHome, "select");
        Directory.CreateDirectory(dir);
        var plan = Path.Combine(dir, "plan.json");
        File.WriteAllText(plan, """{ "items": ["alpha", "beta"] }""");
        var joins = new List<string>();
        var mapped = new List<string>();
        var savedBeforeBranches = new List<bool>();
        var approvals = 0;
        _approval.Setup(a => a.PromptRouteApprovalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                 .ReturnsAsync(() => { approvals++; return true; });
        await using var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_LEAD"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "split", goal = "GOAL_e21c: map the docs." });
            if (req.SystemMentions("AGENT_JOIN"))
            {
                lock (joins) joins.Add(Text(req));
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done", goal = "done" });
            }
            var item = System.Text.RegularExpressions.Regex.Match(Text(req), @"Work on item \d of \d from plan\.items:\n(\w+)").Groups[1].Value;
            lock (mapped) mapped.Add(item);
            // What a branch sees on disk when it starts: its batch's snapshot is already there.
            var saved = new fuseraft.Infrastructure.Memory.JsonSessionStore(
                NullLogger<fuseraft.Infrastructure.Memory.JsonSessionStore>.Instance, Path.Combine(dir, "sessions"))
                .LoadAsync("0e5ca1ab").GetAwaiter().GetResult();
            lock (savedBeforeBranches) savedBeforeBranches.Add(saved!.Messages.Any(m => m.Batch?.Branches.Any(b => b.Item == item) == true));
            return ScriptedLlmServer.Turn.Say("MAPPED " + item);
        });
        var (checkpoint, crashed) = await CrashThenResumeAsync(llm, dir, $$"""
            team: Fan
            artifacts:
              plan: { path: {{plan}}, shape: { items: [string] } }
            agents:
              Lead:
                instructions: AGENT_LEAD. Split the work.
              Mapper:
                instructions: AGENT_MAP. Map one item.
              Joiner:
                instructions: AGENT_JOIN. Combine.
            flow:
              start: Lead
              steps:
                Lead:
                  - to: Mapper
                    name: split
                    each: plan.items
                    join: Joiner
                    approve: {{(approve ? "true" : "false")}}
                Joiner:
                  - to: end
                    name: done
            """,
            (m => m.Batch is not null, false),
            onCrash: _ => File.WriteAllText(plan, """{ "items": ["gamma", "delta"] }"""));

        Assert.True(crashed);
        Assert.Equal(["delta", "gamma"], mapped.Order());
        Assert.All(savedBeforeBranches, Assert.True);
        Assert.Equal(approve ? 2 : 0, approvals);
        Assert.All(llm.Requests.Where(r => r.SystemMentions("AGENT_MAP")), r => Assert.Equal(1, Occurrences(Text(r), "GOAL_e21c")));
        var join = Assert.Single(joins);
        Assert.Equal(1, Occurrences(join, "--- Mapper (item 1 of 2) ---\nMAPPED gamma"));
        Assert.Equal(1, Occurrences(join, "--- Mapper (item 2 of 2) ---\nMAPPED delta"));
        Assert.DoesNotContain("alpha", join);
        var snapshot = Assert.Single(checkpoint.Messages, m => m.Batch is not null);
        Assert.Equal(["gamma", "delta"], snapshot.Batch!.Branches.Select(b => b.Item));
    }

    // Runs the team with a store that dies at the first save of a message `crashAt` picks (before writing it, or just
    // after) and saves nothing more, as a killed process would; `onCrash` is also handed a way to crash at any moment.
    // Then resumes the session from disk in a new orchestrator and store. Returns the final checkpoint and whether the
    // first run crashed.
    private async Task<(SessionCheckpoint, bool Crashed)> CrashThenResumeAsync(ScriptedLlmServer llm, string dir, string yaml,
        (Func<AgentMessage, bool> At, bool AfterSaving)? crashAt, Action<Action>? onCrash = null, bool compactOnResume = false,
        bool hitl = false, Action? beforeResume = null)
    {
        var (orchestrator, store, checkpoint) = await StartTeamAsync(llm, dir, yaml);
        using var cts = new CancellationTokenSource();
        var dying = new CrashingStore(store, crashAt, cts);
        onCrash?.Invoke(dying.Crash);
        SessionResult? result;
        try { result = await Runner(orchestrator, dying).RunAsync(checkpoint.Task, checkpoint, hitlMode: hitl, showTools: false, cts.Token); }
        catch (OperationCanceledException) when (dying.Crashed) { result = null; }
        if (dying.Crashed)
        {
            Assert.True(result is null or { ErrorMessage: "Cancelled." }, result?.ErrorMessage);
            beforeResume?.Invoke();
            store = new fuseraft.Infrastructure.Memory.JsonSessionStore(
                NullLogger<fuseraft.Infrastructure.Memory.JsonSessionStore>.Instance, Path.Combine(dir, "sessions"));
            checkpoint = (await store.LoadAsync("0e5ca1ab"))!;
            orchestrator = BuildOrchestrator(llm, Path.Combine(dir, "team.yaml"), dir);
            fuseraft.Cli.Commands.RunCommand.ApplyResumeState(orchestrator, checkpoint);
            var runner = compactOnResume
                ? new SessionRunner(
                    orchestrator,
                    new ConversationCompactor(new NoOpChatClient(), new CompactionConfig { Mode = "window", TokenBudget = 1 },
                        NullLogger<ConversationCompactor>.Instance),
                    store, _approval.Object, eventEmitter: null, telemetry: null,
                    modelIdByAgent: new Dictionary<string, string>(), quiet: true,
                    contextBudget: new fuseraft.Core.Models.Context.ContextBudgetConfig { MaxSingleTurnInputTokens = 1 })
                : Runner(orchestrator, store);
            result = await runner.RunAsync(checkpoint.Task, checkpoint, hitlMode: false, showTools: false, CancellationToken.None);
        }
        Assert.True(result!.Succeeded, result.ErrorMessage);
        return ((await store.LoadAsync("0e5ca1ab"))!, dying.Crashed);
    }

    // A store whose process dies: from the crash on, nothing more reaches the disk and the run is stopped.
    private sealed class CrashingStore(ISessionStore inner, (Func<AgentMessage, bool> At, bool AfterSaving)? crashAt, CancellationTokenSource stop)
        : ISessionStore
    {
        public bool Crashed { get; private set; }

        public void Crash()
        {
            Crashed = true;
            stop.Cancel();
        }

        public async Task SaveAsync(SessionCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            if (Crashed) throw new OperationCanceledException();
            if (crashAt is { } at && checkpoint.Messages.Count > 0 && at.At(checkpoint.Messages[^1]))
            {
                if (at.AfterSaving) await inner.SaveAsync(checkpoint, cancellationToken);
                Crash();
                throw new OperationCanceledException();
            }
            await inner.SaveAsync(checkpoint, cancellationToken);
        }

        public Task<SessionCheckpoint?> LoadAsync(string sessionId, CancellationToken cancellationToken = default) =>
            inner.LoadAsync(sessionId, cancellationToken);

        public Task DeleteAsync(string sessionId, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(sessionId, cancellationToken);

        public Task<IReadOnlyList<SessionCheckpoint>> ListAsync(CancellationToken cancellationToken = default) =>
            inner.ListAsync(cancellationToken);

        public Task<IReadOnlyList<SessionIndexEntry>> ListIndexAsync(CancellationToken cancellationToken = default) =>
            inner.ListIndexAsync(cancellationToken);
    }

    // Runs the team with `cts`; if the run was cancelled, resumes the saved session in a new orchestrator. Returns the
    // final checkpoint after asserting the run succeeded.
    private async Task<SessionCheckpoint> RunThenResumeAsync(ScriptedLlmServer llm, string dir, CancellationTokenSource cts, string yaml,
        Func<AgentOrchestrator, ISessionStore, SessionRunner>? resumeRunner = null)
    {
        var (orchestrator, store, checkpoint) = await StartTeamAsync(llm, dir, yaml);
        var result = await Runner(orchestrator, store).RunAsync(checkpoint.Task, checkpoint, hitlMode: false, showTools: false, cts.Token);
        if (cts.IsCancellationRequested)
        {
            Assert.Equal("Cancelled.", result.ErrorMessage);
            checkpoint = (await store.LoadAsync("0e5ca1ab"))!;
            orchestrator = BuildOrchestrator(llm, Path.Combine(dir, "team.yaml"), dir);
            fuseraft.Cli.Commands.RunCommand.ApplyResumeState(orchestrator, checkpoint);
            result = await (resumeRunner?.Invoke(orchestrator, store) ?? Runner(orchestrator, store))
                .RunAsync(checkpoint.Task, checkpoint, hitlMode: false, showTools: false, CancellationToken.None);
        }
        Assert.True(result.Succeeded, result.ErrorMessage);
        return (await store.LoadAsync("0e5ca1ab"))!;
    }

    // Branch replies come from `branch` (null for the Lead and the join); the Lead hands off to the batch and the
    // join agent hands off to end. Every join request's text is kept.
    private static (ScriptedLlmServer, List<string>) ParallelLlm(
        Func<ScriptedLlmServer.Request, string?> branch, Func<ScriptedLlmServer.Turn?>? joinReply = null)
    {
        var joins = new List<string>();
        var llm = new ScriptedLlmServer(req =>
        {
            if (req.SystemMentions("AGENT_LEAD"))
                return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "split", goal = "Do your part." });
            if (req.SystemMentions("AGENT_JOIN"))
            {
                lock (joins) joins.Add(Text(req));
                return joinReply?.Invoke() ?? ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done", goal = "done" });
            }
            return ScriptedLlmServer.Turn.Say(branch(req)!);
        });
        return (llm, joins);
    }

    // Runs the team, stopping once just after a branch's reply: `redirect` is a person's redirect (a restart in this
    // process), `cancel` a Ctrl-C followed by a resume in a new one. A stop the runner holds until the batch is
    // whole still counts: what matters is that one happens between the branches and the join.
    private async Task<(SessionResult, SessionCheckpoint)> RunWithStopAsync(ScriptedLlmServer llm, string stop, string yaml, string? dir = null)
    {
        dir ??= Path.Combine(_tempHome, "parallel");
        var (orchestrator, store, checkpoint) = await StartTeamAsync(llm, dir, yaml);
        var teamPath = Path.Combine(dir, "team.yaml");
        using var cts = new CancellationTokenSource();
        string? last = null;
        var redirected = false;
        bool AfterBranch() => last is not null and not "Lead" and not "Joiner";
        _approval.Setup(a => a.PromptContinueAsync())
                 .ReturnsAsync(() => stop == "redirect" && AfterBranch() && !redirected && (redirected = true) ? "Carry on." : null);

        var result = await Runner(orchestrator, store, (m, _) =>
            {
                last = m.AgentName;
                if (stop == "cancel" && AfterBranch()) cts.Cancel();
            })
            .RunAsync(checkpoint.Task, checkpoint, hitlMode: stop == "redirect", showTools: false, cts.Token);

        if (stop == "redirect") Assert.True(redirected);
        if (stop == "cancel")
        {
            Assert.Equal("Cancelled.", result.ErrorMessage);
            checkpoint = (await store.LoadAsync("0e5ca1ab"))!;
            orchestrator = BuildOrchestrator(llm, teamPath, dir);
            fuseraft.Cli.Commands.RunCommand.ApplyResumeState(orchestrator, checkpoint);
            result = await Runner(orchestrator, store).RunAsync(checkpoint.Task, checkpoint, hitlMode: false, showTools: false, CancellationToken.None);
        }
        return (result, (await store.LoadAsync("0e5ca1ab"))!);
    }

    // A request's messages as plain text.
    private static string Text(ScriptedLlmServer.Request req) => string.Join("\n", req.Messages.Select(m => m?["content"] switch
    {
        System.Text.Json.Nodes.JsonValue v => v.GetValue<string>(),
        System.Text.Json.Nodes.JsonArray parts => string.Join("\n", parts.Select(p => p?["text"]?.GetValue<string>())),
        _ => "",
    }));

    private static int Occurrences(string text, string part) =>
        (text.Length - text.Replace(part, "", StringComparison.Ordinal).Length) / part.Length;

    private async Task<(AgentOrchestrator, ISessionStore, SessionCheckpoint)> StartTeamAsync(ScriptedLlmServer llm, string dir, string teamYaml)
    {
        Directory.CreateDirectory(dir);
        var teamPath = Path.Combine(dir, "team.yaml");
        File.WriteAllText(teamPath, teamYaml);
        var store = new fuseraft.Infrastructure.Memory.JsonSessionStore(
            NullLogger<fuseraft.Infrastructure.Memory.JsonSessionStore>.Instance, Path.Combine(dir, "sessions"));
        var checkpoint = new SessionCheckpoint { SessionId = "0e5ca1ab", Task = "Add a flag.", ConfigPath = teamPath };
        await store.SaveAsync(checkpoint);
        return (BuildOrchestrator(llm, teamPath, dir), store, checkpoint);
    }

    private SessionRunner Runner(IOrchestrator orchestrator, ISessionStore store, Action<AgentMessage, TimeSpan>? onMessage = null) => new(
        orchestrator, compactor: null, store, _approval.Object, eventEmitter: null, telemetry: null,
        modelIdByAgent: new Dictionary<string, string>(), quiet: true, onMessage: onMessage);

    private readonly List<IDisposable> _disposables = [];

    private AgentOrchestrator BuildOrchestrator(ScriptedLlmServer llm, string teamPath, string dir)
    {
        var config = fuseraft.Cli.Team.TeamConfigLoader.LoadAndCompile(teamPath);
        var model = new ModelConfig { ModelId = "scripted", Provider = "openai", Endpoint = llm.Endpoint, ApiKey = "test-key" };
        var logPath = Path.Combine(dir, "changes.json");
        // Gates read the log the tracker writes, as OrchestratorBuilder keeps them in a real run.
        config = config with
        {
            Agents = [.. config.Agents.Select(a => a with { Model = model })],
            Validation = (config.Validation ?? new()) with { ChangeLogPath = logPath, WorkRoot = dir },
        };
        // As OrchestratorBuilder wires a team run: the tracker feeds the evidence graph, which gates read first.
        var graph = new fuseraft.Orchestration.Tracking.EvidenceStore(Path.Combine(dir, "evidence.json"));
        // Its own ledger, as a run's process has: files a tool changed without naming them count as written.
        var ledger = new fuseraft.Infrastructure.Context.FileLedger();
        var tracker = new fuseraft.Orchestration.Tracking.ChangeTracker(logPath, evidenceStore: graph, ledger: ledger)
        {
            WorkRoot = dir,
            DeclaredDependencies = session => fuseraft.Orchestration.Validation.VerificationScope.Declared(config.Contracts, config.Validation, session),
        };
        // RunCommand stamps the session before every run, a resume included.
        tracker.SetSessionIdAsync("0e5ca1ab").GetAwaiter().GetResult();
        var chat = new fuseraft.Infrastructure.Chat.ChatClientFactory();
        _disposables.Add(chat);
        var assembler = new ContextAssembler(changeLogPath: logPath);
        return new AgentOrchestrator(
            config,
            new fuseraft.Infrastructure.Agents.AgentFactory(chat,
                new fuseraft.Infrastructure.Plugins.PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults()
                    .Configure(config.Security ?? new SecurityConfig(), fileLedger: ledger)
                    .Register("SessionContext", () => new fuseraft.Infrastructure.Plugins.SessionContextPlugin(Path.Combine(dir, "context_summary.md"))),
                config.Security, changeTracker: tracker, fileLedger: ledger),
            new fuseraft.Orchestration.Strategies.StrategyFactory(evidenceStore: graph, humanApprovalService: _approval.Object),
            NullLogger<AgentOrchestrator>.Instance,
            changeTracker: tracker,
            contextAssembler: assembler,
            contextPipeline: new ContextAssemblyPipeline(contextAssembler: assembler));
    }
}
