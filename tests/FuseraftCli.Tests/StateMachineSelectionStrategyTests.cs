using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using fuseraft.Core.Exceptions;
using fuseraft.Core.Interfaces;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration.Contracts;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Orchestration;
using fuseraft.Orchestration.Strategies;

namespace FuseraftCli.Tests;

/// <summary>
/// Regression coverage for <see cref="StateMachineSelectionStrategy"/>'s threshold-based
/// escalation. It used to only check <c>FailureAction.Abort</c>
/// (<c>if (typeConfig.Action == FailureAction.Abort &amp;&amp; newCount >= typeConfig.Threshold)</c>),
/// silently making <c>Threshold</c> dead for every failure type that defaults to
/// <c>Reinstruct</c> (<c>MissingEvidence</c>, <c>InvalidTransition</c>, <c>ConflictingEvidence</c>
/// all default to <c>Reinstruct</c> with a non-zero <c>Threshold</c>). Now it checks the
/// threshold regardless of action.
/// </summary>
public sealed class StateMachineSelectionStrategyTests
{
    private static StateMachineSelectionStrategy NewStrategy(FailureHandlingConfig? failureHandling = null)
    {
        var machine = new StateMachineConfig
        {
            Initial = "Implementation",
            States = new Dictionary<string, StateConfig>
            {
                ["Implementation"] = new StateConfig
                {
                    Agent = "Developer",
                    Transitions =
                    [
                        new TransitionConfig { To = "Testing", Signal = "HANDOFF TO TESTER", Contract = "ImplementationComplete" },
                    ],
                },
                ["Testing"] = new StateConfig { Agent = "Tester" },
            },
        };

        return new StateMachineSelectionStrategy(machine, failureHandling: failureHandling);
    }

    private static (StateConfig State, TransitionConfig Transition) ImplementationToTesting()
    {
        var state = new StateConfig
        {
            Agent = "Developer",
            Transitions = [new TransitionConfig { To = "Testing", Signal = "HANDOFF TO TESTER", Contract = "ImplementationComplete" }],
        };
        return (state, state.Transitions[0]);
    }

    // A BLOCKED stands until a person answers it. A verifier's finding written after it is a correction, not an answer.
    [Theory]
    [InlineData(null, true)]
    [InlineData("VERIFICATION FINDING [Verifier]: the key is in the vault.", true)]
    [InlineData("Use the sandbox key.", false)]
    public async Task Blocked_StopsTheRun_UntilAPersonAnswers(string? after, bool stops)
    {
        var strategy = NewStrategy();
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Ship it."),
            new(ChatRole.Assistant, "BLOCKED\nThere is no API key.") { AuthorName = "Developer" },
        ];
        if (after is not null) history.Add(new(ChatRole.User, after));

        var select = strategy.SelectAsync([Agent("Developer"), Agent("Tester")], history);

