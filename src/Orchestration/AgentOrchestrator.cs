using System.Runtime.CompilerServices;
using AgentGovernance;
using AgentGovernance.Sre;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Orchestration;
using fuseraft.Orchestration.Parallel;
using fuseraft.Orchestration.Strategies;

// Disambiguate from Microsoft.Agents.AI.AgentFactory
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Plugins;
using AgentFactory = fuseraft.Infrastructure.Agents.AgentFactory;

namespace fuseraft.Orchestration;

/// <summary>
/// Main orchestration engine. Builds agents from configuration and drives a custom
/// multi-agent loop to completion, emitting messages as they arrive.
/// </summary>
public sealed class AgentOrchestrator(
    OrchestrationConfig config,
    AgentFactory agentFactory,
    StrategyFactory strategyFactory,
    ILogger<AgentOrchestrator> logger,
    ChangeTracker? changeTracker = null,
    EventEmitter? eventEmitter = null,
    GovernanceKernel? governanceKernel = null,
    fuseraft.Infrastructure.Memory.MemoryManager? memoryManager = null,
    ContextAssembler? contextAssembler = null,
    fuseraft.Core.Interfaces.IContextAssemblyPipeline? contextPipeline = null) : IOrchestrator
{
    // IOrchestrator

    public async Task<OrchestrationResult> RunAsync(
        string task,
        IReadOnlyList<AgentMessage>? priorHistory = null,
        CancellationToken cancellationToken = default)
    {
        var sessionId = StringHelpers.NewSessionId();
        var messages = new List<AgentMessage>();
        var start = DateTime.UtcNow;

        logger.LogInformation(
            "Session {SessionId} | Starting team '{Name}' | Task: {TaskPreview}",
            sessionId, config.Name, StringHelpers.Truncate(task, 120));

        try
        {
            await foreach (var msg in StreamAsync(task, priorHistory, cancellationToken).ConfigureAwait(false))
                messages.Add(msg);

            logger.LogInformation(
                "Session {SessionId} | Completed - {Turns} turns in {Elapsed:0.0}s",
                sessionId, messages.Count, (DateTime.UtcNow - start).TotalSeconds);

            return new OrchestrationResult
            {
                SessionId = sessionId,
                Succeeded = true,
                Messages = messages,
                Duration = DateTime.UtcNow - start,
                TerminationReason = "Completed"
            };
        }
        catch (BudgetExceededException ex)
        {
            logger.LogWarning("Session {SessionId} | Token budget exceeded — {Actual:N0} > {Limit:N0}",
                sessionId, ex.ActualTokens, ex.LimitTokens);
            return new OrchestrationResult
            {
                SessionId = sessionId,
                Succeeded = false,
                Messages = messages,
                Duration = DateTime.UtcNow - start,
                TerminationReason = "BudgetExceeded",
                ErrorMessage = ex.Message
            };
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Session {SessionId} | Cancelled after {Turns} turns", sessionId, messages.Count);
            return new OrchestrationResult
            {
                SessionId = sessionId,
                Succeeded = false,
                Messages = messages,
                Duration = DateTime.UtcNow - start,
                TerminationReason = "Cancelled",
                ErrorMessage = "Operation was cancelled by the caller."
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Session {SessionId} | Failed after {Turns} turns", sessionId, messages.Count);
            return new OrchestrationResult
            {
                SessionId = sessionId,
                Succeeded = false,
                Messages = messages,
                Duration = DateTime.UtcNow - start,
                TerminationReason = "Error",
                ErrorMessage = ex.Message
            };
        }
    }

    // volatile: written by SetSessionId (may be called from outside) and read across
    // async continuations that may run on different thread-pool threads.
    private volatile string _sessionId = string.Empty;

    // Points to the OrchestrationSession for the currently running StreamAsync call.
    // volatile: the diagnostic hook callback reads this field from whatever thread the
    // emitter fires on; the assignment in StreamAsync must be visible immediately.
    private volatile OrchestrationSession? _activeSession;

    /// <summary>
    /// The active selection strategy's snapshot capability for the current session, or null
    /// when the current strategy does not support snapshotting (e.g. keyword or LLM strategy).
    /// </summary>
    public fuseraft.Core.Interfaces.IContextSnapshotter? CurrentSnapshotter => _activeSession?.Snapshotter;

    // The last turn's tool calls and results, kept because the session runner stops reading after a
    // turn to compact, before that turn's handoff is checked: the resumed run checks it, and a replayed
    // AgentMessage has none of the evidence its gates read.
    private TurnEvidence? _lastTurnEvidence;

    private sealed record TurnEvidence(int TurnIndex, string AgentName, IReadOnlyList<ChatMessage> Messages);

    // Guards single hook registration across multiple StreamAsync calls on the same instance.
    // 0 = unregistered, 1 = registered. Written with Interlocked.CompareExchange to prevent
    // double-registration when two concurrent StreamAsync calls race to register.
    private int _hookRegistered;

    /// <inheritdoc/>
    public bool ReachedEnd { get; private set; }

    /// <inheritdoc/>
    public string? FinishedBy { get; private set; }

    /// <summary>
    /// Stamps the session ID onto routing/termination strategies so governance audit events
    /// carry a correlation ID. Called from the CLI after the checkpoint session ID is known.
    /// </summary>
    public void SetSessionId(string sessionId)
    {
        // Tombstones and anchors are keyed by call id and message: another session's must never be applied to this one's.
        if (!string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
        {
            _toolResultEvictions.Clear();
            _turnAnchors.Clear();
            _lastTurnEvidence = null;
        }
        _sessionId = sessionId;
        agentFactory.SetSessionId(sessionId);
        contextAssembler?.SetSessionId(sessionId);
        contextPipeline?.SetSessionId(sessionId);
    }

    // A daemon built before any session keeps {session_id} in instructions; each run names its own session's files.
    private string ForThisSession(string instructions) =>
        string.IsNullOrEmpty(_sessionId) || !instructions.Contains("{session_id}", StringComparison.Ordinal)
            ? instructions
            : FuseraftPaths.ExpandTextTokens(instructions, _sessionId, FuseraftPaths.ProjectSlug(Directory.GetCurrentDirectory()));

    // Names the session on every request the next agent call makes, its subagents' included, so a gateway keeps the
    // session on the server that holds its prompt cache (see SessionAffinityHandler). Set per call: an async
    // iterator's ExecutionContext doesn't carry an AsyncLocal across its yields.
    private void NameSession() => fuseraft.Infrastructure.Context.RequestSession.Id.Value = _sessionId;

    // Per agent, so each agent's request on its next turn extends the one it sent on this one (see BuildContextAsync).
    private readonly TurnContextAnchors _turnAnchors = new();
    private readonly Dictionary<string, ToolResultEvictions> _toolResultEvictions = new(StringComparer.Ordinal);

    private TaskModel? _structuredTask;

    /// <summary>
    /// Sets the structured task model injected into history at session start.
    /// Call before <see cref="StreamAsync"/> to provide goal, constraints, and active targets.
    /// When null (default), no task model block is injected.
    /// </summary>
    public void SetStructuredTask(TaskModel? model) => _structuredTask = model;

    // State machine state name to restore on the next StreamAsync call after compaction.
    // Consumed once and cleared so subsequent phase restarts infer state from signals normally.
    private volatile string? _resumeStateName;

    // Full failure-tracking snapshot to restore alongside the state name. Populated by
    // SessionRunner.ApplyCompactionAsync when a StateMachineSelectionStrategy is active.
    private volatile StateMachineCheckpointState? _resumeSnapshot;

    /// <inheritdoc/>
    public void SetResumeStateName(string? stateName) => _resumeStateName = stateName;

    /// <summary>
    /// Stores the failure-tracking counters to restore on the next <c>StreamAsync</c> call.
    /// Called by <see cref="fuseraft.Cli.SessionRunner"/> after compaction so counters such as
    /// <c>_transitionFailure</c> and <c>_visitedStates</c> survive across restarts.
    /// </summary>
    public void SetResumeSnapshot(StateMachineCheckpointState? snap) => _resumeSnapshot = snap;


    /// <summary>The session's context policy; adaptive mode evicts old tool results by use rather than age.</summary>
    public fuseraft.Infrastructure.Context.ContextPolicy? ContextPolicy { get; set; }

    /// <summary>Results the person pinned, which are never evicted.</summary>
    public fuseraft.Infrastructure.Context.ContextPins? ContextPins { get; set; }

    /// <summary>
    /// Fires synchronously when an agent is selected but before its <c>RunAsync</c> is called.
    /// Useful for updating UI status before a potentially long-running turn begins.
    /// </summary>
    public event Action<string>? AgentStarting;

    /// <inheritdoc/>
    public event Action<string, string, string?>? ToolCalling;

    /// <inheritdoc/>
    public event Action<string, int, int>? TokenBudgetWarning;

    /// <inheritdoc/>
    public event Action<RouteNotice>? Routed;

    public async IAsyncEnumerable<AgentMessage> StreamAsync(
        string task,
        IReadOnlyList<AgentMessage>? priorHistory = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (config.Agents.Count == 0)
            throw new InvalidOperationException("The team file defines no agents.");

        // Capture pre-session configuration into a session object, consuming the one-shot
        // resume fields immediately so a subsequent StreamAsync call cannot re-apply them.
        var session = new OrchestrationSession(_sessionId, _resumeStateName, _resumeSnapshot);
        _resumeStateName = null;
        _resumeSnapshot  = null;
        _activeSession   = session;

        // Build fresh agents and strategies per session to avoid state bleed. The last run's ACP programs go first: each
        // run starts its own, and a compaction restart or a `serve` daemon's next task otherwise kept them all running.
        await agentFactory.StopAgentsAsync();
        var agents = config.Agents
            .Select(a => agentFactory.Create(a, config.ContextBudget, onToolCalling: (agent, tool, args) => ToolCalling?.Invoke(agent, tool, args)))
            .ToList();
        if (!string.IsNullOrEmpty(_sessionId))
            strategyFactory.SetSessionId(_sessionId);
        var selection = strategyFactory.CreateSelection(config.Selection, config.Validation, config.FailureHandling, config.Contracts, config.Verifier);
        if (selection is StateMachineSelectionStrategy routes) routes.Routed += notice => Routed?.Invoke(notice);
        session.Snapshotter = selection as fuseraft.Core.Interfaces.IContextSnapshotter;

        // Resolve the optional verifier agent once per session.
        AIAgent? verifierAgent = config.Verifier?.AgentName is { Length: > 0 } verifierName
            ? agents.FirstOrDefault(a => string.Equals(a.Name, verifierName, StringComparison.OrdinalIgnoreCase))
            : null;

        // Shared history — all agents read from and write to this list.
        var history = session.History;

        // Register the validation diagnostic hook once per orchestrator instance.
        // The hook watches for validation_fail events and injects change-log context
        // into history on repeated failures so the re-invoked agent has ground-truth
        // data rather than only the validator's error message.
        if (Interlocked.CompareExchange(ref _hookRegistered, 1, 0) == 0
            && eventEmitter is not null && config.ChangeTracking is { } ctCfg)
        {
            eventEmitter.RegisterHook(
                new ValidationDiagnosticHook(ctCfg.Path, msg => _activeSession?.History.Add(msg), session: () => _sessionId));
        }

        // Give the state machine the shared history so it can inject corrections when a gate
        // blocks a handoff, and restore its position after compaction.
        if (selection is StateMachineSelectionStrategy smss)
        {
            smss.SetHistory(history);
            if (!string.IsNullOrEmpty(_sessionId))
                smss.SetSessionId(_sessionId);

            // Restore state after compaction so the machine resumes from e.g. "Testing"
            // rather than resetting to its initial state ("Planning").
            if (!string.IsNullOrWhiteSpace(session.ResumeStateName))
                smss.SetCurrentState(session.ResumeStateName);

            // Restore failure-tracking counters so MaxConsecutiveContractFailures and
            // the REPLAN BLOCKED guard survive across compaction cycles.
            smss.RestoreFromSnapshot(session.ResumeSnapshot);
        }

        // Inject the initial user task, optionally preceded by a structured task model
        // block so agents know the goal, constraints, and active file targets up front.
        if (_structuredTask is { } taskModel)
            history.Add(new ChatMessage(ChatRole.System, taskModel.FormatForContext()));

        history.Add(new ChatMessage(ChatRole.User, task));

        if (priorHistory is not { Count: > 0 })
            _lastTurnEvidence = null;

        // Re-inject prior history so agents continue where they left off.
        if (priorHistory?.Count > 0)
        {
            logger.LogDebug("Resuming session... replaying {Turns} prior turns.", priorHistory.Count);

            // Build a set of signals that are valid exits for the current state so that
            // wrong-signal handoff calls from a prior stuck run are not reconstructed as
            // plain text. Surfacing them would mislead the resumed agent into copying the
            // bad signal rather than emitting the correct one.
            var validSignalsForCurrentState = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var currentStateAgentName = string.Empty;
            if (!string.IsNullOrWhiteSpace(session.ResumeStateName)
                && config.Selection.StateMachine?.States.TryGetValue(
                    session.ResumeStateName, out var resumeStateConfig) == true)
            {
                currentStateAgentName = resumeStateConfig.Agent ?? string.Empty;
                foreach (var t in resumeStateConfig.Transitions.Where(t => !string.IsNullOrWhiteSpace(t.Signal)))
                    validSignalsForCurrentState.Add(t.Signal!);
            }

            var pending = PendingTurnEvidence(priorHistory);

            foreach (var prior in priorHistory)
            {
                if (pending is not null && ReferenceEquals(prior, pending.Value.Message))
                {
                    history.AddRange(pending.Value.Evidence.Messages.Select(CloneMessage));
                    continue;
                }

                // A batch's snapshot is for resuming it (see UnfinishedBatch), not part of the conversation.
                if (prior.Batch is not null)
                    continue;

                // The run never put a branch's reply in the shared history, only what its batch added, with the last one.
                if (prior.Parallel is { } branch)
                {
                    foreach (var text in branch.History ?? [])
                        history.Add(new ChatMessage(ChatRole.User, text));
                    continue;
                }

                var role    = prior.Role == MessageRole.User ? ChatRole.User : ChatRole.Assistant;
                var content = ContextWindowFilter.TruncateReplayContent(prior);

                // FunctionCallContent is not preserved in AgentMessage, so tool-call-only turns
                // (zero text, finish_reason=tool_calls) replay as empty messages. Recover the
                // handoff keyword so IsSignalOnOwnLine can detect it without FunctionCallContent.
                // Only inject signals that are valid for the current state when the message
                // is from the current state's agent — a wrong signal from a prior stuck run
                // would appear as an in-context example and confuse the resumed model.
                if (role == ChatRole.Assistant && string.IsNullOrEmpty(content))
                {
                    if (OrchestratorHelpers.SavedRoute(prior) is { } routeKeyword)
                    {
                        bool isCurrentAgent = string.Equals(
                            prior.AgentName, currentStateAgentName, StringComparison.OrdinalIgnoreCase);
                        bool isValidSignal = validSignalsForCurrentState.Count == 0
                            || validSignalsForCurrentState.Contains(routeKeyword);
                        if (!isCurrentAgent || isValidSignal)
                            content = routeKeyword;
                    }
                }

                var msg = new ChatMessage(role, content);
                if (role == ChatRole.Assistant && prior.AgentName is not null)
                    msg.AuthorName = prior.AgentName;
                OrchestratorHelpers.MarkReplayed(msg, prior);
                history.Add(msg);
            }

            // A replayed turn carries no corrections: put back the ones still waiting when the last turn was emitted.
            foreach (var c in priorHistory.LastOrDefault(m => m.Role == MessageRole.Assistant && !m.IsCompactionSummary)?.PendingCorrections ?? [])
                history.Add(ContextWindowFilter.CorrectionFor(c.Agent, c.Text));
        }

        // Build a lookup of agent name → system instruction.
        // Instructions are injected manually here because AgentFactory.MergeOptions strips
        // ChatOptions.Instructions before the request reaches the OpenAI SDK — the agent stores
        // them, but they are not forwarded. Manual prepend is the only path that reaches the model.
        var agentInstructions = config.Agents
            .Where(a => !string.IsNullOrWhiteSpace(a.Instructions))
            .ToDictionary(a => a.Name, a => ForThisSession(a.Instructions), StringComparer.OrdinalIgnoreCase);

        // Build a lookup of agent name → full agent config for per-agent options (e.g. ContextWindow).
        var agentConfigs = config.Agents
            .ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);

        // Seed turn index from the last prior message so compacted histories produce correct indices.
        int turn = priorHistory?.LastOrDefault(m => m.Batch is null) is { } lastTurn
            ? lastTurn.TurnIndex + 1
            : 0;
        int cumulativeTokens = priorHistory?
            .Sum(m => m.Usage?.TotalTokens ?? 0) ?? 0;
        // A fan-out counts as one turn toward MaxTurns however many items it ran.
        int fanOutExtraTurns = priorHistory?.Count(m => m.Role == MessageRole.Assistant && !m.CountsAsTurn) ?? 0;
        ReachedEnd = false;
        FinishedBy = null;

        // The turn cap runs after selection, so a handoff to end on the last allowed turn still finishes the run.
        bool TurnCapReached()
        {
            if (config.MaxTurns is not (> 0 and var maxIter) || turn - fanOutExtraTurns < maxIter) return false;
            if (eventEmitter is not null)
            {
                _ = eventEmitter.EmitAsync(EventTypes.MaxTurnsExceeded,
                    payload: new { turn, max = maxIter });
                _ = eventEmitter.EmitAsync(EventTypes.TerminationForced,
                    payload: new { reason = "max_turns_exceeded", turn, max = maxIter });
            }
            return true;
        }

        var resumeBatch = UnfinishedBatch(priorHistory);
        if (resumeBatch is { } unfinished)
            (selection as StateMachineSelectionStrategy)?.SetCurrentState(unfinished.Plan.JoinState);
        // The change log and evidence graph hold what the checkpoint does: a turn past every saved one, or a branch of
        // the batch it stopped in whose reply it never saved, runs again, and its first try's evidence goes. Compaction
        // summaries keep the last index they replace; a person's message may carry a higher one, which only keeps more.
        if (priorHistory is { Count: > 0 } && changeTracker is not null)
            await changeTracker.ReconcileAsync(new DurableFrontier(
                priorHistory.Max(m => m.TurnIndex) + 1,
                resumeBatch?.Plan.Id,
                resumeBatch?.Finished.Keys.ToHashSet()), CancellationToken.None);

        // A finished branch's reply: a turn of its own, counted and flushed as the branch's.
        async Task<AgentMessage> RecordBranchReplyAsync(ParallelBatchSnapshot plan, int batchTurn, int index, AIAgent branchAgent, AgentResponse response)
        {
            var msg = new AgentMessage
            {
                FanOutItem = plan.Each is null ? null : index + 1,
                Parallel  = new(index + 1, plan.Branches.Count, Batch: plan.Id),
                AgentName = branchAgent.Name ?? AgentNames.Unknown,
                Content   = response.Text ?? string.Empty,
                Role      = MessageRole.Assistant,
                TurnIndex = turn++,
                Usage     = OrchestratorHelpers.ExtractUsage(response),
                ToolCalls = ExtractToolCalls(response.Messages, branchAgent.Name ?? AgentNames.Unknown),
            };

            cumulativeTokens += msg.Usage?.TotalTokens ?? 0;
            if (!msg.CountsAsTurn) fanOutExtraTurns++;
            eventEmitter?.SetTurn(msg.TurnIndex);

            if (eventEmitter is not null)
                await eventEmitter.EmitAsync(EventTypes.TurnEnd,
                    agent:   msg.AgentName,
                    turn:    msg.TurnIndex,
                    payload: new
                    {
                        input_tokens  = msg.Usage?.InputTokens,
                        output_tokens = msg.Usage?.OutputTokens,
                        parallel = true,
                    });

            if (changeTracker is not null)
            {
                try { await changeTracker.FlushBranchAsync(msg.AgentName, batchTurn, plan.Id, index + 1, CancellationToken.None); }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "ChangeTracker flush failed for parallel turn {Turn} ({Agent}).",
                        msg.TurnIndex, msg.AgentName);
                }
            }
            return msg;
        }

        while (true)
        {
            // Parallel fan-out: check before the normal sequential SelectAsync path.
            if (selection is IParallelAgentSelector psel)
            {
                var batchStart = history.Count;
                ParallelBatchSnapshot? plan = null;
                IReadOnlyDictionary<int, AgentMessage> finished = new Dictionary<int, AgentMessage>();
                if (resumeBatch is { } resumed)
                {
                    // A batch stopped part way runs what is left from its snapshot: it isn't selected again, so the
                    // goal, items and branches are the ones it started with, and no approval is asked twice.
                    resumeBatch = null;
                    (plan, finished) = resumed;
                    if (plan.Marker is not null)
                        history.Add(new ChatMessage(ChatRole.User, plan.Marker));
                }
                else
                {
                    var batch = await psel.TrySelectParallelAsync(agents, history, cancellationToken);
                    if (batch is not null && TurnCapReached()) break;
                    if (batch is not null)
                    {
                        plan = new ParallelBatchSnapshot(
                            Id:             Guid.NewGuid().ToString("N")[..12],
                            Marker:         history.Count > batchStart ? history[batchStart].Text : null,
                            JoinState:      batch.JoinState,
                            Branches:       [.. batch.Branches.Select(b => new ParallelBranchPlan(b.Agent.Name ?? AgentNames.Unknown, b.StateName, b.Item))],
                            Merge:          batch.Merge,
                            MaxConcurrency: batch.MaxConcurrency,
                            Each:           batch.Each,
                            Directive:      OrchestratorHelpers.FindLastDirective((IReadOnlyList<ChatMessage>)history));
                        yield return new AgentMessage
                        {
                            AgentName = AgentNames.Orchestrator,
                            Role      = MessageRole.User,
                            Content   = string.Empty,
                            TurnIndex = turn,
                            Batch     = plan,
                        };
                    }
                }

                if (plan is not null)
                {
                    var branchAgents = plan.Branches
                        .Select(b => agents.FirstOrDefault(a => string.Equals(a.Name, b.Agent, StringComparison.OrdinalIgnoreCase))
                            ?? throw new InvalidOperationException(
                                $"[Orchestrator] Parallel branch agent '{b.Agent}' is no longer in the team; the batch can't resume."))
                        .ToList();
                    // The turn the batch started at, kept across a resume: its branches' evidence is recorded under it.
                    var batchTurn = priorHistory?.LastOrDefault(m => m.Batch?.Id == plan.Id)?.TurnIndex ?? turn;

                    // Build one run-task per branch still to run, each with an isolated history snapshot.
                    using var gate = plan.MaxConcurrency > 0 ? new SemaphoreSlim(plan.MaxConcurrency) : null;
                    var running = Enumerable.Range(0, plan.Branches.Count)
                        .Where(index => !finished.ContainsKey(index + 1))
                        .Select(async index =>
                    {
                        if (gate is not null) await gate.WaitAsync(cancellationToken);
                        try
                        {
                        var branch = plan.Branches[index];
                        var branchAgent = branchAgents[index];
                        var snapshot = new List<ChatMessage>(history);
                        var itemDirective = branch.Item is null ? null
                            : FanOutDirective(branch.Item, index, plan.Branches.Count, plan.Each, plan.Directive, task);
                        // handoff and fork agents get the item as their directive; conversation agents read it in the history.
                        if (itemDirective is not null
                            && agentConfigs.GetValueOrDefault(branchAgent.Name ?? "")?.Isolation == AgentIsolation.Shared)
                            snapshot.Add(new ChatMessage(ChatRole.User, itemDirective.Format()));

                        AgentStarting?.Invoke(branchAgent.Name ?? "Unknown");
                        agentFactory.OnAgentTurnStarting();
                        changeTracker?.BeginBranch(branchAgent.Name ?? "Unknown", batchTurn, plan.Id, index + 1);

                        IEnumerable<ChatMessage> context;
                        if (contextPipeline is not null)
                        {
                            var bAssembled = await contextPipeline.AssembleAsync(
                                new AgentExecutionRequest
                                {
                                    AgentName  = branchAgent.Name ?? string.Empty,
                                    Task       = task,
                                    SharedHistory = snapshot,
                                    AgentConfig   = agentConfigs.GetValueOrDefault(branchAgent.Name ?? ""),
                                    SessionId     = _sessionId,
                                    // The snapshot's goal, not the history's: a replayed handoff has lost its arguments.
                                    Directive     = itemDirective ?? (agentConfigs.GetValueOrDefault(branchAgent.Name ?? "")?.Isolation == AgentIsolation.Shared ? null : plan.Directive),
                                },
                                cancellationToken);
                            context = bAssembled.Messages;
                            if (eventEmitter is not null)
                                await EmitContextAssemblyAsync(eventEmitter, bAssembled.Metrics, batchTurn,
                                    agentFactory.GetToolCount(branchAgent.Name ?? ""));
                        }
                        else
                        {
                            // Legacy fallback when no pipeline is wired (non-AgentOrchestrator paths).
                            bool hasInstr = agentInstructions.TryGetValue(branchAgent.Name ?? "", out var instr);
                            if (memoryManager is not null)
                                instr = await memoryManager.AugmentInstructionsAsync(branchAgent.Name ?? "", instr, cancellationToken);
                            var bAgentCfg = agentConfigs.GetValueOrDefault(branchAgent.Name ?? "");
                            var filtered  = ContextWindowFilter.Apply(snapshot, bAgentCfg?.ContextWindow);
                            context = (hasInstr || memoryManager is not null) && instr is not null
                                ? [new ChatMessage(ChatRole.System, instr), .. filtered]
                                : filtered;
                        }

                        if (eventEmitter is not null)
                            await eventEmitter.EmitAsync(EventTypes.ParallelBranchStart,
                                agent: branchAgent.Name ?? "Unknown",
                                payload: new { turn = batchTurn });

                        AgentResponse response;
                        try
                        {
                            NameSession();
                            response = governanceKernel?.CircuitBreaker is { } cb
                                ? await cb.ExecuteAsync(() => branchAgent.RunAsync(context, null, null, cancellationToken))
                                : await branchAgent.RunAsync(context, null, null, cancellationToken);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception branchEx)
                        {
                            if (eventEmitter is not null)
                                _ = eventEmitter.EmitAsync(EventTypes.ParallelBranchError,
                                    agent:   branchAgent.Name ?? "Unknown",
                                    payload: new { turn = batchTurn, error = branchEx.Message });
                            throw;
                        }

                        if (eventEmitter is not null)
                            _ = eventEmitter.EmitAsync(EventTypes.ParallelBranchEnd,
                                agent: branchAgent.Name ?? "Unknown",
                                payload: new { turn = batchTurn });

                        return (index, branchAgent, response);
                        }
                        finally { gate?.Release(); }
                    }).ToList();

                    var outputs = new string[plan.Branches.Count];
                    foreach (var (number, reply) in finished)
                        outputs[number - 1] = reply.Content;

                    // Each reply is yielded, and so saved, as its branch finishes: a retry then runs only the branches
                    // whose reply wasn't saved, and once all are saved, only the merge.
                    var failures = new List<Exception>();
                    while (running.Count > 0)
                    {
                        var done = await Task.WhenAny(running);
                        running.Remove(done);
                        (int Index, AIAgent Agent, AgentResponse Response) result;
                        try { result = await done; }
                        catch (Exception ex) { failures.Add(ex); continue; }

                        outputs[result.Index] = result.Response.Text ?? string.Empty;
                        var reply = await RecordBranchReplyAsync(plan, batchTurn, result.Index, result.Agent, result.Response);
                        yield return reply with { PendingCorrections = PendingCorrectionsIn(history) };
                    }
                    if (failures.Count > 0)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();

                    // Merge branch outputs into the shared history, in declaration order; fan-out branches are labelled by item.
                    var mergeInputs = outputs
                        .Select((output, i) => (
                            plan.Each is null ? plan.Branches[i].Agent : $"{plan.Branches[i].Agent} (item {i + 1} of {outputs.Length})",
                            output))
                        .ToList();

                    // Build an agent-runner delegate for Ranked / SemanticDiff strategies.
                    // Looks up the named merge agent and runs it with the provided context.
                    Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<string>>? mergeAgentRunner = null;
                    if (plan.Merge.Agent is { Length: > 0 } mergeAgentName)
                    {
                        var mergeAgent = agents.FirstOrDefault(a =>
                            string.Equals(a.Name, mergeAgentName, StringComparison.OrdinalIgnoreCase));

                        if (mergeAgent is not null)
                        {
                            bool mHasInstr = agentInstructions.TryGetValue(mergeAgentName, out var mInstr);
                            mergeAgentRunner = async (ctx, ct) =>
                            {
                                IEnumerable<ChatMessage> mContext = mHasInstr && mInstr is not null
                                    ? [new ChatMessage(ChatRole.System, mInstr), .. ctx]
                                    : ctx;

                                NameSession();
                                AgentResponse mr = governanceKernel?.CircuitBreaker is { } cb
                                    ? await cb.ExecuteAsync(() => mergeAgent.RunAsync(mContext, null, null, ct))
                                    : await mergeAgent.RunAsync(mContext, null, null, ct);

                                return mr.Text ?? string.Empty;
                            };
                        }
                        else
                        {
                            logger.LogWarning(
                                "[Orchestrator] Merge agent '{Agent}' not found in agent pool — " +
                                "Ranked/SemanticDiff will fall back to union.",
                                mergeAgentName);
                        }
                    }

                    var mergedMessages = await MergeEngine.MergeAsync(
                        plan.Merge, mergeInputs, mergeAgentRunner, logger, cancellationToken);
                    foreach (var m in mergedMessages)
                        history.Add(m);

                    // The merge result is saved as a message of its own: a resume replays it as it was (a model's
                    // merge could come out differently) and doesn't merge again. It numbers no turn of its own.
                    yield return new AgentMessage
                    {
                        AgentName = AgentNames.Orchestrator,
                        Role      = MessageRole.User,
                        Content   = string.Empty,
                        TurnIndex = Math.Max(turn - 1, 0),
                        Parallel  = new(0, plan.Branches.Count, [.. history.Skip(batchStart).Select(m => m.Text ?? "")], plan.Id),
                        PendingCorrections = PendingCorrectionsIn(history),
                    };

                    if (config.MaxTotalTokens is { } pLimit && cumulativeTokens > pLimit)
                        throw new BudgetExceededException(cumulativeTokens, pLimit);

                    continue;
                }
            }

            // Select the next agent.
            // Capture the history count before selection so correction messages injected by
            // the strategy (ConflictingEvidence / NoProgress) can be identified afterwards.
            int preSelectCount = history.Count;
            var agent = await selection.SelectAsync(agents, history, cancellationToken);
            int postSelectCount = history.Count;
            if (agent is null)
            {
                // The flow reached its end state.
                if (eventEmitter is not null)
                    _ = eventEmitter.EmitAsync(EventTypes.TerminationSatisfied,
                        payload: new { turn, reason = "flow_complete" });
                ReachedEnd = true;
                FinishedBy = (selection as StateMachineSelectionStrategy)?.FinishedBy;
                break;
            }
            if (TurnCapReached()) break;

            if (eventEmitter is not null)
                _ = eventEmitter.EmitAsync(EventTypes.SelectionEvaluated,
                    agent: agent.Name ?? "Unknown",
                    turn:  turn,
                    payload: new { selected = agent.Name, strategy = selection.GetType().Name });

            logger.LogDebug(
                "[Orchestrator] Turn {Turn}: selected agent '{Agent}' (Name property='{NameProp}') | history={HistCount} msgs",
                turn, agent.Name, agent.Name, history.Count);

            AgentStarting?.Invoke(agent.Name ?? "Unknown");
            agentFactory.OnAgentTurnStarting();
            changeTracker?.BeginTurn(agent.Name ?? "Unknown", turn);

            var agentCfg = agentConfigs.GetValueOrDefault(agent.Name ?? "");
            var contextList = await BuildContextAsync(
                agent.Name ?? string.Empty, task, history, agentCfg, agentInstructions, turn, cancellationToken);

            logger.LogDebug(
                "[Orchestrator] Invoking '{Agent}' with {ContextCount} context messages " +
                "(history={HistCount})",
                agent.Name,
                contextList.Count,
                history.Count);

            // Pre-turn budget guard: estimate the input token cost of this context slice and
            // abort before the LLM call if cumulative + estimated input would exceed the limit.
            // Prevents the one-turn overshoot that occurs when the post-yield check fires too
            // late (e.g. a file-read turn that consumes tens of thousands of tokens).
            if (config.MaxTotalTokens is { } preTurnLimit)
            {
                var estimatedInputTokens = EstimateContextTokens(contextList);
                if (cumulativeTokens + estimatedInputTokens > preTurnLimit)
                {
                    logger.LogWarning(
                        "[Orchestrator] Pre-turn budget guard: cumulative {Cumulative:N0} + estimated input {Estimated:N0} > limit {Limit:N0} — aborting before turn.",
                        cumulativeTokens, estimatedInputTokens, preTurnLimit);
                    throw new BudgetExceededException(cumulativeTokens + estimatedInputTokens, preTurnLimit);
                }
            }

            if (eventEmitter is not null)
                await eventEmitter.EmitAsync(EventTypes.AgentStart,
                    agent: agent.Name ?? "Unknown",
                    turn:  turn);

            AgentResponse response;
            try
            {
                NameSession();
                response = governanceKernel?.CircuitBreaker is { } cb
                    ? await cb.ExecuteAsync(() => agent.RunAsync(contextList, null, null, cancellationToken))
                    : await agent.RunAsync(contextList, null, null, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception agentEx)
            {
                if (eventEmitter is not null)
                    _ = eventEmitter.EmitAsync(EventTypes.AgentError,
                        agent:   agent.Name ?? "Unknown",
                        turn:    turn,
                        payload: new { error = agentEx.GetType().Name, message = agentEx.Message });
                throw;
            }

            logger.LogDebug(
                "[Orchestrator] '{Agent}' returned {MsgCount} message(s). Text='{Preview}'",
                agent.Name, response.Messages.Count,
                (response.Text ?? "").Length > 100
                    ? response.Text![..100].Replace('\n', ' ') + "…"
                    : (response.Text ?? "").Replace('\n', ' '));

            // Append all new messages (tool calls, results, final reply) to shared history.
            // Ensure each assistant message carries the author name for routing strategies.
            foreach (var msg in response.Messages)
            {
                if (msg.Role == ChatRole.Assistant && string.IsNullOrEmpty(msg.AuthorName))
                    msg.AuthorName = agent.Name;
                history.Add(msg);

                logger.LogDebug(
                    "[Orchestrator]   → history[{Idx}] role={Role} author='{Author}' text='{Preview}'",
                    history.Count - 1, msg.Role.Value, msg.AuthorName ?? "(null)",
                    (msg.Text ?? "").Length > 60
                        ? msg.Text![..60].Replace('\n', ' ') + "…"
                        : (msg.Text ?? "(no text)").Replace('\n', ' '));
            }

            var agentMessage = new AgentMessage
            {
                AgentName = agent.Name ?? AgentNames.Unknown,
                Content   = response.Text ?? string.Empty,
                Role      = "assistant",
                TurnIndex = turn++,
                Usage     = OrchestratorHelpers.ExtractUsage(response),
                ToolCalls = ExtractToolCalls(response.Messages, agent.Name ?? AgentNames.Unknown),
                Handoff   = OrchestratorHelpers.TurnHandoff(response.Messages),
                PendingCorrections = PendingCorrectionsIn(history),
            };

            eventEmitter?.SetTurn(agentMessage.TurnIndex);
            _lastTurnEvidence = new TurnEvidence(agentMessage.TurnIndex, agentMessage.AgentName, EvidenceOf(response.Messages));

            cumulativeTokens += agentMessage.Usage?.TotalTokens ?? 0;

            logger.LogDebug(
                "[{Agent}] Turn {Turn} — in:{InputTokens} out:{OutputTokens}: {Preview}",
                agentMessage.AgentName,
                agentMessage.TurnIndex,
                agentMessage.Usage?.InputTokens ?? 0,
                agentMessage.Usage?.OutputTokens ?? 0,
                StringHelpers.Truncate(agentMessage.Content, 200));

            var warnThreshold = config.WarnTurnTokens;
            if (warnThreshold > 0 && agentMessage.Usage?.InputTokens is { } inputToks && inputToks > warnThreshold)
                TokenBudgetWarning?.Invoke(agentMessage.AgentName, inputToks, warnThreshold);

            // Record the turn (events, change log, memory) before yielding: the consumer may stop
            // reading after this message to compact, and code after a yield then never runs. A turn
            // left unrecorded made its commands and writes invisible to the next gate check, and
            // credited them to whichever agent flushed next.
            await PostTurnSideEffectsAsync(agentMessage, response, history, cancellationToken);

            // Yield before checking the budget so the agent's response is always visible
            // in the transcript even when this turn pushed over the limit — the work was
            // done and the tokens were already consumed regardless.
            yield return agentMessage;

            if (config.MaxTotalTokens is { } limit && cumulativeTokens > limit)
                throw new BudgetExceededException(cumulativeTokens, limit);

            // Periodic verifier: run the meta-agent every N turns to audit evidence, OR
            // immediately when a ConflictingEvidence / NoProgress correction was injected this
            // turn (evidence-driven trigger). Skipped when the verifier itself just ran.
            if (config.Verifier is { } verCfg
                && verifierAgent is not null
                && !string.Equals(agentMessage.AgentName, verCfg.AgentName, StringComparison.OrdinalIgnoreCase)
                && (
                    (verCfg.EveryNTurns > 0 && agentMessage.TurnIndex > 0 && agentMessage.TurnIndex % verCfg.EveryNTurns == 0)
                    || (verCfg.TriggerOnSuspiciousTransition && HasSuspiciousTransitionSignal(history, preSelectCount, postSelectCount))
                ))
            {
                var vAgentCfg = agentConfigs.GetValueOrDefault(verifierAgent.Name ?? "");
                var verifierMessage = await RunVerifierAsync(
                    verifierAgent, verCfg, history, task, vAgentCfg, agentInstructions, turn, agentMessage.AgentName, cancellationToken);

                eventEmitter?.SetTurn(verifierMessage.TurnIndex);
                cumulativeTokens += verifierMessage.Usage?.TotalTokens ?? 0;
                turn++;

                var vWarnThreshold = config.WarnTurnTokens;
                if (vWarnThreshold > 0 && verifierMessage.Usage?.InputTokens is { } vInputToks && vInputToks > vWarnThreshold)
                    TokenBudgetWarning?.Invoke(verifierMessage.AgentName, vInputToks, vWarnThreshold);

                yield return verifierMessage;

                if (config.MaxTotalTokens is { } vLimit && cumulativeTokens > vLimit)
                    throw new BudgetExceededException(cumulativeTokens, vLimit);
            }
        }
    }

    // Helpers

    // Average tokens per tool schema definition — used to estimate the tool-schema overhead
    // that is counted in the LLM's input_tokens but absent from context_chars. Fuseraft tools
    // have detailed descriptions and multi-parameter schemas; 450 tokens/tool is a conservative
    // mid-point calibrated against observed grok/claude session data.
    private const int AvgToolSchemaTokens = 450;

    private static AgentDirective FanOutDirective(
        string item, int index, int count, string? each, AgentDirective? source, string task) => new()
    {
        Goal        = $"Work on item {index + 1} of {count} from {each}:\n{item}",
        Background  = source?.Format() ?? task,
        Constraints = ["Handle only this item. The other items are handled separately, and every result goes to the next agent."],
    };

    private static Task EmitContextAssemblyAsync(
        EventEmitter emitter,
        ContextAssemblyMetrics metrics,
        int turn,
        int toolCount = 0) =>
        emitter.EmitAsync(EventTypes.ContextAssembly,
            agent: metrics.AgentName,
            turn:  turn,
            payload: new
            {
                memory_loaded            = metrics.MemoryEntriesLoaded,
                memory_included          = metrics.MemoryEntriesIncluded,
                context_chars            = metrics.TotalContextChars,
                system_prompt_chars      = metrics.SystemPromptChars,
                assembly_ms              = (int)metrics.AssemblyDuration.TotalMilliseconds,
                // Which path built this context, and — for Context: spec agents — which
                // declared sources resolved vs. which came back empty (missing artifact).
                context_strategy         = metrics.ContextStrategy,
                declared_sources         = metrics.DeclaredSources,
                empty_sources            = metrics.EmptySources,
                // Per-source char breakdown — shows which source dominates startup context.
                context_chars_breakdown  = new
                {
                    system_prompt    = metrics.SystemPromptChars,
                    memory           = metrics.MemoryChars,
                    session_context  = metrics.SessionContextChars,
                    history          = metrics.HistoryChars,
                    history_breakdown = new
                    {
                        msgs                   = metrics.HistoryMessageCount,
                        user                   = metrics.HistoryUserCount,
                        assistant              = metrics.HistoryAssistantCount,
                        tool                   = metrics.HistoryToolCount,
                        has_compaction_summary = metrics.HistoryHasCompactionSummary,
                    },
                },
                // Tool-schema tokens are sent as the API `tools` parameter, not as messages,
                // so they are invisible to context_chars. This estimate fills the gap so
                // total input_tokens ≈ context_chars/4 + tool_schema_est_tokens.
                tool_count               = toolCount,
                tool_schema_est_tokens   = toolCount * AvgToolSchemaTokens,
            });


    private IReadOnlyList<ToolCallRecord>? ExtractToolCalls(IList<ChatMessage> messages, string agentName = AgentNames.Unknown)
        => OrchestratorHelpers.ExtractToolCalls(messages, logger, agentName);

    // Scans messages at indices [from, to) for ConflictingEvidence or NoProgress correction
    // signals injected by the selection strategy. Returns true when any such signal is found,
    // indicating the verifier should audit the current turn's output.
    private static bool HasSuspiciousTransitionSignal(IList<ChatMessage> history, int from, int to)
    {
        for (int i = from; i < to && i < history.Count; i++)
        {
            var msg = history[i];
            if (msg.Role != ChatRole.User) continue;
            var text = msg.Text ?? string.Empty;
            if (text.StartsWith("CRITICAL:",              StringComparison.Ordinal) ||
                text.Contains("EVIDENCE AUDIT REQUIRED", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // Estimates the input token cost of a context slice by summing all content chars across
    // message types. Used for the pre-turn budget guard; TokenEstimator's default ratio is
    // intentionally conservative (actual tokenisation may differ but is rarely smaller).
    private static int EstimateContextTokens(IEnumerable<ChatMessage> messages)
    {
        int chars = 0;
        foreach (var msg in messages)
            foreach (var content in msg.Contents)
                chars += content switch
                {
                    TextContent tc        => tc.Text?.Length ?? 0,
                    FunctionCallContent fc => (fc.Name?.Length ?? 0) +
                        (fc.Arguments?.Values.Sum(v => v?.ToString()?.Length ?? 0) ?? 0),
                    FunctionResultContent fr => fr.Result?.ToString()?.Length ?? 0,
                    _ => 0,
                };
        return TokenEstimator.EstimateTokens(chars);
    }

    // Assembles the trimmed context list for a single sequential agent turn (or verifier turn).
    // Handles the unified pipeline path and the full legacy fallback (instructions + memory +
    // context-source assembly + session-context injection + history filtering).
    // Tool-result trimming is applied before returning so callers receive an invocation-ready slice.
    private async Task<IList<ChatMessage>> BuildContextAsync(
        string agentName,
        string task,
        IList<ChatMessage> history,
        AgentConfig? agentCfg,
        IReadOnlyDictionary<string, string> agentInstructions,
        int turn,
        CancellationToken cancellationToken)
    {
        IEnumerable<ChatMessage> context;

        if (contextPipeline is not null)
        {
            var assembled = await contextPipeline.AssembleAsync(
                new AgentExecutionRequest
                {
                    AgentName     = agentName,
                    Task          = task,
                    SharedHistory = (IReadOnlyList<ChatMessage>)history,
                    AgentConfig   = agentCfg,
                    SessionId     = _sessionId,
                },
                cancellationToken);
            context = assembled.Messages;
            if (eventEmitter is not null)
                await EmitContextAssemblyAsync(eventEmitter, assembled.Metrics, turn,
                    agentFactory.GetToolCount(agentName));
        }
        else
        {
            bool hasInstructions = agentInstructions.TryGetValue(agentName, out var instructions);
            if (memoryManager is not null)
                instructions = await memoryManager.AugmentInstructionsAsync(agentName, instructions, cancellationToken);

            var isolation = agentCfg?.Isolation ?? AgentIsolation.Fresh;
            var directive = isolation is AgentIsolation.Fresh or AgentIsolation.Fork
                ? OrchestratorHelpers.FindLastDirective((IReadOnlyList<ChatMessage>)history)
                : null;

            IReadOnlyList<ChatMessage> filtered;
            if (isolation == AgentIsolation.Fresh && contextAssembler is not null)
            {
                filtered = (await contextAssembler.AssembleForAgentAsync(
                    agentName, task, (IReadOnlyList<ContextSource>?)agentCfg?.Context ?? [],
                    history, directive, cancellationToken)).Messages;
            }
            else if (isolation == AgentIsolation.Fresh)
            {
                // No assembler configured — degrade to the directive/task alone rather than
                // falling back to the shared transcript.
                filtered = [new ChatMessage(ChatRole.User, directive?.Format() ?? task)];
            }
            else if (agentCfg?.Context is { Count: > 0 } agentContextSources && contextAssembler is not null)
            {
                filtered = (await contextAssembler.AssembleForAgentAsync(
                    agentName, task, agentContextSources, history,
                    isolation == AgentIsolation.Fork ? directive : null, cancellationToken)).Messages;
            }
            else
            {
                var raw = ContextWindowFilter.Apply(history, agentCfg?.ContextWindow);
                if (contextAssembler is not null)
                {
                    var sessionCtx = await contextAssembler.ReadSessionContextAsync(cancellationToken);
                    if (sessionCtx is not null)
                    {
                        var withCtx = new List<ChatMessage>(raw.Count + 1);
                        if (raw.Count > 0) withCtx.Add(raw[0]);
                        withCtx.Add(new ChatMessage(ChatRole.User, $"[Session Context]\n\n{sessionCtx.Trim()}"));
                        withCtx.AddRange(raw.Skip(1));
                        filtered = withCtx;
                    }
                    else filtered = raw;
                }
                else filtered = raw;

                // Fork: layer the synthesized directive on top of the full shared transcript,
                // matching ContextAssemblyPipeline.AssembleAsync's equivalent branch.
                if (isolation == AgentIsolation.Fork && directive is not null)
                    filtered = [.. filtered, new ChatMessage(ChatRole.User, directive.Format())];
            }

            context = (hasInstructions || memoryManager is not null) && instructions is not null
                ? [new ChatMessage(ChatRole.System, instructions), .. filtered]
                : filtered;
        }

        var contextList = context as IList<ChatMessage> ?? context.ToList();
        var seesConversation = agentCfg?.Isolation is AgentIsolation.Shared or AgentIsolation.Fork;
        if (seesConversation)
            contextList = _turnAnchors.Apply(agentName, contextList, history);
        if (config.ContextBudget is { MaxToolResultTokens: > 0 } toolBudget)
        {
            if (!_toolResultEvictions.TryGetValue(agentName, out var evictions))
                _toolResultEvictions[agentName] = evictions = new ToolResultEvictions();
            var (trimmed, manifest) = ToolResultWindowTrimmer.ApplyWithManifest(contextList, toolBudget,
                ContextPins, ContextPolicy?.Mode == fuseraft.Infrastructure.Context.ContextPolicyMode.Adaptive, evictions);
            if (manifest is not null)
            {
                var manifestMessage = new ChatMessage(ChatRole.User, manifest);
                if (seesConversation) _turnAnchors.AddToTail(agentName, manifestMessage);
                return [.. trimmed, manifestMessage];
            }
            return trimmed;
        }
        return contextList;
    }

    // Runs all post-yield side effects for a completed sequential agent turn:
    // turn_end and reasoning telemetry, change-tracker flush and memory persistence.
    // Change-tracker failures are logged and swallowed so session output is never disrupted.
    private async Task PostTurnSideEffectsAsync(
        AgentMessage msg,
        AgentResponse response,
        IList<ChatMessage> history,
        CancellationToken cancellationToken)
    {
        if (eventEmitter is not null)
        {
            await eventEmitter.EmitAsync(EventTypes.TurnEnd,
                agent: msg.AgentName,
                turn:  msg.TurnIndex,
                payload: new
                {
                    input_tokens  = msg.Usage?.InputTokens,
                    output_tokens = msg.Usage?.OutputTokens,
                });

            await eventEmitter.EmitAsync(EventTypes.AgentEnd,
                agent: msg.AgentName,
                turn:  msg.TurnIndex,
                payload: new
                {
                    input_tokens  = msg.Usage?.InputTokens,
                    output_tokens = msg.Usage?.OutputTokens,
                });

            // Emit reasoning content when the model produced any (e.g. xAI reasoning models).
            // Capped at 8 000 chars to keep events.jsonl compact for long reasoning traces.
            const int MaxReasoningChars = 8_000;
            var reasoningText = string.Concat(
                response.Messages
                    .SelectMany(m => m.Contents.OfType<TextReasoningContent>())
                    .Select(r => r.Text));
            if (!string.IsNullOrWhiteSpace(reasoningText))
            {
                var truncated = reasoningText.Length > MaxReasoningChars
                    ? reasoningText[..MaxReasoningChars] + $"\n[TRUNCATED — {reasoningText.Length:N0} chars total]"
                    : reasoningText;
                await eventEmitter.EmitAsync(EventTypes.Reasoning,
                    agent:   msg.AgentName,
                    turn:    msg.TurnIndex,
                    payload: new { text = truncated });
            }
        }

        if (changeTracker is not null)
        {
            try { await changeTracker.FlushTurnAsync(msg.AgentName, msg.TurnIndex, CancellationToken.None); }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "ChangeTracker flush failed for turn {Turn} ({Agent}) — changes.json may be incomplete.",
                    msg.TurnIndex, msg.AgentName);
            }
        }

        if (memoryManager is not null)
            await memoryManager.PostTurnAsync(msg.AgentName, [..history], cancellationToken);
    }

    // Executes a single verifier turn: fires lifecycle hooks, assembles context via BuildContextAsync,
    // invokes the agent, appends messages to shared history, and injects a finding correction message
    // when the verifier reports an issue. Returns the AgentMessage with TurnIndex = currentTurn;
    // the caller is responsible for incrementing the turn counter after yielding.
    private async Task<AgentMessage> RunVerifierAsync(
        AIAgent verifierAgent,
        VerifierConfig verCfg,
        IList<ChatMessage> history,
        string task,
        AgentConfig? verifierAgentCfg,
        IReadOnlyDictionary<string, string> agentInstructions,
        int currentTurn,
        string auditedAgent,
        CancellationToken cancellationToken)
    {
        AgentStarting?.Invoke(verifierAgent.Name ?? "Verifier");
        agentFactory.OnAgentTurnStarting();
        changeTracker?.BeginTurn(verifierAgent.Name ?? "Verifier", currentTurn);

        var vContextList = await BuildContextAsync(
            verifierAgent.Name ?? string.Empty, task, history, verifierAgentCfg,
            agentInstructions, currentTurn, cancellationToken);

        NameSession();
        AgentResponse vResponse = governanceKernel?.CircuitBreaker is { } vcb
            ? await vcb.ExecuteAsync(() => verifierAgent.RunAsync(vContextList, null, null, cancellationToken))
            : await verifierAgent.RunAsync(vContextList, null, null, cancellationToken);

        foreach (var vMsg in vResponse.Messages)
        {
            if (vMsg.Role == ChatRole.Assistant && string.IsNullOrEmpty(vMsg.AuthorName))
                vMsg.AuthorName = verifierAgent.Name;
            history.Add(vMsg);
        }

        // Flush under the verifier's name; left queued, its commands were credited to the next
        // agent's turn and could satisfy that agent's commandSucceeded gate.
        if (changeTracker is not null)
        {
            try { await changeTracker.FlushTurnAsync(verifierAgent.Name ?? AgentNames.Verifier, currentTurn, CancellationToken.None); }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "ChangeTracker flush failed for verifier turn {Turn}.", currentTurn);
            }
        }

        // A finding follows the verifier's turn but is for the agent it audited, which owns the claims.
        if (vResponse.Text?.Contains(verCfg.FindingsKeyword, StringComparison.OrdinalIgnoreCase) == true)
        {
            history.Add(ContextWindowFilter.CorrectionFor(auditedAgent,
                $"VERIFICATION FINDING [{verifierAgent.Name}]: An inconsistency was detected. " +
                $"Review the verifier's output and reconcile any discrepancies before continuing:\n\n" +
                vResponse.Text));
        }

        return new AgentMessage
        {
            AgentName = verifierAgent.Name ?? AgentNames.Verifier,
            Content   = vResponse.Text ?? string.Empty,
            Role      = "assistant",
            TurnIndex = currentTurn,
            Usage     = OrchestratorHelpers.ExtractUsage(vResponse),
            ToolCalls = ExtractToolCalls(vResponse.Messages, verifierAgent.Name ?? AgentNames.Verifier),
            PendingCorrections = PendingCorrectionsIn(history),
        };
    }

    private static IReadOnlyList<PendingCorrection>? PendingCorrectionsIn(IList<ChatMessage> history) =>
        ContextAssembler.PendingCorrections(history) is { Count: > 0 } pending
            ? [.. pending.Select(p => new PendingCorrection(p.Agent, p.Message.Text))]
            : null;

    internal const int EvidenceResultChars = 500;

    // The replayed turn whose evidence this orchestrator still holds, when the resumed history still has it.
    /// <summary>The latest parallel batch if its results never came back: its snapshot and the replies of the branches that finished.</summary>
    internal static (ParallelBatchSnapshot Plan, IReadOnlyDictionary<int, AgentMessage> Finished)? UnfinishedBatch(
        IReadOnlyList<AgentMessage>? prior)
    {
        for (int i = (prior?.Count ?? 0) - 1; i >= 0; i--)
        {
            if (prior![i].Parallel is { History: not null }) return null;
            if (prior[i].Batch is not { } plan) continue;
            var finished = new Dictionary<int, AgentMessage>();
            foreach (var reply in prior.Skip(i + 1))
                if (reply.Parallel is { } p && p.Batch == plan.Id)
                    finished.TryAdd(p.Branch, reply);
            return (plan, finished);
        }
        return null;
    }

    private (AgentMessage Message, TurnEvidence Evidence)? PendingTurnEvidence(IReadOnlyList<AgentMessage> priorHistory)
    {
        if (_lastTurnEvidence is not { } evidence) return null;
        var match = priorHistory.LastOrDefault(m =>
            m.Role == MessageRole.Assistant
            && m.TurnIndex == evidence.TurnIndex
            && string.Equals(m.AgentName, evidence.AgentName, StringComparison.OrdinalIgnoreCase));
        return match is null ? null : (match, evidence);
    }

    // A turn's text, tool calls and shortened tool results: what gates read, without the bulk compaction removes.
    internal static IReadOnlyList<ChatMessage> EvidenceOf(IEnumerable<ChatMessage> messages)
    {
        var kept = new List<ChatMessage>();
        foreach (var msg in messages)
        {
            var contents = new List<AIContent>();
            foreach (var item in msg.Contents)
            {
                switch (item)
                {
                    case TextContent { Text: { Length: > 0 } text } when msg.Role == ChatRole.Assistant:
                        contents.Add(new TextContent(StringHelpers.Truncate(text, ContextWindowFilter.DefaultMaxReplayChars)));
                        break;
                    case FunctionCallContent call when msg.Role == ChatRole.Assistant:
                        contents.Add(new FunctionCallContent(call.CallId, call.Name, call.Arguments));
                        break;
                    case FunctionResultContent result when msg.Role == ChatRole.Tool:
                        contents.Add(new FunctionResultContent(result.CallId,
                            StringHelpers.Truncate(result.Result?.ToString() ?? string.Empty, EvidenceResultChars)));
                        break;
                }
            }
            if (contents.Count > 0)
                kept.Add(new ChatMessage(msg.Role, contents) { AuthorName = msg.AuthorName });
        }
        return kept;
    }

    private static ChatMessage CloneMessage(ChatMessage msg) =>
        new(msg.Role, [.. msg.Contents]) { AuthorName = msg.AuthorName };
}
