using System.Diagnostics;
using AgentGovernance.Sre;
using Spectre.Console;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Display;
using fuseraft.Cli.Telemetry;
using fuseraft.Core.Exceptions;
using fuseraft.Core.Interfaces;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Orchestration;
using fuseraft.Orchestration;
using fuseraft.Orchestration.Strategies;

namespace fuseraft.Cli;

/// <summary>
/// The outcome of a completed session run.
/// </summary>
public sealed record SessionResult(
    bool Succeeded,
    string? ErrorMessage,
    List<AgentMessage> Messages,
    TimeSpan Elapsed,
    string? FinishedBy = null);

/// <summary>
/// Runs the main agent streaming loop for a session, handling HITL mode,
/// compaction, and all transient error conditions. Decoupled from CLI setup
/// and post-run rendering so <see cref="Commands.RunCommand"/> stays focused
/// on orchestration wiring and result display.
/// </summary>
public sealed class SessionRunner(
    IOrchestrator orchestrator,
    ConversationCompactor? compactor,
    ISessionStore sessionStore,
    IHumanApprovalService approvalService,
    EventEmitter? eventEmitter,
    FuseraftTelemetry? telemetry,
    IReadOnlyDictionary<string, string> modelIdByAgent,
    string? configPath = null,
    int maxIterations = 0,
    ContextBudgetConfig? contextBudget = null,
    ContextWindowRecorder? contextWindowRecorder = null,
    SessionMetrics? sessionMetrics = null,
    bool quiet = false,
    SnapshotWriter? postmortemWriter = null,
    AdaptiveTrimTracker? adaptiveTrimTracker = null,
    Action<AgentMessage, TimeSpan>? onMessage = null,
    IReadOnlyCollection<string>? routeSignals = null)
{
    // Session-lifetime assistant-turn counter. Only ever increments — never reset after
    // compaction. Used solely for the Limits.MaxTurns hard cap.
    private int _totalAssistantTurnCount;

    /// <summary>Handoffs a gate sent back during the run.</summary>
    public int GateFailures { get; private set; }

    private readonly ContextBudgetManager _budgetManager = new(contextBudget, contextWindowRecorder, eventEmitter);
    private readonly CompactionCoordinator _coordinator  = new(
        orchestrator, compactor, sessionStore, eventEmitter, sessionMetrics, contextWindowRecorder,
        adaptiveTrimTracker,
        sessionId =>
        {
            if (!string.IsNullOrEmpty(configPath))
            {
                var rel = Path.GetRelativePath(Directory.GetCurrentDirectory(), configPath);
                return $"fuseraft run --config {rel} --resume {sessionId}";
            }
            return $"fuseraft run --resume {sessionId}";
        });

    // Carrier for the outcome of each exception handler. Avoids out-parameters on async methods.
    private readonly record struct HandlerOutcome(
        bool ShouldBreak,
        bool ShouldContinue,
        bool CompactionNeeded,
        bool Succeeded,
        string? ErrorMessage);

    /// <summary>
    /// Executes the main agent streaming loop until the session completes, is cancelled,
    /// hits the iteration cap, or encounters an unrecoverable error.
    /// </summary>
    /// <param name="task">The initial task prompt submitted to the orchestrator.</param>
    /// <param name="checkpoint">Mutable session checkpoint that is updated and persisted each turn.</param>
    /// <param name="hitlMode">When <see langword="true"/>, pauses after each assistant turn for human approval.</param>
    /// <param name="showTools">When <see langword="true"/>, renders tool-call details in the terminal output.</param>
    /// <param name="cancellationToken">Token used to abort the session loop on user interrupt.</param>
    /// <returns>
    /// A <see cref="SessionResult"/> containing success/failure state, an optional error message,
    /// the accumulated message list, and total wall-clock elapsed time.
    /// </returns>
    public async Task<SessionResult> RunAsync(
        string task,
        SessionCheckpoint checkpoint,
        bool hitlMode,
        bool showTools,
        CancellationToken cancellationToken)
    {
        // One builder can serve many runs (fuseraft serve); each starts its own bookkeeping.
        adaptiveTrimTracker?.ResetContext();
        var messages     = new List<AgentMessage>(checkpoint.Messages);
        var sessionClock = Stopwatch.StartNew();
        var turnClock    = Stopwatch.StartNew();
        var succeeded    = true;
        string? errorMessage = null;
        _totalAssistantTurnCount = messages.Count(m => m.CountsAsTurn);

        if (messages.Count > 0 && eventEmitter is not null)
        {
            _ = eventEmitter.EmitAsync(EventTypes.EventReplayStart,
                payload: new { session = checkpoint.SessionId, message_count = messages.Count });
            _ = eventEmitter.EmitAsync(EventTypes.EventReplayComplete,
                payload: new { session = checkpoint.SessionId, message_count = messages.Count });
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            string? injection        = null;
            bool    compactionNeeded = false;

            // Pre-turn context size guard: if the retained history already exceeds the
            // per-turn token ceiling, compact before the agent runs. This prevents the
            // agent from spending expensive tokens on a turn that would immediately trigger
            // post-turn compaction anyway. Skipped for the first turn after a compaction
            // (_justCompacted) so we don't thrash when the retained tail itself is large.
            //
            // Uses TokenEstimator's dense ratio (~3 chars/token) rather than the default
            // (~4): code-heavy content (tool results, file reads) tokenizes denser than
            // prose, and the estimate omits tool-schema overhead (~10–20 k tokens for
            // agents with many tools). The conservative ratio compensates for both without
            // needing per-agent schema introspection.
            if (_coordinator.NeedsPreTurnCompaction(checkpoint, contextBudget))
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]  ⚡ Pre-turn context estimate exceeds MaxSingleTurnInputTokens " +
                    $"({contextBudget!.MaxSingleTurnInputTokens:N0}). Compacting before next turn...[/]");
                compactionNeeded = true;
            }

            // Every restart builds a new state machine: point it at the step the checkpoint left off at.
            if (!compactionNeeded)
                Commands.RunCommand.ApplyResumeState(orchestrator, checkpoint);

            if (!compactionNeeded)
            try
            {
                if (hitlMode)
                    (injection, compactionNeeded) = await RunHitlIterationAsync(
                        task, checkpoint, messages, turnClock, showTools, cancellationToken);
                else
                    compactionNeeded = await RunSpinnerIterationAsync(
                        task, checkpoint, messages, turnClock, showTools, cancellationToken);
            }
            catch (AgentBlockedException blocked)
            {
                var outcome = await HandleAgentBlockedAsync(blocked, checkpoint, messages, cancellationToken);
                succeeded    = outcome.Succeeded;
                errorMessage = outcome.ErrorMessage;
                if (outcome.ShouldBreak)    break;
                if (outcome.ShouldContinue) continue;
            }
            catch (ValidatorStuckException stuck)
            {
                var outcome = await HandleValidatorStuckAsync(stuck, checkpoint, messages, cancellationToken);
                succeeded    = outcome.Succeeded;
                errorMessage = outcome.ErrorMessage;
                if (outcome.ShouldBreak)    break;
                if (outcome.ShouldContinue) continue;
            }
            catch (CircuitBreakerOpenException cb)
            {
                var outcome = await HandleCircuitBreakerOpenAsync(cb, cancellationToken);
                succeeded    = outcome.Succeeded;
                errorMessage = outcome.ErrorMessage;
                if (outcome.ShouldBreak)    break;
                if (outcome.ShouldContinue) continue;
            }
            catch (BudgetExceededException budget)
            {
                var outcome = await HandleBudgetExceededAsync(budget);
                succeeded    = outcome.Succeeded;
                errorMessage = outcome.ErrorMessage;
                if (outcome.ShouldBreak) break;
            }
            catch (TimeoutException tex)
            {
                if (eventEmitter is not null)
                    await eventEmitter.EmitAsync(EventTypes.HitlEscalation,
                        payload: new { reason = "streaming_timeout", message = tex.Message });

                AnsiConsole.MarkupLine(
                    $"\n[yellow]⚠ Streaming timeout.[/]\n" +
                    $"  {Markup.Escape(tex.Message)}\n");

                var redirect = await approvalService.PromptRedirectAsync("(streaming-timeout)");
                if (redirect == null)
                {
                    succeeded    = false;
                    errorMessage = $"Aborted: streaming timeout — {tex.Message}";
                    AnsiConsole.MarkupLine(
                        $"\n[yellow]Session [bold]{checkpoint.SessionId}[/] paused — resume with:[/] " +
                        $"[dim]{Markup.Escape(ResumeHint(checkpoint.SessionId))}[/]");
                    break;
                }

                await InjectAndSaveHumanMessageAsync(redirect, messages, checkpoint, cancellationToken);
                continue;
            }
            catch (OperationCanceledException)
            {
                if (eventEmitter is not null)
                    _ = eventEmitter.EmitAsync(EventTypes.CancellationRequested,
                        payload: new { session = checkpoint.SessionId });
                succeeded    = false;
                errorMessage = "Cancelled.";
                AnsiConsole.MarkupLine(
                    $"\n[yellow]Session [bold]{checkpoint.SessionId}[/] paused — resume with:[/] " +
                    $"[dim]{Markup.Escape(ResumeHint(checkpoint.SessionId))}[/]");
                break;
            }
            catch (Exception ex) when (Is429(ex))
            {
                var outcome = await HandleRateLimitAsync(ex, checkpoint);
                succeeded    = outcome.Succeeded;
                errorMessage = outcome.ErrorMessage;
                if (outcome.ShouldBreak) break;
            }
            catch (Exception ex) when (ProviderErrorClassifier.Classify(ex) == FailoverReason.ContextExceeded && compactor is not null)
            {
                var outcome = await HandleContextExceededAsync(ex, checkpoint, withCompactor: true);
                compactionNeeded = outcome.CompactionNeeded;
                succeeded    = outcome.Succeeded;
                errorMessage = outcome.ErrorMessage;
                if (outcome.ShouldBreak) break;
            }
            catch (Exception ex) when (ProviderErrorClassifier.Classify(ex) == FailoverReason.ContextExceeded)
            {
                var outcome = await HandleContextExceededAsync(ex, checkpoint, withCompactor: false);
                succeeded    = outcome.Succeeded;
                errorMessage = outcome.ErrorMessage;
                if (outcome.ShouldBreak) break;
            }
            catch (Exception ex) when (Is400(ex) && ProviderErrorClassifier.Classify(ex) == FailoverReason.None)
            {
                var outcome = await HandleHttpBadRequestAsync(ex, checkpoint, messages, cancellationToken);
                succeeded    = outcome.Succeeded;
                errorMessage = outcome.ErrorMessage;
                if (outcome.ShouldBreak)    break;
                if (outcome.ShouldContinue) continue;
            }
            catch (Exception ex)
            {
                var outcome = await HandleSessionFaultAsync(ex, checkpoint);
                succeeded    = outcome.Succeeded;
                errorMessage = outcome.ErrorMessage;
                if (outcome.ShouldBreak) break;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                if (eventEmitter is not null)
                    _ = eventEmitter.EmitAsync(EventTypes.CancellationObserved,
                        payload: new { session = checkpoint.SessionId });
                break;
            }

            // Session-level hard cap. Count only agent (assistant) turns across all StreamAsync
            // invocations. This fires even when compaction resets the internal phase counter.
            if (maxIterations > 0 && _totalAssistantTurnCount >= maxIterations && !orchestrator.ReachedEnd)
            {
                if (eventEmitter is not null)
                    await eventEmitter.EmitAsync(EventTypes.MaxTurnsExceeded,
                        payload: new { turns = _totalAssistantTurnCount, max = maxIterations });
                succeeded    = false;
                errorMessage = $"Session exceeded the limits.maxTurns limit of {maxIterations} agent turns.";
                AnsiConsole.MarkupLine(
                    $"\n[yellow]⚠ limits.maxTurns ({maxIterations}) reached — session terminated.[/]\n" +
                    $"  Resume with: [dim]{Markup.Escape(ResumeHint(checkpoint.SessionId))}[/]");
                break;
            }

            if (compactionNeeded)
            {
                var (updatedCheckpoint, shouldBreak, shouldContinue, compactionError) =
                    await _coordinator.TryTriggerCompactionAsync(task, checkpoint, _totalAssistantTurnCount, _budgetManager, cancellationToken);
                checkpoint = updatedCheckpoint;
                if (shouldBreak)
                {
                    succeeded    = false;
                    errorMessage = compactionError;
                    break;
                }
                if (shouldContinue) continue;
            }

            // Non-null, non-quit injection: the HITL user typed a redirect message.
            if (injection is not null && injection != "\x00")
            {
                await InjectAndSaveHumanMessageAsync(injection, messages, checkpoint, cancellationToken);
                continue;
            }

            // Normal completion or HITL quit — exit the loop.
            break;
        }

        sessionClock.Stop();

        await FinalizeSessionAsync(succeeded, errorMessage, task, sessionClock.Elapsed, checkpoint);

        return new SessionResult(succeeded, errorMessage, messages, sessionClock.Elapsed, orchestrator.FinishedBy);
    }

    /// <summary>
    /// Returns the CLI command a user can run to resume the given session,
    /// including <c>--config</c> when a config path is available.
    /// </summary>
    private string ResumeHint(string sessionId)
    {
        if (!string.IsNullOrEmpty(configPath))
        {
            var rel = Path.GetRelativePath(Directory.GetCurrentDirectory(), configPath);
            return $"fuseraft run --config {rel} --resume {sessionId}";
        }
        return $"fuseraft run --resume {sessionId}";
    }

    // ── Exception handlers ────────────────────────────────────────────────────

    /// <summary>
    /// Handles a <see cref="ValidatorStuckException"/> by surfacing HITL escalation details
    /// and prompting the user for a redirect message. Returns <see cref="HandlerOutcome.ShouldBreak"/>
    /// if the user declines to intervene, or <see cref="HandlerOutcome.ShouldContinue"/> after
    /// injecting the redirect.
    /// </summary>
    private async Task<HandlerOutcome> HandleAgentBlockedAsync(
        AgentBlockedException blocked,
        SessionCheckpoint checkpoint,
        List<AgentMessage> messages,
        CancellationToken cancellationToken)
    {
        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.AgentBlocked,
                agent: blocked.AgentName,
                payload: new { message = blocked.BlockerMessage });

        var redirect = await approvalService.PromptBlockerResolutionAsync(blocked.AgentName, blocked.BlockerMessage);

        if (redirect == null)
        {
            AnsiConsole.MarkupLine(
                $"\n[yellow]Session [bold]{checkpoint.SessionId}[/] paused — resume with:[/] " +
                $"[dim]{Markup.Escape(ResumeHint(checkpoint.SessionId))}[/]");
            return new HandlerOutcome(ShouldBreak: true, ShouldContinue: false, CompactionNeeded: false,
                Succeeded: false, ErrorMessage: $"Blocked: agent '{blocked.AgentName}' declared an unrecoverable blocker.");
        }

        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.HitlResolved,
                payload: new { reason = "agent_blocked", agent = blocked.AgentName });
        await InjectAndSaveHumanMessageAsync(redirect, messages, checkpoint, cancellationToken);
        return new HandlerOutcome(ShouldBreak: false, ShouldContinue: true, CompactionNeeded: false,
            Succeeded: true, ErrorMessage: null);
    }

    private async Task<HandlerOutcome> HandleValidatorStuckAsync(
        ValidatorStuckException stuck,
        SessionCheckpoint checkpoint,
        List<AgentMessage> messages,
        CancellationToken cancellationToken)
    {
        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.HitlEscalation,
                agent: stuck.AgentName,
                payload: new { validator = stuck.ValidatorName, consecutive_failures = stuck.ConsecutiveFailures, last_error = stuck.LastValidatorError });

        var redirect = await approvalService.PromptValidatorStuckAsync(
            stuck.AgentName, stuck.ValidatorName, stuck.ConsecutiveFailures, stuck.LastValidatorError);

        // The stuck check has already cleared its count: a restart from here gives the agent a fresh one.
        CaptureRoutingPosition(checkpoint);

        if (redirect == null)
        {
            try { await sessionStore.SaveAsync(checkpoint, CancellationToken.None); }
            catch { /* best-effort: if this fails the checkpoint is stale but the session still ends cleanly */ }

            AnsiConsole.MarkupLine(
                $"\n[yellow]Session [bold]{checkpoint.SessionId}[/] paused — resume with:[/] " +
                $"[dim]{Markup.Escape(ResumeHint(checkpoint.SessionId))}[/]");
            return new HandlerOutcome(ShouldBreak: true, ShouldContinue: false, CompactionNeeded: false,
                Succeeded: false, ErrorMessage: $"Aborted: agent '{stuck.AgentName}' stuck on validator '{stuck.ValidatorName}'.");
        }

        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.HitlResolved,
                payload: new { reason = "validator_stuck", agent = stuck.AgentName, validator = stuck.ValidatorName });
        await InjectAndSaveHumanMessageAsync(redirect, messages, checkpoint, cancellationToken);
        return new HandlerOutcome(ShouldBreak: false, ShouldContinue: true, CompactionNeeded: false,
            Succeeded: true, ErrorMessage: null);
    }

    /// <summary>
    /// Handles a <see cref="CircuitBreakerOpenException"/>. Waits and retries automatically
    /// when the required delay is within <c>MaxAutoRetrySeconds</c>; otherwise terminates the session.
    /// </summary>
    private async Task<HandlerOutcome> HandleCircuitBreakerOpenAsync(
        CircuitBreakerOpenException cb,
        CancellationToken cancellationToken)
    {
        const int MaxAutoRetrySeconds = 300;
        if (!cancellationToken.IsCancellationRequested && cb.RetryAfter.TotalSeconds <= MaxAutoRetrySeconds)
        {
            if (eventEmitter is not null)
                await eventEmitter.EmitAsync(EventTypes.CircuitBreakerOpen,
                    payload: new { retry_after_seconds = cb.RetryAfter.TotalSeconds });
            var wait = cb.RetryAfter + TimeSpan.FromSeconds(2);
            AnsiConsole.MarkupLine(
                $"\n[yellow]⚠ Circuit breaker open[/] — waiting {wait.TotalSeconds:F0}s for it to reset...[/]");
            await Task.Delay(wait, cancellationToken);
            AnsiConsole.MarkupLine("[dim]Retrying...[/]");
            return new HandlerOutcome(ShouldBreak: false, ShouldContinue: true, CompactionNeeded: false,
                Succeeded: true, ErrorMessage: null);
        }

        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.SessionError,
                payload: new { reason = "circuit_breaker_open", retry_after_seconds = cb.RetryAfter.TotalSeconds });
        AnsiConsole.MarkupLine(
            $"\n[red]✗ Circuit breaker open:[/] Too many consecutive LLM failures. " +
            $"[dim]Retry after {cb.RetryAfter.TotalSeconds:F0}s.[/]\n");
        return new HandlerOutcome(ShouldBreak: true, ShouldContinue: false, CompactionNeeded: false,
            Succeeded: false, ErrorMessage: $"Circuit breaker open — LLM calls failing. Retry after {cb.RetryAfter.TotalSeconds:F0}s.");
    }

    /// <summary>
    /// Handles a <see cref="BudgetExceededException"/> by emitting a telemetry event,
    /// printing the overage details, and signalling the loop to break.
    /// </summary>
    private async Task<HandlerOutcome> HandleBudgetExceededAsync(BudgetExceededException budget)
    {
        if (eventEmitter is not null)
        {
            await eventEmitter.EmitAsync(EventTypes.SessionError,
                payload: new { reason = "token_budget_exceeded", actual_tokens = budget.ActualTokens, limit_tokens = budget.LimitTokens });
            _ = eventEmitter.EmitAsync(EventTypes.TerminationForced,
                payload: new { reason = "token_budget_exceeded", actual_tokens = budget.ActualTokens, limit_tokens = budget.LimitTokens });
        }
        AnsiConsole.MarkupLine(
            $"\n[red]✗ Error:[/] Session used [bold]{budget.ActualTokens:N0}[/] tokens, " +
            $"exceeding the configured budget of [bold]{budget.LimitTokens:N0}[/].\n");
        return new HandlerOutcome(ShouldBreak: true, ShouldContinue: false, CompactionNeeded: false,
            Succeeded: false, ErrorMessage: budget.Message);
    }

    /// <summary>
    /// Handles an HTTP 429 rate-limit or quota exception by saving the session and
    /// printing a resume hint so the user can retry once credits are restored.
    /// </summary>
    private async Task<HandlerOutcome> HandleRateLimitAsync(Exception ex, SessionCheckpoint checkpoint)
    {
        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.SessionError,
                payload: new { reason = "rate_limited_429", message = ex.Message });
        AnsiConsole.MarkupLine(
            $"\n[red]✗ API rate limit / quota exceeded (HTTP 429)[/]\n" +
            $"  [dim]{Markup.Escape(TrimTo(ex.Message, 300))}[/]\n" +
            $"\n[yellow]Session [bold]{checkpoint.SessionId}[/] saved — resume once credits are restored:[/] " +
            $"[dim]{Markup.Escape(ResumeHint(checkpoint.SessionId))}[/]");
        return new HandlerOutcome(ShouldBreak: true, ShouldContinue: false, CompactionNeeded: false,
            Succeeded: false, ErrorMessage: ex.Message);
    }

    /// <summary>
    /// Handles a context-window-exceeded error. When a compactor is available,
    /// schedules compaction and continues; otherwise terminates the session with
    /// guidance to add a compaction strategy to the config.
    /// </summary>
    /// <param name="withCompactor">
    /// <see langword="true"/> when a <see cref="ConversationCompactor"/> is configured;
    /// <see langword="false"/> when none is available.
    /// </param>
    private async Task<HandlerOutcome> HandleContextExceededAsync(
        Exception ex,
        SessionCheckpoint checkpoint,
        bool withCompactor)
    {
        if (withCompactor)
        {
            if (eventEmitter is not null)
                await eventEmitter.EmitAsync(EventTypes.ContextExceededRecovery,
                    payload: new { message = TrimTo(ex.Message, 200) });
            AnsiConsole.MarkupLine(
                $"\n[yellow]⚠ Context window exceeded — fallover chain exhausted.[/] Compacting history and retrying...\n" +
                $"  [dim]{Markup.Escape(TrimTo(ex.Message, 200))}[/]\n");
            _coordinator.SetPendingReason(CompactionReason.ContextExceeded);

            // This cycle never reaches RecordMessageAsync (no message was produced — the whole
            // agent invocation threw), so _totalAssistantTurnCount would never advance and
            // MaxTurns could never trip, however many times this repeats. Count the cycle
            // here instead so a config whose budget can't fit even a single compacted round trip
            // still terminates via Limits.MaxTurns rather than retrying indefinitely.
            _totalAssistantTurnCount++;

            return new HandlerOutcome(ShouldBreak: false, ShouldContinue: false, CompactionNeeded: true,
                Succeeded: true, ErrorMessage: null);
        }

        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.SessionError,
                payload: new { reason = "context_exceeded_no_compactor", message = TrimTo(ex.Message, 200) });
        AnsiConsole.MarkupLine(
            $"\n[red]✗ Context window exceeded[/] — no compactor configured.\n" +
            $"  Add [dim]compaction: window[/] (or [dim]llm[/]) to your config to enable auto-compaction.\n" +
            $"\n[yellow]Session [bold]{checkpoint.SessionId}[/] saved — resume after adding compaction config:[/] " +
            $"[dim]{Markup.Escape(ResumeHint(checkpoint.SessionId))}[/]");
        return new HandlerOutcome(ShouldBreak: true, ShouldContinue: false, CompactionNeeded: false,
            Succeeded: false, ErrorMessage: "Context window exceeded with no compaction configured.");
    }

    /// <summary>
    /// Handles an HTTP 400 bad-request error by prompting the user for a redirect.
    /// Injects the redirect and continues when provided; otherwise pauses the session.
    /// </summary>
    private async Task<HandlerOutcome> HandleHttpBadRequestAsync(
        Exception ex,
        SessionCheckpoint checkpoint,
        List<AgentMessage> messages,
        CancellationToken cancellationToken)
    {
        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.HitlEscalation,
                payload: new { reason = "provider_400", message = TrimTo(ex.Message, 200) });
        AnsiConsole.MarkupLine(
            $"\n[yellow]⚠ Provider returned HTTP 400 (bad request).[/]\n" +
            $"  [dim]{Markup.Escape(TrimTo(ex.Message, 300))}[/]\n");
        var redirect = await approvalService.PromptRedirectAsync("(provider-400)");
        if (redirect == null)
        {
            AnsiConsole.MarkupLine(
                $"\n[yellow]Session [bold]{checkpoint.SessionId}[/] paused — resume with:[/] " +
                $"[dim]{Markup.Escape(ResumeHint(checkpoint.SessionId))}[/]");
            return new HandlerOutcome(ShouldBreak: true, ShouldContinue: false, CompactionNeeded: false,
                Succeeded: false, ErrorMessage: $"Aborted: provider 400 — {TrimTo(ex.Message, 200)}");
        }
        await InjectAndSaveHumanMessageAsync(redirect, messages, checkpoint, cancellationToken);
        return new HandlerOutcome(ShouldBreak: false, ShouldContinue: true, CompactionNeeded: false,
            Succeeded: true, ErrorMessage: null);
    }

    /// <summary>
    /// Handles any unexpected exception by writing a crash dump, printing the error,
    /// and signalling the loop to break with a failed outcome.
    /// </summary>
    private Task<HandlerOutcome> HandleSessionFaultAsync(Exception ex, SessionCheckpoint checkpoint)
    {
        // A crash dump is for fuseraft bugs; a setup error is the user's to fix and its message says how.
        var setupError = AgentSetupException.FindIn(ex);
        string? dumpPath = null;
        if (setupError is null)
            try { dumpPath = CrashDumper.Write(ex, []); } catch { }
        AnsiConsole.MarkupLine(setupError is null
            ? $"\n[red]✗ Unexpected error:[/] {Markup.Escape(TrimTo(ex.Message, 300))}"
            : $"\n[red]✗ Agent setup failed:[/] {Markup.Escape(TrimTo(setupError.Message, 300))}");
        if (dumpPath is not null)
            AnsiConsole.MarkupLine($"  [dim]Crash dump: {Markup.Escape(dumpPath)}[/]");
        AnsiConsole.MarkupLine(FaultResumeLine(checkpoint.SessionId, _totalAssistantTurnCount, ResumeHint(checkpoint.SessionId)));
        return Task.FromResult(new HandlerOutcome(ShouldBreak: true, ShouldContinue: false, CompactionNeeded: false,
            Succeeded: false, ErrorMessage: ex.Message));
    }

    // With no completed turn the checkpoint holds only the task, so "saved" would promise
    // progress that doesn't exist; resuming then just reruns the task from the start.
    internal static string FaultResumeLine(string sessionId, int completedTurns, string resumeHint) =>
        completedTurns == 0
            ? $"\n[yellow]No agent turns ran. Fix the error above, then rerun the task with:[/] [dim]{Markup.Escape(resumeHint)}[/]"
            : $"\n[yellow]Session [bold]{sessionId}[/] saved — resume with:[/] [dim]{Markup.Escape(resumeHint)}[/]";

    // Saved with every message, so a session that stops any way at all (cancelled, out of budget, a provider
    // error, killed) resumes at its step: the one the last message's turn ran in, whose handoff is checked again.
    private void CaptureRoutingPosition(SessionCheckpoint checkpoint)
    {
        if ((orchestrator as AgentOrchestrator)?.CurrentSnapshotter is not StateMachineSelectionStrategy machine) return;
        checkpoint.CurrentStateName  = machine.CurrentState;
        checkpoint.StateMachineState = machine.TakeCheckpointState();
    }

    // ── Session finalization ──────────────────────────────────────────────────

    /// <summary>
    /// Performs end-of-session housekeeping: prints the metrics summary and writes
    /// the postmortem snapshot manifest when those components are configured.
    /// </summary>
    private async Task FinalizeSessionAsync(
        bool succeeded,
        string? errorMessage,
        string task,
        TimeSpan elapsed,
        SessionCheckpoint checkpoint)
    {
        if (!succeeded && errorMessage != "Cancelled." && eventEmitter is not null)
            _ = eventEmitter.EmitAsync(EventTypes.SessionAborted,
                payload: new { session = checkpoint.SessionId, reason = errorMessage });

        try { telemetry?.RecordSession(succeeded, elapsed); } catch { }

        if (sessionMetrics is not null)
            try { await sessionMetrics.EmitSummaryAsync(eventEmitter, checkpoint.SessionId); } catch { }

        if (postmortemWriter is not null)
            try { await postmortemWriter.WriteManifestAsync(succeeded, errorMessage, task, elapsed); } catch { }
    }

    // Iteration helpers

    /// <summary>
    /// Runs one HITL iteration: streams the orchestrator, renders each message, and pauses
    /// after each turn to collect a human approval or redirect. After the stream ends, prompts
    /// for a post-session directive.
    /// </summary>
    /// <returns>
    /// A tuple of the human injection string (or <see langword="null"/> on plain Enter) and
    /// a flag indicating whether compaction was triggered during the turn.
    /// </returns>
    private async Task<(string? Injection, bool CompactionNeeded)> RunHitlIterationAsync(
        string task,
        SessionCheckpoint checkpoint,
        List<AgentMessage> messages,
        Stopwatch turnClock,
        bool showTools,
        CancellationToken cancellationToken)
    {
        string? injection        = null;
        bool    compactionNeeded = false;
        bool    lastWasEnter     = false;

        Action<string, string, string?> onToolCalling = (_, tool, args) =>
        {
            var line = args is not null ? $"  ❯ {tool}({args})" : $"  ❯ {tool}()";
            AnsiConsole.MarkupLine($"[dim]{Markup.Escape(line)}[/]");
        };

        Action<string, int, int> onTokenBudgetWarning = (agent, inputTokens, threshold) =>
        {
            AnsiConsole.MarkupLine(
                $"[yellow]  ⚠ {Markup.Escape(agent)} used {inputTokens:N0} input tokens this turn " +
                $"(warning threshold: {threshold:N0}). " +
                $"Reduce file reads and shell output to avoid a budget blowup.[/]");
        };

        Action<RouteNotice> onRouted = notice =>
        {
            if (!notice.Passed) GateFailures++;
            RunRenderer.RenderRoute(notice);
        };

        orchestrator.ToolCalling        += onToolCalling;
        orchestrator.TokenBudgetWarning += onTokenBudgetWarning;
        orchestrator.Routed             += onRouted;

        try
        {

        await foreach (var msg in orchestrator.StreamAsync(task, checkpoint.Messages, cancellationToken))
        {
            var elapsed = turnClock.Elapsed;
            turnClock.Restart();

            if (msg.AgentName != AgentNames.Orchestrator) RunRenderer.RenderTurn(msg, elapsed, showTools, routeSignals);
            try { telemetry?.RecordTurn(msg, elapsed, modelIdByAgent.GetValueOrDefault(msg.AgentName)); } catch { }
            try { onMessage?.Invoke(msg, elapsed); } catch { }
            if (await RecordMessageAsync(msg, messages, checkpoint))
            {
                compactionNeeded = true;
                lastWasEnter = false;
                break;
            }
            if (BatchUnfinished(msg)) continue;

            injection = await approvalService.PromptContinueAsync();
            if (injection == null)
            {
                lastWasEnter = true;
                continue;
            }
            lastWasEnter = false;
            break;
        }

        bool streamCompleted = lastWasEnter && !compactionNeeded;

        if (streamCompleted && !cancellationToken.IsCancellationRequested)
            injection = await approvalService.PromptPostSessionAsync();

        } // end try
        finally
        {
            orchestrator.ToolCalling        -= onToolCalling;
            orchestrator.TokenBudgetWarning -= onTokenBudgetWarning;
            orchestrator.Routed             -= onRouted;
        }

        return (injection, compactionNeeded);
    }

    /// <summary>
    /// Runs one non-interactive iteration, wrapping <see cref="RunStreamCoreAsync"/> in an
    /// Ansi spinner when not in quiet mode. Returns <see langword="true"/> when compaction
    /// was triggered during the turn.
    /// </summary>
    private async Task<bool> RunSpinnerIterationAsync(
        string task,
        SessionCheckpoint checkpoint,
        List<AgentMessage> messages,
        Stopwatch turnClock,
        bool showTools,
        CancellationToken cancellationToken)
    {
        bool compactionNeeded = false;

        if (quiet)
        {
            compactionNeeded = await RunStreamCoreAsync(
                task, checkpoint, messages, turnClock, showTools,
                statusUpdate: null, cancellationToken);
        }
        else
        {
            // Not Spectre's Status: a live display can't be paused, so a route or tool approval
            // asked mid-turn would be drawn over. This spinner stops while a prompt is up.
            var label = "Starting the team...";
            using var spinCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var spinner = ReplConsole.RunSpinnerAsync(() => Volatile.Read(ref label), spinCts.Token);
            try
            {
                compactionNeeded = await RunStreamCoreAsync(
                    task, checkpoint, messages, turnClock, showTools,
                    statusUpdate: s => Volatile.Write(ref label, Markup.Remove(s)), cancellationToken);
            }
            finally
            {
                spinCts.Cancel();
                await spinner;
                ReplConsole.ClearSpinnerLine();
            }
        }

        return compactionNeeded;
    }

    /// <summary>
    /// Core stream loop shared by quiet and interactive (spinner) modes. Subscribes to orchestrator
    /// events, iterates <see cref="IOrchestrator.StreamAsync"/>, renders messages, and records each
    /// turn. Event subscriptions are always cleaned up in the <c>finally</c> block to prevent
    /// duplicate firings across compaction cycles.
    /// </summary>
    /// <param name="statusUpdate">
    /// Callback that pushes a status string to the spinner; <see langword="null"/> in quiet mode,
    /// which also suppresses turn panels and budget warnings.
    /// </param>
    /// <returns><see langword="true"/> when compaction was triggered during this stream pass.</returns>
    private async Task<bool> RunStreamCoreAsync(
        string task,
        SessionCheckpoint checkpoint,
        List<AgentMessage> messages,
        Stopwatch turnClock,
        bool showTools,
        Action<string>? statusUpdate,
        CancellationToken cancellationToken)
    {
        bool compactionNeeded = false;

        // Store handler refs so we can unsubscribe after the stream ends.
        // Without this, every compaction cycle adds another copy of each handler,
        // causing warnings and status updates to fire N times by turn N.
        Action<string> onAgentStarting = name =>
            statusUpdate?.Invoke($"[dim]{Markup.Escape(name)} thinking...[/]");

        Action<string, string, string?> onToolCalling = (agent, tool, args) =>
        {
            var raw = args is not null
                ? $"{agent}: {tool}({args})"
                : $"{agent}: {tool}()";

            var available = AnsiConsole.Console.Profile.Width - 2;
            if (available > 0 && raw.Length > available)
                raw = raw[..(available - 1)] + "…";

            statusUpdate?.Invoke($"[dim]{Markup.Escape(raw)}[/]");
        };

        Action<string, int, int> onTokenBudgetWarning = (agent, inputTokens, threshold) =>
        {
            if (statusUpdate is not null)
            {
                using var _ = ReplConsole.SuspendSpinner();
                AnsiConsole.MarkupLine(
                    $"[yellow]  ⚠ {Markup.Escape(agent)} used {inputTokens:N0} input tokens this turn " +
                    $"(warning threshold: {threshold:N0}).[/]");
                AnsiConsole.MarkupLine(
                    $"[yellow]  Reduce file reads and shell output to avoid a budget blowup.[/]");
                AnsiConsole.WriteLine();
            }
        };

        Action<RouteNotice> onRouted = notice =>
        {
            if (!notice.Passed) GateFailures++;
            if (statusUpdate is null) return;
            using var _ = ReplConsole.SuspendSpinner();
            RunRenderer.RenderRoute(notice);
        };

        orchestrator.AgentStarting      += onAgentStarting;
        orchestrator.ToolCalling        += onToolCalling;
        orchestrator.TokenBudgetWarning += onTokenBudgetWarning;
        orchestrator.Routed             += onRouted;

        try
        {
            await foreach (var msg in orchestrator.StreamAsync(task, checkpoint.Messages, cancellationToken))
            {
                var elapsed = turnClock.Elapsed;
                turnClock.Restart();
                using var quiet = ReplConsole.SuspendSpinner();

                // Orchestrator-injected correction messages (AgentName="Orchestrator", Role="user")
                // are persisted to checkpoint for resume but should not update the status spinner
                // or appear in the rendered display — they are internal routing signals.
                bool isOrchestratorMessage = msg.AgentName == AgentNames.Orchestrator;

                if (!isOrchestratorMessage)
                {
                    statusUpdate?.Invoke($"[dim]{Markup.Escape(msg.AgentName)} thinking...[/]");
                    if (statusUpdate is not null)
                        RunRenderer.RenderTurn(msg, elapsed, showTools, routeSignals);
                }

                try { telemetry?.RecordTurn(msg, elapsed, modelIdByAgent.GetValueOrDefault(msg.AgentName)); } catch { }
                try { onMessage?.Invoke(msg, elapsed); } catch { }
                if (await RecordMessageAsync(msg, messages, checkpoint, statusActive: statusUpdate is not null))
                {
                    compactionNeeded = true;
                    break;
                }
            }
        }
        finally
        {
            orchestrator.AgentStarting      -= onAgentStarting;
            orchestrator.ToolCalling        -= onToolCalling;
            orchestrator.TokenBudgetWarning -= onTokenBudgetWarning;
            orchestrator.Routed             -= onRouted;
        }

        return compactionNeeded;
    }

    /// <summary>
    /// Appends <paramref name="msg"/> to the in-memory list and checkpoint, increments the
    /// assistant-turn counter, persists the checkpoint, and delegates to the budget manager
    /// and compaction coordinator to determine whether compaction should be triggered.
    /// </summary>
    /// <param name="statusActive">
    /// <see langword="true"/> when the Ansi spinner is running; used to insert a blank line
    /// before warning output so it does not corrupt the spinner display.
    /// </param>
    /// <returns><see langword="true"/> when a compaction trigger has been raised.</returns>
    private async Task<bool> RecordMessageAsync(
        AgentMessage msg,
        List<AgentMessage> messages,
        SessionCheckpoint checkpoint,
        bool statusActive = false)
    {
        messages.Add(msg);
        checkpoint.Messages.Add(msg);
        if (msg.Role == MessageRole.Assistant)
        {
            if (msg.CountsAsTurn) _totalAssistantTurnCount++;
            sessionMetrics?.RecordTurn(msg);
            if (adaptiveTrimTracker is not null)
                await ContextTurnEnd.RecordAsync(adaptiveTrimTracker, eventEmitter, agent: msg.AgentName, turn: null);
        }
        if (postmortemWriter is not null)
            try { await postmortemWriter.RecordTurnAsync(msg); } catch { }

        checkpoint.LastUpdatedAt = DateTime.UtcNow;
        CaptureRoutingPosition(checkpoint);
        try
        {
            // A finished turn is saved even while the run is being cancelled: its work is done.
            await sessionStore.SaveAsync(checkpoint, CancellationToken.None);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception saveEx)
        {
            if (statusActive) AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine(
                $"[yellow]  ⚠ Checkpoint save failed: {Markup.Escape(TrimTo(saveEx.Message, 200))}[/]");
        }

        var budgetResult = await _budgetManager.EvaluateAsync(msg, statusActive);
        var compact = await _coordinator.EvaluateCompactionTriggerAsync(checkpoint, msg, budgetResult, statusActive);

        // A batch is saved as it goes (its snapshot, then each finished branch), so a retry runs only what is left,
        // but nothing stops it before its last reply, which brings its results into the shared history.
        if (BatchUnfinished(msg))
        {
            _compactAfterBatch |= compact;
            return false;
        }
        compact |= _compactAfterBatch;
        _compactAfterBatch = false;
        return compact;
    }

    private bool _compactAfterBatch;

    private static bool BatchUnfinished(AgentMessage msg) => msg.Batch is not null || msg.Parallel is { History: null };

    /// <summary>
    /// Creates a human-role <see cref="AgentMessage"/> for <paramref name="content"/>, appends it
    /// to both the in-memory list and the checkpoint, renders it, and persists the checkpoint.
    /// </summary>
    private async Task InjectAndSaveHumanMessageAsync(
        string content,
        List<AgentMessage> messages,
        SessionCheckpoint checkpoint,
        CancellationToken ct)
    {
        var msg = HumanMessage(content, messages.Count);
        checkpoint.Messages.Add(msg);
        messages.Add(msg);
        MessageRenderer.RenderHumanMessage(msg);
        await sessionStore.SaveAsync(checkpoint, ct);
    }

    /// <summary>
    /// Builds a minimal human-role <see cref="AgentMessage"/> for the given content and turn index.
    /// </summary>
    private static AgentMessage HumanMessage(string content, int turnIndex) => new()
    {
        AgentName = AgentNames.Human,
        Content   = content,
        Role      = "user",
        TurnIndex = turnIndex,
    };

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="ex"/> or any inner exception represents
    /// an HTTP 400 bad-request response, checking both <c>ClientResultException.Status</c> and
    /// <see cref="System.Net.Http.HttpRequestException.StatusCode"/>.
    /// </summary>
    private static bool Is400(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e.GetType().Name == "ClientResultException")
            {
                var status = e.GetType().GetProperty("Status")?.GetValue(e);
                if (status is int code && code == 400) return true;
            }
            if (e is System.Net.Http.HttpRequestException httpEx &&
                httpEx.StatusCode == System.Net.HttpStatusCode.BadRequest)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="ex"/> or any inner exception represents
    /// an HTTP 429 / quota-exceeded response, matching on status code, "Too Many Requests",
    /// "spending limit", and "used all available credits" message patterns.
    /// </summary>
    private static bool Is429(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var msg = e.Message;
            if (msg.Contains("429", StringComparison.Ordinal) ||
                msg.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("spending limit", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("used all available credits", StringComparison.OrdinalIgnoreCase))
                return true;
            if (e.GetType().Name == "ClientResultException")
            {
                var status = e.GetType().GetProperty("Status")?.GetValue(e);
                if (status is int code && code == 429) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Truncates <paramref name="s"/> to at most <paramref name="max"/> characters,
    /// appending an ellipsis when truncation occurs.
    /// </summary>
    private static string TrimTo(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