        if (stops) await Assert.ThrowsAsync<AgentBlockedException>(() => select);
        else Assert.Equal("Developer", (await select)?.Name);
    }

    [Fact]
    public async Task ReinstructAction_EscalatesOnceThresholdReached_NotOnlyForAbort()
    {
        // InvalidTransition defaults to Reinstruct with Threshold=3. Force Threshold=1 so a
        // single failure must escalate — proving Reinstruct is no longer silently exempt.
        var strategy = NewStrategy(new FailureHandlingConfig
        {
            InvalidTransition = new FailureTypeConfig { Action = FailureAction.Reinstruct, Threshold = 1 },
        });
        var (state, transition) = ImplementationToTesting();

        // "prerequisite not met" matches no MissingEvidence/ConflictingEvidence marker, so
        // FailureClassifier falls through to InvalidTransition.
        await Assert.ThrowsAsync<ValidatorStuckException>(() =>
            strategy.HandleTransitionFailureAsync(
                state, transition, failingContract: "ImplementationComplete",
                errorMessage: "prerequisite not met", agents: [], history: [],
                authorName: "Developer", cancellationToken: CancellationToken.None));
    }

    [Fact]
    public async Task ReinstructAction_BelowThreshold_DoesNotEscalate()
    {
        // Default InvalidTransition.Threshold is 3 — a single failure must not throw.
        var strategy = NewStrategy();
        var (state, transition) = ImplementationToTesting();
        strategy.SetHistory(new List<ChatMessage>());

        var recovery = await strategy.HandleTransitionFailureAsync(
            state, transition, failingContract: "ImplementationComplete",
            errorMessage: "prerequisite not met", agents: [], history: [],
            authorName: "Developer", cancellationToken: CancellationToken.None);

        Assert.Null(recovery); // re-invoke current agent, not escalate
    }

    [Fact]
    public async Task EscalateToHumanAction_ThrowsImmediately_RegardlessOfThreshold()
    {
        var strategy = NewStrategy(new FailureHandlingConfig
        {
            InvalidTransition = new FailureTypeConfig { Action = FailureAction.EscalateToHuman, Threshold = 10 },
        });
        var (state, transition) = ImplementationToTesting();

        await Assert.ThrowsAsync<ValidatorStuckException>(() =>
            strategy.HandleTransitionFailureAsync(
                state, transition, failingContract: "ImplementationComplete",
                errorMessage: "prerequisite not met", agents: [], history: [],
                authorName: "Developer", cancellationToken: CancellationToken.None));
    }

    // ── Approve and parallel gates ───────────────────────────────────────────

    private sealed class NoopChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class Operator(bool approve) : IHumanApprovalService
    {
        public List<(string Route, string From, string To)> Asked { get; } = [];
        public Task<bool> PromptRouteApprovalAsync(string keyword, string sourceAgent, string targetAgent)
        {
            Asked.Add((keyword, sourceAgent, targetAgent));
            return Task.FromResult(approve);
        }
        public Task<string?> PromptContinueAsync() => Task.FromResult<string?>(null);
        public Task<string?> PromptRedirectAsync(string agentName) => Task.FromResult<string?>(null);
        public Task<string?> PromptValidatorStuckAsync(string agentName, string validatorName, int consecutiveFailures, string lastError) => Task.FromResult<string?>(null);
        public Task<string?> PromptBlockerResolutionAsync(string agentName, string blockerMessage) => Task.FromResult<string?>(null);
        public Task<string?> PromptPostSessionAsync() => Task.FromResult<string?>(null);
        public Task<bool> PromptShellCommandAsync(string command) => Task.FromResult(true);
        public Task<bool> PromptToolActionAsync(string plugin, string action, string detail) => Task.FromResult(true);
        public Task<bool> PromptFileWriteAsync(string action, string path, string oldContent, string newContent) => Task.FromResult(true);
    }

    private static AIAgent Agent(string name) => new ChatClientAgent(new NoopChatClient(), instructions: "x", name: name);

    private static ChatMessage Handoff(string from, string route) =>
        new(ChatRole.Assistant, [new FunctionCallContent($"c-{Guid.NewGuid():N}", HandoffPlugin.FunctionName,
            new Dictionary<string, object?> { [HandoffPlugin.ArgumentName] = route })]) { AuthorName = from };

    private static StateMachineSelectionStrategy Machine(TransitionConfig transition, IHumanApprovalService? op, IEnumerable<ContractConfig>? contracts = null)
    {
        var states = new Dictionary<string, StateConfig>
        {
            ["Lead"] = new StateConfig { Agent = "Lead", Transitions = [transition] },
            ["end"]  = new StateConfig { Agent = string.Empty, Terminal = true },
        };
        foreach (var name in new[] { "A", "B", "Join" })
            states[name] = new StateConfig { Agent = name, Transitions = [new TransitionConfig { To = "end", Signal = "end" }] };
        var engine = contracts is null ? null : new ContractEngine(contracts);
        return new StateMachineSelectionStrategy(new StateMachineConfig { Initial = "Lead", States = states },
            contractEngine: engine, humanApprovalService: op);
    }

    private static readonly IReadOnlyList<AIAgent> Pool = [Agent("Lead"), Agent("A"), Agent("B"), Agent("Join")];

    [Fact]
    public async Task Approve_Approved_TakesTheEdge()
    {
        var op = new Operator(approve: true);
        var sm = Machine(new TransitionConfig { To = "end", Signal = "end", RequireHumanApproval = true }, op);
        var history = new List<ChatMessage> { Handoff("Lead", "end") };
        sm.SetHistory(history);

        Assert.Null(await sm.SelectAsync(Pool, history));
        Assert.Equal([("end", "Lead", "end")], op.Asked);
    }

    [Fact]
    public async Task Approve_Refused_SendsWorkBack_AndDoesNotAskAgainForTheSameHandoff()
    {
        var op = new Operator(approve: false);
        var sm = Machine(new TransitionConfig { To = "end", Signal = "end", RequireHumanApproval = true }, op);
        var history = new List<ChatMessage> { Handoff("Lead", "end") };
        sm.SetHistory(history);

        Assert.Equal("Lead", (await sm.SelectAsync(Pool, history))!.Name);
        Assert.Contains(history, m => m.Text.Contains("didn't approve the handoff to end"));
        Assert.Contains(history, m => m.Text == "[fuseraft:blocked Lead→end]");

        history.Add(new ChatMessage(ChatRole.Assistant, "Still working.") { AuthorName = "Lead" });
        Assert.Equal("Lead", (await sm.SelectAsync(Pool, history))!.Name);
        Assert.Single(op.Asked);
    }

    [Fact]
    public async Task RouteToEnd_RecordsWhoFinishedTheRun()
    {
        var sm = Machine(new TransitionConfig { To = "end", Signal = "end" }, op: null);
        var history = new List<ChatMessage> { Handoff("Lead", "end") };
        sm.SetHistory(history);
        Assert.Null(sm.FinishedBy);

        Assert.Null(await sm.SelectAsync(Pool, history));
        Assert.Equal("Lead", sm.FinishedBy);
    }

    [Fact]
    public async Task Approve_NotRequested_NeverAsks()
    {
        var op = new Operator(approve: false);
        var sm = Machine(new TransitionConfig { To = "end", Signal = "end" }, op);
        var history = new List<ChatMessage> { Handoff("Lead", "end") };
        sm.SetHistory(history);

        Assert.Null(await sm.SelectAsync(Pool, history));
        Assert.Empty(op.Asked);
    }

    private static TransitionConfig ParallelEdge(bool approve = false, string? contract = null) => new()
    {
        To = "Join", Targets = ["A", "B"], Parallel = true, Signal = "A+B", Contract = contract, RequireHumanApproval = approve,
    };

    private static ContractConfig FileContract(string path) =>
        new() { Name = "ready", Requires = [new ContractPredicate { Type = "FileExists", Path = path }] };

    [Fact]
    public async Task Parallel_GateFails_DoesNotFanOut()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json");
        var sm = Machine(ParallelEdge(contract: "ready"), null, [FileContract(missing)]);
        var history = new List<ChatMessage> { Handoff("Lead", "A+B") };
        sm.SetHistory(history);

        Assert.Null(await sm.TrySelectParallelAsync(Pool, history));
        Assert.Equal("Lead", (await sm.SelectAsync(Pool, history))!.Name);
        Assert.Contains(history, m => m.Text == "[fuseraft:blocked Lead→Join]");
    }

    // In evals, a Reviewer whose approval failed a gate judged the work not ready and routed back to the
    // Developer 32 times; every attempt was refused until the run hit maxTurns.
    [Fact]
    public async Task BackEdgeAfterAGateFailure_IsRefusedOnce_ThenTaken()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"review-{Guid.NewGuid():N}.json");
        var states = new Dictionary<string, StateConfig>
        {
            ["Dev"] = new StateConfig { Agent = "Dev", Transitions = [new TransitionConfig { To = "Rev", Signal = "Rev" }] },
            ["Rev"] = new StateConfig { Agent = "Rev", Transitions =
            [
                new TransitionConfig { To = "end", Signal = "end", Contract = "ready" },
                new TransitionConfig { To = "Dev", Signal = "Dev" },
                new TransitionConfig { To = "Plan", Signal = "Plan" },
            ] },
            ["Plan"] = new StateConfig { Agent = "Plan", Transitions = [new TransitionConfig { To = "Dev", Signal = "Dev" }] },
            ["end"] = new StateConfig { Agent = string.Empty, Terminal = true },
        };
        var sm = new StateMachineSelectionStrategy(new StateMachineConfig { Initial = "Plan", States = states },
            contractEngine: new ContractEngine([FileContract(missing)]));
        IReadOnlyList<AIAgent> pool = [Agent("Plan"), Agent("Dev"), Agent("Rev")];
        var history = new List<ChatMessage> { Handoff("Plan", "Dev") };
        sm.SetHistory(history);

        Assert.Equal("Dev", (await sm.SelectAsync(pool, history))!.Name);
        history.Add(Handoff("Dev", "Rev"));
        Assert.Equal("Rev", (await sm.SelectAsync(pool, history))!.Name);
        history.Add(Handoff("Rev", "end"));
        Assert.Equal("Rev", (await sm.SelectAsync(pool, history))!.Name);

        history.Add(Handoff("Rev", "Dev"));
        Assert.Equal("Rev", (await sm.SelectAsync(pool, history))!.Name);
        Assert.Contains(history, m => m.Text?.StartsWith("REPLAN BLOCKED") == true && m.Text.Contains("route to 'Dev' again"));

        // Trying another back-edge in between must not reset the first one's refusal.
        history.Add(Handoff("Rev", "Plan"));
        Assert.Equal("Rev", (await sm.SelectAsync(pool, history))!.Name);

        history.Add(Handoff("Rev", "Dev"));
        Assert.Equal("Dev", (await sm.SelectAsync(pool, history))!.Name);
    }

    [Fact]
    public async Task GateFailureFixed_TellsTheNextAgentItIsResolved()
    {
        var file = Path.Combine(Path.GetTempPath(), $"brief-{Guid.NewGuid():N}.json");
        try
        {
            var sm = Machine(new TransitionConfig { To = "A", Signal = "A", Contract = "ready" }, null, [FileContract(file)]);
            var history = new List<ChatMessage> { Handoff("Lead", "A") };
            sm.SetHistory(history);
            Assert.Equal("Lead", (await sm.SelectAsync(Pool, history))!.Name);

            await File.WriteAllTextAsync(file, "{}");
            history.Add(Handoff("Lead", "A"));
            Assert.Equal("A", (await sm.SelectAsync(Pool, history))!.Name);

            Assert.Contains("not yours to act on", history[^1].Text);
            Assert.Equal("[fuseraft: Lead → A]", history[^2].Text);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task EachCheckedHandoff_IsReported_BlockedThenPassed()
    {
        var file = Path.Combine(Path.GetTempPath(), $"brief-{Guid.NewGuid():N}.json");
        try
        {
            var sm = Machine(new TransitionConfig { To = "A", Signal = "A", Contract = "ready" }, null, [FileContract(file)]);
            var routes = new List<fuseraft.Core.Models.Orchestration.RouteNotice>();
            sm.Routed += routes.Add;
            var history = new List<ChatMessage> { Handoff("Lead", "A") };
            sm.SetHistory(history);
            await sm.SelectAsync(Pool, history);

            await File.WriteAllTextAsync(file, "{}");
            history.Add(Handoff("Lead", "A"));
            await sm.SelectAsync(Pool, history);

            Assert.Equal(2, routes.Count);
            Assert.Equal(("Lead", "A", "ready", 1, false), (routes[0].From, routes[0].To, routes[0].FailedGate, routes[0].Attempt, routes[0].Passed));
            Assert.False(string.IsNullOrEmpty(routes[0].Error));
            Assert.True(routes[1].Passed);
            Assert.Equal(["ready"], routes[1].Gates);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task GatePassesFirstTime_AddsNoResolvedNote()
    {
        var file = Path.GetTempFileName();
        try
        {
            var sm = Machine(new TransitionConfig { To = "A", Signal = "A", Contract = "ready" }, null, [FileContract(file)]);
            var history = new List<ChatMessage> { Handoff("Lead", "A") };
            sm.SetHistory(history);
            Assert.Equal("A", (await sm.SelectAsync(Pool, history))!.Name);
            Assert.DoesNotContain(history, m => m.Text?.Contains("[fuseraft: resolved]") == true);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Parallel_GatePasses_FansOut()
    {
        var file = Path.GetTempFileName();
        try
        {
            var sm = Machine(ParallelEdge(contract: "ready"), null, [FileContract(file)]);
            var history = new List<ChatMessage> { Handoff("Lead", "A+B") };
            sm.SetHistory(history);

            var batch = await sm.TrySelectParallelAsync(Pool, history);
            Assert.Equal(["A", "B"], batch!.Branches.Select(b => b.Agent.Name));
        }
        finally { File.Delete(file); }
    }

    private static TransitionConfig FanOutEdge(string path, string? field) => new()
    {
        To = "Join", Targets = ["A"], Parallel = true, Signal = "A",
        Each = new FanOutConfig { Path = path, Field = field, Source = "plan.items", MaxConcurrency = 2 },
    };

    [Fact]
    public async Task FanOut_RunsTheTargetOncePerItem()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, """{"work": {"items": ["a.md", {"path": "b.md"}, 3]}}""");
            var sm = Machine(FanOutEdge(file, "work.items"), null);
            var history = new List<ChatMessage> { Handoff("Lead", "A") };
            sm.SetHistory(history);

            var batch = await sm.TrySelectParallelAsync(Pool, history);

            Assert.Equal(["a.md", """{"path": "b.md"}""", "3"], batch!.Branches.Select(b => b.Item));
            Assert.All(batch.Branches, b => Assert.Equal("A", b.Agent.Name));
            Assert.Equal((2, "plan.items", "Join"), (batch.MaxConcurrency, batch.Each, batch.JoinState));
            Assert.Contains(history, m => m.Text == "[fuseraft: Lead → parallel(A × 3) → Join]");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task FanOut_FileThatIsAList_UsesIt()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, """["x", "y"]""");
            var sm = Machine(FanOutEdge(file, null), null);
            var history = new List<ChatMessage> { Handoff("Lead", "A") };
            sm.SetHistory(history);

            Assert.Equal(["x", "y"], (await sm.TrySelectParallelAsync(Pool, history))!.Branches.Select(b => b.Item));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Parallel_Refused_ReinvokesTheStepAgent()
    {
        var op = new Operator(approve: false);
        var sm = Machine(ParallelEdge(approve: true), op);
        var history = new List<ChatMessage> { Handoff("Lead", "A+B") };
        sm.SetHistory(history);

        Assert.Null(await sm.TrySelectParallelAsync(Pool, history));
        Assert.Equal([("A+B", "Lead", "A, B")], op.Asked);
        Assert.Equal("Lead", (await sm.SelectAsync(Pool, history))!.Name);
        Assert.Equal("Lead", sm.CurrentState);
        Assert.Single(op.Asked);
    }

    // ── Corrections reach agents that see only their handoff ─────────────────

    // A handoff agent is shown only the corrections ContextWindowFilter recognises, so every
    // message the strategy injects (other than turn markers) must be one of them.
    private static void AssertEveryInjectionIsACorrection(IEnumerable<ChatMessage> injected)
    {
        var messages = injected.Where(m => m.Role == ChatRole.User && !m.Text.StartsWith("[fuseraft", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(messages);
        Assert.All(messages, m => Assert.True(
            fuseraft.Orchestration.Context.ContextWindowFilter.IsCorrectionMessage(m), $"Not recognised as a correction: {m.Text}"));
    }

    [Fact]
    public async Task GateFailure_FirstAndRepeated_AreRecognisedCorrections()
    {
        var strategy = NewStrategy();
        var history = new List<ChatMessage>();
        strategy.SetHistory(history);
        var (state, transition) = ImplementationToTesting();

        for (var i = 0; i < 2; i++)
            await strategy.HandleTransitionFailureAsync(state, transition, "ImplementationComplete",
                "prerequisite not met", [], history, "Developer", CancellationToken.None);

        AssertEveryInjectionIsACorrection(history);
    }

    [Fact]
    public async Task ApprovalRefusal_IsARecognisedCorrection()
    {
        var sm = Machine(new TransitionConfig { To = "end", Signal = "end", RequireHumanApproval = true }, new Operator(approve: false));
        var history = new List<ChatMessage> { Handoff("Lead", "end") };
        sm.SetHistory(history);

        await sm.SelectAsync(Pool, history);

        AssertEveryInjectionIsACorrection(history.Skip(1));
    }

    [Fact]
    public async Task MissingHandoff_IsARecognisedCorrection()
    {
        var sm = Machine(new TransitionConfig { To = "end", Signal = "end" }, null);
        var history = new List<ChatMessage> { new(ChatRole.Assistant, "I think I'm done.") { AuthorName = "Lead" } };
        sm.SetHistory(history);

        await sm.SelectAsync(Pool, history);

        AssertEveryInjectionIsACorrection(history.Skip(1));
    }

    [Fact]
    public async Task HandoffToAnUnknownRoute_IsARecognisedCorrection()
    {
        var sm = Machine(new TransitionConfig { To = "end", Signal = "end" }, null);
        var history = new List<ChatMessage> { Handoff("Lead", "Elsewhere") };
        sm.SetHistory(history);

        await sm.SelectAsync(Pool, history);

        AssertEveryInjectionIsACorrection(history.Skip(1));
    }
}
