using System.Diagnostics;
using Spectre.Console;
using fuseraft.Cli.Telemetry;
using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration;
using fuseraft.Orchestration.Strategies;

namespace fuseraft.Cli;

/// <summary>
/// Owns the compaction state machine: the pending compaction reason, the post-compaction
/// grace flag, and all compaction execution logic. Extracted from <c>SessionRunner</c> so
/// those concerns don't accumulate further on that class.
/// </summary>
internal sealed class CompactionCoordinator(
    IOrchestrator orchestrator,
    ConversationCompactor? compactor,
    ISessionStore sessionStore,
    EventEmitter? eventEmitter,
    SessionMetrics? sessionMetrics,
    ContextWindowRecorder? contextWindowRecorder,
    AdaptiveTrimTracker? adaptiveTrimTracker,
    Func<string, string> resumeHint)
{
    // Reason for the pending compaction cycle — set just before compactionNeeded=true,
    // read inside ApplyCompactionAsync for the compaction event payload.
    private string _pendingCompactionReason = CompactionReason.ShouldCompact;

    // Set to true after each compaction cycle. Suppresses CutoverAt (cumulative) enforcement
    // for exactly one turn so a post-compaction turn can run without immediately re-compacting.
    // MaxSingleTurnInputTokens is NOT suppressed: a single-turn explosion must always compact.
    private bool _justCompacted;

    private const int MinMessagesToCompact = 2;

    public void SetPendingReason(string reason) => _pendingCompactionReason = reason;

    // Returns true when the pre-turn context-size estimate already exceeds MaxSingleTurnInputTokens.
    // Skipped when _justCompacted is true to avoid thrashing after a compaction that left a large tail.
    public bool NeedsPreTurnCompaction(SessionCheckpoint checkpoint, ContextBudgetConfig? contextBudget) =>
        !_justCompacted
        && compactor is not null
        && checkpoint.Messages.Count >= MinMessagesToCompact
        && contextBudget?.MaxSingleTurnInputTokens > 0
        && checkpoint.Messages.Sum(m => TokenEstimator.EstimateTokens(m.Content?.Length ?? 0, dense: true))
            > contextBudget.MaxSingleTurnInputTokens;

    // Applies the compaction trigger policy in order and returns true when compaction is needed.
    // Fires UI messages and events for the triggers that are actually honored.
    public async Task<bool> EvaluateCompactionTriggerAsync(
        SessionCheckpoint checkpoint,
        AgentMessage msg,
        BudgetEvalResult budgetResult,
        bool statusActive)
    {
        var agentName = msg.AgentName ?? AgentNames.Unknown;

        // With one message there is nothing to compact, and a compaction would still restart the run.
        if (checkpoint.Messages.Count < MinMessagesToCompact)
            return false;

        // SingleTurnLimit: never suppressed by _justCompacted — a per-turn explosion must
        // always compact even on the turn immediately after a previous compaction.
        if (budgetResult.SingleTurnTrigger)
        {
            _justCompacted = false;
            _pendingCompactionReason = CompactionReason.SingleTurnLimit;
            if (statusActive) AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine(
                $"[yellow]  ⚡ {Markup.Escape(agentName)} single-turn input ({budgetResult.InputTokens:N0}) exceeded " +
                $"MaxSingleTurnInputTokens ({budgetResult.SingleTurnThreshold:N0}). " +
                $"Compacting before next turn...[/]");
            if (eventEmitter is not null)
                await eventEmitter.EmitAsync(EventTypes.ContextBudgetCutover,
                    agent: agentName,
                    payload: new { input_tokens = budgetResult.InputTokens, cutover_at = budgetResult.SingleTurnThreshold, reason = CompactionReason.SingleTurnLimit });
            return true;
        }

        // AdaptiveTrim: like SingleTurnTrigger, never suppressed by _justCompacted. Surviving a
        // provider call only by truncating tool-result content (AgentMiddlewareBuilder's
        // adaptive-retry loop) doesn't shrink what gets persisted — without this, the same
        // oversized history would be resent, untouched, on the very next turn. If it fired on
        // the turn right after a compaction, that compacted tail was already too large on its
        // own, same as a single-turn explosion.
        if (adaptiveTrimTracker?.ConsumeTrim(agentName) == true)
        {
            _justCompacted = false;
            _pendingCompactionReason = CompactionReason.ContextExceeded;
            if (statusActive) AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine(
                $"[yellow]  ⚡ {Markup.Escape(agentName)} needed adaptive context trimming to fit its last " +
                $"provider call. Compacting now to fix the underlying size, not just that one call.[/]");
            if (eventEmitter is not null)
                await eventEmitter.EmitAsync(EventTypes.ContextBudgetCutover,
                    agent: agentName, payload: new { reason = CompactionReason.ContextExceeded });
            return true;
        }

        // Post-compaction grace: skip cumulative-budget and window-size triggers for one turn.
        if (_justCompacted)
        {
            _justCompacted = false;
            return false;
        }

        if (compactor?.ShouldCompact(checkpoint.Messages) == true)
        {
            _pendingCompactionReason = CompactionReason.ShouldCompact;
            return true;
        }

        if (compactor is not null &&
            msg.ToolCalls?.Any(tc => tc.Name == CompactionPlugin.FunctionName) == true)
        {
            _pendingCompactionReason = CompactionReason.AgentRequested;
            return true;
        }

        if (budgetResult.CutoverTrigger)
        {
            _pendingCompactionReason = CompactionReason.CumulativeBudget;
            AnsiConsole.MarkupLine(
                $"[yellow]  ⚡ {Markup.Escape(agentName)} reached context budget cutover " +
                $"({budgetResult.CumulativeInputTokens:N0} ≥ {budgetResult.CutoverThreshold:N0} tokens).[/]");
            AnsiConsole.MarkupLine($"[yellow]  Compacting history...[/]");
            if (eventEmitter is not null)
                await eventEmitter.EmitAsync(EventTypes.ContextBudgetCutover,
                    agent: agentName,
                    payload: new { cumulative_input_tokens = budgetResult.CumulativeInputTokens, cutover_at = budgetResult.CutoverThreshold });
            return true;
        }

        return false;
    }

    // Resets per-compaction-cycle state. Called after every successful compaction.
    // _totalAssistantTurnCount is session-lifetime and intentionally excluded.
    public void PostCompactionReset(ContextBudgetManager budgetManager)
    {
        budgetManager.Reset();
        _justCompacted = true;
    }

    public async Task<(SessionCheckpoint Checkpoint, bool ShouldBreak, bool ShouldContinue, string? ErrorMessage)>
        TryTriggerCompactionAsync(
            string task,
            SessionCheckpoint checkpoint,
            int totalAssistantTurnCount,
            ContextBudgetManager budgetManager,
            CancellationToken cancellationToken)
    {
        try
        {
            checkpoint = await ApplyCompactionAsync(task, checkpoint, compactor!, cancellationToken);
            PostCompactionReset(budgetManager);
            if (contextWindowRecorder is not null)
                await contextWindowRecorder.RecordCompactionAsync(totalAssistantTurnCount);
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.MarkupLine(
                $"\n[yellow]Session [bold]{checkpoint.SessionId}[/] paused — resume with:[/] " +
                $"[dim]{Markup.Escape(resumeHint(checkpoint.SessionId))}[/]");
            return (checkpoint, ShouldBreak: true, ShouldContinue: false, ErrorMessage: "Cancelled.");
        }
        catch (Exception ex)
        {
            string? dumpPath = null;
            try { dumpPath = CrashDumper.Write(ex, []); } catch { }
            AnsiConsole.MarkupLine(
                $"\n[red]✗ Compaction error:[/] {Markup.Escape(TrimTo(ex.Message, 300))}");
            if (dumpPath is not null)
                AnsiConsole.MarkupLine($"  [dim]Crash dump: {Markup.Escape(dumpPath)}[/]");
            AnsiConsole.MarkupLine(
                $"\n[yellow]Session [bold]{checkpoint.SessionId}[/] saved — resume with:[/] " +
                $"[dim]{Markup.Escape(resumeHint(checkpoint.SessionId))}[/]");
            return (checkpoint, ShouldBreak: true, ShouldContinue: false, ErrorMessage: $"Compaction failed: {ex.Message}");
        }

        if (checkpoint.CurrentStateName is not null)
            orchestrator.SetResumeStateName(checkpoint.CurrentStateName);

        if (orchestrator is AgentOrchestrator ao && checkpoint.StateMachineState is { } smState)
            ao.SetResumeSnapshot(smState);

        AnsiConsole.MarkupLine("[dim]History compacted — continuing session.[/]");
        return (checkpoint, ShouldBreak: false, ShouldContinue: true, ErrorMessage: null);
    }

    private async Task<SessionCheckpoint> ApplyCompactionAsync(
        string task,
        SessionCheckpoint checkpoint,
        ConversationCompactor compactor,
        CancellationToken cancellationToken)
    {
        string modifiedFilesNote = BuildModifiedFilesNote(checkpoint.Messages);

        var snapshotter = (orchestrator as AgentOrchestrator)?.CurrentSnapshotter;

        if (snapshotter is not null)
        {
            try
            {
                var snap = await snapshotter.SnapshotAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(snap.CurrentStateName))
                    checkpoint.CurrentStateName = snap.CurrentStateName;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Debug.WriteLine($"[CompactionCoordinator] state snapshot failed: {ex.Message}"); }
        }

        int lastConsumedHandoffOrdinal = 0;
        if (snapshotter is StateMachineSelectionStrategy smStrategy)
        {
            try { checkpoint.StateMachineState = smStrategy.TakeCheckpointState(); }
            catch (Exception ex) { Debug.WriteLine($"[CompactionCoordinator] failure-state capture failed: {ex.Message}"); }

            lastConsumedHandoffOrdinal = smStrategy.LastConsumedHandoffOrdinal;
        }

        if (eventEmitter is not null)
            _ = eventEmitter.EmitAsync(EventTypes.CompactionResumeCandidate,
                payload: new
                {
                    last_assistant_agent = checkpoint.Messages.LastOrDefault(m => m.Role == MessageRole.Assistant)?.AgentName,
                    current_state_name   = checkpoint.CurrentStateName,
                    reason               = _pendingCompactionReason,
                    total_messages       = checkpoint.Messages.Count,
                });

        int turnsBefore = checkpoint.Messages.Count;

        var before = checkpoint.Messages.ToList();
        var originalMessages = compactor.Config.PinLastRoutingSignal ? before : null;

        if (compactor.IsWindowMode)
        {
            var trimmed = compactor.TrimToWindow(checkpoint.Messages);
            int dropped = turnsBefore - trimmed.Count;

            checkpoint.Messages.Clear();
            checkpoint.Messages.AddRange(trimmed);
            KeepUnfinishedBatch(checkpoint.Messages, before);
            KeepPendingBatch(checkpoint.Messages, before);

            if (originalMessages is not null)
                TryPinLastRoutingSignal(checkpoint.Messages, originalMessages, lastConsumedHandoffOrdinal);

            checkpoint.LastUpdatedAt = DateTime.UtcNow;

            sessionMetrics?.RecordCompaction(_pendingCompactionReason);
            if (eventEmitter is not null)
                await eventEmitter.EmitAsync(EventTypes.Compaction,
                    payload: new
                    {
                        mode           = CompactionModes.Window,
                        reason         = _pendingCompactionReason,
                        turns_dropped  = dropped,
                        turns_retained = trimmed.Count,
                        resume_from    = checkpoint.CurrentStateName ?? "start"
                    });

            await sessionStore.SaveAsync(checkpoint, cancellationToken);
            return checkpoint;
        }

        if (checkpoint.Messages.Count < MinMessagesToCompact)
        {
            AnsiConsole.MarkupLine("[yellow]  Compaction skipped: fewer than 2 messages in history — nothing to compact.[/]");
            return checkpoint;
        }

        var (summary, retained) = await compactor.CompactAsync(
            task, checkpoint.Messages, cancellationToken, snapshotter,
            preferDeterministic: _pendingCompactionReason == CompactionReason.ContextExceeded,
            lastRequest: adaptiveTrimTracker?.WarmLastRequest());
        adaptiveTrimTracker?.LastRequests.Clear();

        if (modifiedFilesNote.Length > 0)
            summary = summary with { Content = summary.Content + modifiedFilesNote };

        checkpoint.Messages.Clear();
        checkpoint.Messages.Add(summary);
        checkpoint.Messages.AddRange(retained);
        KeepUnfinishedBatch(checkpoint.Messages, before);
        KeepPendingBatch(checkpoint.Messages, before);

        if (originalMessages is not null)
            TryPinLastRoutingSignal(checkpoint.Messages, originalMessages, lastConsumedHandoffOrdinal);

        checkpoint.LastUpdatedAt = DateTime.UtcNow;

        sessionMetrics?.RecordCompaction(_pendingCompactionReason);
        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.Compaction,
                payload: new
                {
                    turns_compacted = turnsBefore - retained.Count,
                    turns_retained  = retained.Count,
                    reason          = _pendingCompactionReason,
                    resume_from     = checkpoint.CurrentStateName ?? "start"
                });

        await sessionStore.SaveAsync(checkpoint, cancellationToken);
        return checkpoint;
    }

    // A batch stopped part way keeps its snapshot and the replies of its finished branches, which a resume runs the
    // rest of the batch from. The summary already counts their tokens; a window trim counts nothing it drops.
    private static void KeepUnfinishedBatch(List<AgentMessage> kept, IReadOnlyList<AgentMessage> original)
    {
        if (AgentOrchestrator.UnfinishedBatch(original) is not { } open) return;
        static (string?, int) Key(AgentMessage m) => (m.Batch?.Id ?? m.Parallel?.Batch, m.Batch is not null ? 0 : m.Parallel?.Branch ?? -1);
        var dropped = original
            .Where(m => Key(m).Item1 == open.Plan.Id && !kept.Any(k => Key(k) == Key(m)))
            .ToList();
        if (dropped.Count == 0) return;

        var summarized = kept.Count > 0 && kept[0].IsCompactionSummary;
        var head = 0;
        while (head < kept.Count && kept[head].IsCompactionSummary) head++;
        kept.InsertRange(head, dropped.Select(m => summarized ? m with { Usage = null } : m));
    }

    // A join agent still working from its batch (no other agent has replied since) needs the results its last reply
    // carried: when compaction dropped that reply, they go back at the head of what was kept, where they were in order.
    private static void KeepPendingBatch(List<AgentMessage> kept, IReadOnlyList<AgentMessage> original)
    {
        var at = original.Count - 1;
        while (at >= 0 && original[at].Parallel?.History is null) at--;
        if (at < 0 || kept.Any(m => m.Parallel == original[at].Parallel)) return;

        var batch = original[at].Parallel!;
        var join = batch.History!.Select(OrchestratorHelpers.ParallelJoinOf).FirstOrDefault(j => j is not null);
        if (original.Skip(at + 1).Any(m => m.Role == MessageRole.Assistant
                && !string.Equals(m.AgentName, join, StringComparison.OrdinalIgnoreCase)))
            return;

        var head = 0;
        while (head < kept.Count && kept[head].IsCompactionSummary) head++;
        kept.Insert(head, new AgentMessage
        {
            AgentName = AgentNames.Orchestrator,
            Role      = MessageRole.User,
            Content   = string.Empty,
            TurnIndex = original[at].TurnIndex,
            Parallel  = batch,
        });
    }

    // Keeps the turns a pending handoff is checked against: the handing-off agent's visit, up to its handoff, goes
    // back at the head of what was kept (after any summary), where it was in order, since compaction drops the
    // oldest messages first. The resumed run then finds the route, and its gates read the reply, report and tool
    // calls they would have read without the compaction.
    //
    // lastConsumedHandoffOrdinal is the 1-based position (among all HandoffPlugin calls
    // observed) of the last handoff that the state machine actually consumed via a fired
    // transition (sequential or parallel — see StateMachineSelectionStrategy). It is
    // compared against the same count taken over `original` rather than against a list
    // index, because `original` (AgentMessage) and the live ChatMessage history the
    // ordinal was recorded against are different lists with different lengths. If the
    // last handoff in `original` is at or before that ordinal, the state machine already
    // moved on, and keeping it risks it spuriously re-matching a transition in whatever
    // state the machine has since reached.
    private static void TryPinLastRoutingSignal(
        List<AgentMessage> retained,
        IReadOnlyList<AgentMessage> original,
        int lastConsumedHandoffOrdinal)
    {
        int last = -1;
        int handoffOrdinal = 0;
        for (int i = 0; i < original.Count; i++)
        {
            var m = original[i];
            if (m.Role == MessageRole.Assistant && OrchestratorHelpers.IsHandoff(m))
            {
                handoffOrdinal++;
                last = i;
            }
        }
        if (last < 0 || handoffOrdinal <= lastConsumedHandoffOrdinal) return;

        var agent = original[last].AgentName;
        var start = last;
        while (start > 0 && !original[start - 1].IsCompactionSummary
               && !(original[start - 1].Role == MessageRole.Assistant
                    && !string.Equals(original[start - 1].AgentName, agent, StringComparison.OrdinalIgnoreCase)))
            start--;

        var dropped = original.Skip(start).Take(last - start + 1)
            .Where(m => !retained.Contains(m))
            .ToList();
        if (dropped.Count == 0) return;

        var summarized = retained.Count > 0 && retained[0].IsCompactionSummary;
        var head = 0;
        while (head < retained.Count && retained[head].IsCompactionSummary) head++;
        retained.InsertRange(head, dropped.Select(m => summarized ? m with { Usage = null } : m));
    }

    private static string BuildModifiedFilesNote(List<AgentMessage> messages)
    {
        var files = new List<string>();
        foreach (var msg in messages)
        {
            if (msg.ToolCalls is null) continue;
            foreach (var tc in msg.ToolCalls)
            {
                if (!tc.Succeeded) continue;
                if (tc.Name is "write_file" or "patch_file" &&
                    tc.ArgsSummary is { } pa &&
                    pa.StartsWith("path=", StringComparison.Ordinal))
                {
                    files.Add(pa["path=".Length..]);
                }
                else if (tc.Name is "shell_run" or "shell_run_script" &&
                         tc.ArgsSummary is { } ca &&
                         ca.StartsWith("command=", StringComparison.Ordinal) &&
                         ca.Contains("sed -i", StringComparison.Ordinal))
                {
                    files.Add($"(sed edit) {ca["command=".Length..]}");
                }
            }
        }
        return files.Count > 0
            ? "\n\nFILES MODIFIED IN THIS SESSION (before compaction):\n" +
              string.Join("\n", files.Distinct().Select(f => $"  - {f}")) +
              "\n\nThese changes are already on disk. Use shell_run('git diff') or shell_run('git status') to verify current state."
            : string.Empty;
    }

    private static string TrimTo(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
