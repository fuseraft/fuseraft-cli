using System.ClientModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;
using Spectre.Console;
using fuseraft.Cli.Display;
using fuseraft.Cli.Tui;
using fuseraft.Core;
using fuseraft.Core.Images;
using fuseraft.Core.Models;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.Mcp;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// Drives the REPL's input loop (<see cref="RunAsync"/>/<see cref="RunLoopAsync"/>) and turn
/// execution (<see cref="ExecuteAsync"/>). Every method here is stateless — mutable session
/// state lives entirely in the explicit <see cref="ReplSessionContext"/> parameter, per that
/// class's own design note.
///
/// <para>
/// <b>Collaborators</b> (both in <c>fuseraft.Cli.Commands.Repl</c>): terminal-presentation
/// utilities (spinner, drip-print, ANSI stripping — also reused by subagent REPL commands)
/// are owned by <see cref="ReplConsole"/>. Plan-capture and step-verification processing is
/// owned by <see cref="ReplTurnOutcome"/>. <see cref="ExecuteAsync"/>'s own retry/streaming
/// core is <see cref="StreamTurnResponseAsync"/>, a same-class extraction (not a separate
/// collaborator, since it closes tightly over per-turn accumulator state) mirroring
/// <c>SessionRunner</c>'s named-exception-handler pattern.
/// </para>
/// </summary>
internal static class ReplTurn
{
    internal const int StepIterationLimit = 5;

    // Leading text of the canned user-role messages ExecuteAsync injects for its self-correction
    // rounds. They land in ctx.History like real input, and nothing marks them as internal once
    // the history round-trips through a session snapshot, so ReplReplay recognises them by these
    // prefixes to keep them out of a resumed session's replayed turns.
    internal const string EmptyReplyCorrectionPrefix   = "Your last reply was empty or contained internal tool-call text.";
    internal const string NoWriteToolCorrectionPrefix  = "You described changes above but did not call any write tool.";
    internal const string NoDenialCorrectionPrefix     = "You said an action was blocked, but no tool call was blocked or denied this turn.";
    internal const string CriticRejectedCorrectionPrefix = "A critic reviewed ";
    internal const string TodoOpenCorrectionPrefix     = "Your todo list still has ";
    internal const string FailureLimitSummaryPrefix    = "Your tool calls were stopped because ";
    // /goal's follow-up and resume messages (see ReplGoal) are internal in the same sense.

    internal static bool IsInternalCorrectionMessage(string text) =>
        text.StartsWith(EmptyReplyCorrectionPrefix,    StringComparison.Ordinal) ||
        text.StartsWith(NoWriteToolCorrectionPrefix,   StringComparison.Ordinal) ||
        text.StartsWith(NoDenialCorrectionPrefix,      StringComparison.Ordinal) ||
        text.StartsWith(CriticRejectedCorrectionPrefix, StringComparison.Ordinal) ||
        text.StartsWith(TodoOpenCorrectionPrefix,      StringComparison.Ordinal) ||
        text.StartsWith(FailureLimitSummaryPrefix,     StringComparison.Ordinal) ||
        text.StartsWith(ReplGoal.FollowUpPrefix,       StringComparison.Ordinal) ||
        text.StartsWith(ReplGoal.ResumePrefix,         StringComparison.Ordinal);

    // Closes the history of a turn that ended before the model gave its final answer — stopped by
    // one of its guards (see stoppedEarly in ExecuteAsync), cancelled, or failed. The reason is
    // part of the note because the model can't see the terminal warning: told nothing, it guesses,
    // and in a live session told the user a budget stop was "the user interrupted".
    internal const string StoppedEarlyNotePrefix = "[Turn stopped before a final answer";

    internal static string StoppedEarlyNote(string reason) =>
        $"{StoppedEarlyNotePrefix}: {reason}. The tool calls above are the work done so far.]";

    // Adds the note as the turn's closing assistant message, or onto that message when the turn
    // already ended on plain assistant text, so the history never gets two assistant messages in
    // a row.
    internal static void AppendStoppedEarlyNote(List<ChatMessage> history, string reason)
    {
        var note = StoppedEarlyNote(reason);
        if (history.Count > 0 && history[^1] is { Role: var role } last && role == ChatRole.Assistant &&
            !last.Contents.OfType<FunctionCallContent>().Any())
            last.Contents.Add(new TextContent("\n\n" + note));
        else
            history.Add(new ChatMessage(ChatRole.Assistant, note));
    }

    // Tool-call round-trip cap for free-form turns (ctx.Client). Named so
    // ReplFactory.BuildClient's default and the hit-cap check below can't drift apart.
    //
    // Effectively unbounded: MaxConsecutiveToolFailures below is what actually catches a
    // turn that's stuck. Both Cline (MistakeTracker, resets on any success) and Codex
    // (guardian consecutive-denial cap) stop on a short streak of consecutive failures
    // rather than a flat round count, precisely because a long chain of *successful* tool
    // calls — a big scaffold-and-test task, say — shouldn't trip an arbitrary ceiling. This
    // was previously a flat 50 (raised from 20 for the same reason), but any fixed ceiling
    // still fires on long, entirely legitimate turns, so it's now a sentinel rather than a
    // real cap. Kept as a named constant rather than removed outright because
    // FunctionInvokingChatClient.MaximumIterationsPerRequest has no "no limit" value of its
    // own — the framework's own un-set default is 40, not unlimited (see
    // AgentMiddlewareBuilder) — so this is what keeps this REPL client's cap out of the way.
    internal const int ChatIterationLimit = int.MaxValue;

    // Stop the round-trip loop after this many rounds in a row in which every tool call failed —
    // the unit Cline's MistakeTracker uses (a round with failures and no success counts once, and
    // any success resets it; see sdk/packages/core/src/runtime/safety/mistake-tracker.ts). Counting
    // each failing result instead stopped a model that made three calls at once in a single round,
    // and one trying three different queries that a server refused. Failures are read from the
    // results (see IsToolFailure below) rather than left to
    // FunctionInvokingChatClient.MaximumConsecutiveErrorsPerRequest, which only ever sees a
    // hard .NET exception during invocation — most tool failures in this codebase are business-
    // logic failures a plugin catches and returns as a normal string (see PluginResult in
    // ProcessHelper.cs), which the SDK's own counter never observes. As in Cline, someone at the
    // REPL is asked whether to keep going (see KeepGoingAfterFailuresAsync); an unattended turn
    // stops, then gets one reply without tools to say what went wrong.
    // Default — overridable through the global config (repl.maxConsecutiveToolFailures; see ReplLimits).
    internal const int MaxConsecutiveToolFailures = 3;

    // Stop the round-trip loop after this many *consecutive* tool calls with the same name and
    // arguments — a model stuck re-running one call verbatim (e.g. re-reading the same file
    // forever) produces no failure signal at all, since each call can "succeed" every time, so
    // MaxConsecutiveToolFailures above never engages for this failure mode, and neither would
    // ChatIterationLimit even when it was a real flat cap. Mirrors Cline's LoopDetectionTracker
    // hard-escalation threshold (5 identical calls — see
    // sdk/packages/core/src/runtime/safety/loop-detection.ts), minus its softer 3-call warning
    // tier: Cline's tracker can nudge the model between rounds because it owns its runtime loop
    // outright (a `beforeTool` hook); this REPL's round loop lives inside
    // FunctionInvokingChatClient, so — like the failure cutoff above — the earliest this can
    // react is to stop enumerating once the Nth identical call itself streams in, with no
    // earlier soft-warning point available to hook into.
    // Default — overridable through the global config (repl.maxIdenticalToolCalls; see ReplLimits).
    internal const int MaxConsecutiveIdenticalToolCalls = 5;

    // Soft counterpart to MaxConsecutiveIdenticalToolCalls, mirroring Cline's
    // LoopDetectionTracker softThreshold exactly (3). Unlike the hard cutoff above, this one
    // *is* implementable as a genuine mid-turn nudge — see ReplToolLoopGuard, which uses
    // FunctionInvokingChatClient.FunctionInvoker (verified empirically: appending to
    // FunctionInvocationContext.Messages directly lands the nudge *between* a tool_use and its
    // own tool_result, which providers requiring strict adjacency — e.g. Anthropic — reject;
    // the safe seam is embedding the nudge text in the returned result itself, in the same
    // tool-result message). Only ReplFactory's free-form client (ctx.Client) gets this guard —
    // step turns keep their existing StepIterationLimit-bounded handling unchanged.
    // Default — overridable through the global config (repl.warnIdenticalToolCalls; see ReplLimits).
    internal const int SoftRepeatedToolCallThreshold = 3;

    // Number of automatic "todo list still incomplete" nudges (see
    // TryApplyTodoCompletionCorrectionAsync) before handing the decision to a critic subagent
    // instead of continuing to repeat the same canned nudge text. Previously this loop was
    // capped at exactly one round via the shared isCorrectionTurn flag, which meant any
    // multi-step task requiring more than one round of self-correction silently stalled and
    // needed a manual "keep going" from the user for every remaining round. It was then 5, but
    // every nudge is a whole extra turn — its own unbounded tool loop — so a model that had
    // genuinely stopped could cost five more full turns before the critic was asked.
    // Default — overridable through the global config (repl.maxTodoNudges; see ReplLimits).
    internal const int MaxTodoCorrectionRounds = 2;

    // Matches identify/locate/find-style questions about the codebase so the turn can force a
    // grounding tool call instead of letting the model answer from (possibly fabricated) memory.
    // Live-verified on grok-4.3 (2026-06-30): forcing ChatToolMode.RequireAny for a whole turn
    // does not get the model stuck — it calls a tool once, then still returns normal final text.
    private static readonly Regex ForceEvidenceQuestionPattern = new(
        @"\b(locate|identify)\b" +
        @"|\bwhere\s+(is|are|does|do)\b" +
        @"|\bwhich\s+file\b" +
        @"|\bwhat\s+file\b" +
        @"|\bfind\s+(the|where|which)\b" +
        @"|\bdoes\s+\S.*\bexist\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A sentence that ends in a question mark: one followed by space, the end, a closing quote,
    // bracket or Markdown emphasis. Not the ? of code or a URL (a?.b, ?q=).
    private static readonly Regex QuestionPattern = new(@"\?(?=[\s""'\u201D\u2019)\]*_`]|$)", RegexOptions.Compiled);

    // Whether a response ends by asking the user something, so the todo-completion correction
    // (below) doesn't push the agent past a "should I proceed?" pause just because items are still
    // open. A question is often followed by a sentence or a list of options, so the last two
    // paragraphs count, not only the last character.
    internal static bool AsksTheUser(string responseText)
    {
        var paragraphs = Regex.Split(responseText.Trim(), @"\n\s*\n");
        return paragraphs.TakeLast(2).Any(p => QuestionPattern.IsMatch(p));
    }

    // Matches a line that is (or starts with) fuseraft's own tool-result prefix — the exact
    // convention ProcessHelper.Ok/Error and PluginResult use across every plugin in the
    // codebase (see ProcessHelper.cs). A genuine natural-language answer essentially never
    // organically produces this; when it dominates a response, the model is echoing a prior
    // tool result back as the "answer" rather than actually answering (see #119) — a general,
    // provider-agnostic signal rather than matching specific historical incident strings.
    private static readonly Regex ToolResultLinePattern = new(@"^\s*-?\s*\[(OK|ERROR)\]", RegexOptions.Compiled);

    // Returns options forcing at least one tool call for this request when the input looks like
    // an identify/locate-style question and tools are actually available — never mutates the
    // shared ctx.ChatOptions instance, so the override applies to this turn only.
    private static ChatOptions? BuildRequestOptions(ChatOptions? baseOptions, string input)
    {
        if (baseOptions?.Tools is not { Count: > 0 }) return baseOptions;
        if (!ForceEvidenceQuestionPattern.IsMatch(input)) return baseOptions;

        var forced = baseOptions.Clone();
        forced.ToolMode = ChatToolMode.RequireAny;
        return forced;
    }

    // A provider's refusal of the forced tool choice BuildRequestOptions asked for, rather than of the request as a whole.
    internal static bool IsToolChoiceRejection(Exception ex) => AgentMiddlewareBuilder.IsToolChoiceRejection(ex);

    // The options for a reply that mustn't call tools. The tools stay declared, since a provider may reject a
    // history with tool calls in it when none are, and the model is told not to use them.
    internal static ChatOptions? WithoutToolCalls(ChatOptions? baseOptions)
    {
        if (baseOptions?.Tools is not { Count: > 0 }) return baseOptions;
        var options = baseOptions.Clone();
        options.ToolMode = ChatToolMode.None;
        return options;
    }

    // Whether someone can be asked at the failure limit: not a plan step (its outcome handles the stop), not
    // the VS Code bridge, and not an unattended session (--yolo, or input that isn't a terminal).
    internal static bool CanAskAtFailureLimit(ReplSessionContext ctx, bool isStepRequest) =>
        !isStepRequest && !ctx.JsonMode && !ctx.Yolo && (ReplInput.Screen is not null || !Console.IsInputRedirected);

    internal const string KeepGoingChoice     = "Keep going";
    internal const string KeepGoingNoteChoice = "Keep going, with a note for the model";
    internal const string StopChoice          = "Stop the turn";

    // Asked when a turn reaches MaxConsecutiveToolFailures, as Cline asks on its mistake limit: a model can
    // be getting somewhere (correcting a query from each error) or stuck, and the person watching can tell.
    // Keeping going restarts the count. In the full-screen REPL a note joins the turn as an interjection,
    // read before the model's next call.
    internal static async Task<bool> KeepGoingAfterFailuresAsync(
        ReplSessionContext ctx, int rounds, string? lastFailure, bool canAddNote, CancellationToken ct)
    {
        using var _ = ReplConsole.SuspendSpinner();
        var last = lastFailure?.Trim().ReplaceLineEndings(" ");
        var question = $"{rounds} rounds of tool calls in a row failed" +
                       (string.IsNullOrEmpty(last) ? "." : $"; the last: {(last.Length > 160 ? last[..160] + "…" : last)}");

        bool keepGoing;
        if (ReplInput.Screen is not null)
        {
            var choice = await ReplInput.SelectAsync($"[yellow]{Markup.Escape(question)}[/]",
                canAddNote ? [KeepGoingChoice, KeepGoingNoteChoice, StopChoice] : [KeepGoingChoice, StopChoice], ct);
            keepGoing = choice is KeepGoingChoice or KeepGoingNoteChoice;
            if (choice is not null)
                AnsiConsole.MarkupLine($"[dim]  {Markup.Escape(choice)}[/]");
            if (choice == KeepGoingNoteChoice && ReplInput.Ask("Note for the model", allowEmpty: true) is { Length: > 0 } note)
                ctx.Interjections.Enqueue(note);
        }
        else
        {
            AnsiConsole.WriteLine();
            keepGoing = ReplInput.Confirm($"[yellow]{Markup.Escape(question)}[/] [dim]Keep going? (y/N):[/] ");
        }

        await ctx.Emitter.EmitAsync(EventTypes.ReplWarning, turn: ctx.TurnIndex, payload: new
        {
            message   = "consecutive_failure_limit_asked",
            failures  = rounds,
            keep_going = keepGoing,
        });
        return keepGoing;
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="ex"/> (or any inner exception) looks like a
    /// transient mid-stream disconnection that is worth retrying automatically — e.g. the
    /// server closed the SSE connection before the response was complete, a network hiccup
    /// reset the TCP connection, or the per-stream idle timeout fired.
    /// Auth errors, context-overflow errors, and user cancellations are <b>not</b> transient
    /// and must not be retried here.
    /// </summary>
    private static bool IsTransientStreamError(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is OperationCanceledException) return false; // user-initiated — never retry
            var msg = e.Message;
            if (msg.Contains("ResponseEnded",        StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("response ended",       StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("stream was closed",    StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("connection was reset", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("forcibly closed",      StringComparison.OrdinalIgnoreCase))
                return true;
            if (e is IOException or TimeoutException) return true;
        }
        return false;
    }

    // Share of the context budget one message may take before the user is told what it costs. A pasted 3,000-line
    // build log was a whole 200K budget on its own, resent on every request.
    internal const double LargeMessageRatio = 0.25;

    /// <summary>A warning for a message of <paramref name="chars"/> that takes a large share of the context budget, or null.</summary>
    internal static string? LargeMessageWarning(int chars, int contextTokenBudget)
    {
        var tokens = TokenEstimator.EstimateTokens(chars);
        if (contextTokenBudget <= 0 || tokens < contextTokenBudget * LargeMessageRatio) return null;
        return $"This message is about {tokens:N0} tokens, {(double)tokens / contextTokenBudget:P0} of the " +
               $"{contextTokenBudget:N0}-token context budget, and it's resent with every request. With the FileSystem " +
               "tools on, a long paste is saved to a file the model reads from instead.";
    }

    // Typed text longer than this is saved to a file the model reads from, as an oversized tool result is
    // (ToolResultArtifactStore's threshold): sent whole, it is resent with every request until compaction.
    internal const int PasteOffloadChars = 40_000;
    // How much of the start and of the end stays in the message: where the question usually is, and a log's summary.
    private const int PasteExcerptChars = 3_000;

    /// <summary>What the model gets for typed <paramref name="text"/>: the text, or for a long paste its start and end and where the rest is.</summary>
    internal static string OffloadLargePaste(ReplSessionContext ctx, string text)
    {
        if (text.Length <= PasteOffloadChars || ctx.ToolArtifactStore is not { } store
            || !ctx.GetActiveTools().Any(t => t.Name == "read_file")
            || store.Save("user_paste", "text the user sent", text) is not { } saved)
            return text;

        var lines = text.Count(c => c == '\n') + 1;
        var excerpt = ReplCommands.KeepStartAndEnd(text, PasteExcerptChars * 2, $"; the whole message is in {saved.TextPath}");
        var notice = $"Your message is long ({lines:N0} lines), so it was saved to {saved.TextPath}. The model reads the parts it needs from there.";
        if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "warning", text = notice });
        else AnsiConsole.MarkupLine($"[dim]  ↳ {Markup.Escape(notice)}[/]");

        return $"[This message is {lines:N0} lines ({text.Length:N0} characters), too long to include whole, so it was saved to " +
               $"{saved.TextPath}. Its start and end are below. Read the rest with read_file (startLine/maxLines) or search it " +
               "with grep_file; don't ask the user to paste it again.]\n\n" + excerpt;
    }

    /// <summary>The user message for a turn: plain text, or text followed by its image attachments.</summary>
    internal static ChatMessage BuildUserMessage(string input, IReadOnlyList<DataContent>? attachments, string? mentioned = null, string? typed = null)
    {
        var message = attachments is not { Count: > 0 } && mentioned is null
            ? new ChatMessage(ChatRole.User, input)
            : new ChatMessage(ChatRole.User, [new TextContent(input), .. mentioned is null ? [] : new AIContent[] { new TextContent("\n\n" + mentioned) }, .. attachments ?? []]);
        // Kept beside the message, never sent: providers don't read a message's additional properties.
        if (typed is not null) message.AdditionalProperties = new() { [ReplSerializedMessage.TypedKey] = typed };
        return message;
    }

    /// <summary>
    /// When a turn that carried images fails with a client-side rejection (or an error that names images), says
    /// so — otherwise a model that simply cannot accept images produces a bare "400 Bad Request" that points
    /// nowhere near the cause. <c>null</c> for anything else (auth, rate limits, timeouts, no images sent).
    /// </summary>
    internal static string? BuildImageRejectionHint(Exception ex, bool messageHadImages)
    {
        if (!messageHadImages) return null;

        for (var e = ex; e is not null; e = e.InnerException)
        {
            int? status = e switch
            {
                ClientResultException cre => cre.Status,
                HttpRequestException { StatusCode: { } sc } => (int)sc,
                _ => null,
            };
            var namesImages = e.Message.Contains("image", StringComparison.OrdinalIgnoreCase)
                           || e.Message.Contains("vision", StringComparison.OrdinalIgnoreCase)
                           || e.Message.Contains("multimodal", StringComparison.OrdinalIgnoreCase);
            var clientRejection = status is >= 400 and < 500 and not 401 and not 403 and not 408 and not 429;
            if (clientRejection || namesImages)
                return "This message included an image. The current model or provider may not accept images, or the " +
                       "image is too large (providers cap it at a few MB). Try /model with a vision-capable model, " +
                       "or resend without the image.";
        }
        return null;
    }

    // Minimum active tool count above which a raw, unclassified 400/413 is plausibly a
    // tool-schema or request-payload rejection rather than a genuine bad request — large
    // REPL tool surfaces (FileSystem + Shell + Search + Git + Session + Subagent, ~50+
    // schemas) are the likeliest trigger on gateways like Bedrock/LiteLLM.
    private const int LargeToolSurfaceThreshold = 20;

    /// <summary>
    /// Returns a short, plain-text hint when <paramref name="ex"/> looks like a raw HTTP
    /// 400/413 that <see cref="ProviderErrorClassifier"/> could not explain (so
    /// <see cref="FalloverChatClient"/> would not have retried or failed over on it either)
    /// and the active tool count is large enough that a tool-schema/payload rejection is a
    /// plausible cause. Returns <see langword="null"/> when no hint applies — this is a
    /// best-effort diagnostic, not a classification change.
    /// </summary>
    private static string? BuildLargeToolSurfaceHint(Exception ex, int activeToolCount)
    {
        if (activeToolCount < LargeToolSurfaceThreshold) return null;
        if (ProviderErrorClassifier.Classify(ex) != FailoverReason.None) return null;

        for (var e = ex; e is not null; e = e.InnerException)
        {
            int? status = e switch
            {
                ClientResultException cre => cre.Status,
                HttpRequestException { StatusCode: { } sc } => (int)sc,
                _ => null,
            };
            if (status is 400 or 413)
                return $"This may be a tool-schema/payload rejection from the provider — " +
                       $"{activeToolCount} tools are active this turn. Try /tools disable <category>, " +
                       $"or restart with --no-tools to isolate.";
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // REPL loop
    // -------------------------------------------------------------------------

    private static bool NoSpinner(ReplSessionContext ctx) => ctx.JsonMode || ReplConsole.NoSpinners;

    internal static async Task RunAsync(ReplSessionContext ctx, CancellationToken cancellationToken)
    {
        // The turn whose stuck commands a Ctrl+C has already killed; one more press on it quits.
        CancellationTokenSource? killedFor = null;

        Console.CancelKeyPress += OnCancelKeyPress;
        // The TUI reads Ctrl+C as a key, so it asks here instead of raising CancelKeyPress.
        if (ReplInput.Screen is { } screen)
        {
            screen.Interrupt = () =>
            {
                var c = ctx.ActiveCts;
                if (c is null) return false;
                if (c.IsCancellationRequested) ProcessHelper.KillRunning();
                else c.Cancel();
                return true;
            };
            screen.RunNow = line => ReplCommands.RunMidTurn(ctx, line);
        }
        if (ctx.StdinPump is { } pump)
            pump.RunNow = line => ReplCommands.RunMidTurn(ctx, line);
        AcceptMidTurnMessages(ctx);
        try   { await RunLoopAsync(ctx, cancellationToken); }
        finally
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
            if (ReplInput.Screen is { } s) { s.Interrupt = null; s.RunNow = null; s.Interject = null; }
            if (ctx.StdinPump is { } p) { p.RunNow = null; p.Interject = null; }
        }

        void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
        {
            var c = ctx.ActiveCts;
            if (c is not null && !c.IsCancellationRequested)
            {
                e.Cancel = true;
                c.Cancel();
            }
            else if (c is not null && (killedFor != c || ctx.JsonMode))
            {
                // Cancelled, but the turn hasn't ended: a tool that ignores cancellation is still
                // waiting on a command (on Windows, a child never sees Ctrl+C itself). Kill those
                // commands so the tool returns and the turn can end.
                e.Cancel  = true;
                killedFor = c;
                var killed = ProcessHelper.KillRunning();
                if (!ctx.JsonMode)
                    AnsiConsole.MarkupLine(killed > 0
                        ? $"\n[dim]Stopped {killed} running command{(killed == 1 ? "" : "s")}. Press Ctrl+C again to quit.[/]"
                        : "\n[dim]Still stopping. Press Ctrl+C again to quit.[/]");
            }
            else if (c is not null)
            {
                // Killing its commands didn't free the turn, so whatever holds it isn't one of
                // ours to stop. Leave e.Cancel false: Ctrl+C quits, as it would anywhere else.
                ProcessHelper.KillRunning();
            }
            else if (ctx.JsonMode)
            {
                // In VS Code mode, never let SIGINT kill the process when there is no
                // active LLM request. Acknowledge with a cancelled event so the webview
                // can re-enable the input field.
                e.Cancel = true;
                ReplJsonBridge.Emit(new { type = "cancelled" });
            }
            else
            {
                // Idle at the prompt: previously this branch did nothing, so .NET's default
                // SIGINT action killed the process outright (exit code 130) — no "Session
                // ended.", no memory extraction, no snapshot of the in-progress line. Every
                // other REPL treats Ctrl+C here as "abandon this line," not "quit," so match
                // that: suppress the default action and tell the blocked line reader to give
                // up its line instead of leaving the process to die.
                e.Cancel = true;
                ctx.LineReader.RequestCancel();
            }
        }
    }

    // A message sent while the REPL works reaches the model at its next call: after the running tool calls, or as the
    // next turn it runs before it's done starts (each turn of a /goal run, a correction).
    internal static void AcceptMidTurnMessages(ReplSessionContext ctx)
    {
        Func<string, bool> interject = text =>
        {
            ctx.Interjections.Enqueue(text);
            return true;
        };
        if (ReplInput.Screen is { } screen) screen.Interject = interject;
        if (ctx.StdinPump is { } pump) pump.Interject = interject;
    }

    private static async Task RunLoopAsync(ReplSessionContext ctx, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (ctx.ExecutionQueue.Count > 0)
            {
                var (step, total) = ctx.ExecutionQueue.Dequeue();
                var stepMsg = BuildStepMessage(step, total);
                if (ctx.RecoveryHint is not null)
                {
                    stepMsg = ctx.RecoveryHint + "\n\n" + stepMsg;
                    ctx.RecoveryHint = null;
                }
                var historyMarker = ctx.History.Count;
                var passed = await ExecuteAsync(
                    ctx,
                    stepMsg,
                    isStepRequest: true,
                    capturePlan:   false,
                    activeStep:    step,
                    cancellationToken,
                    stepTotal:     total);
                if (passed)
                {
                    if (ctx.LastStepWasInspectOnly)
                    {
                        // Inspect-only step: replace the step prompt with a compact label that
                        // embeds the actual tool outputs so the next step can reference them.
                        var labelSb = new StringBuilder(
                            $"[Step {step.Step} of {total} complete — findings below] {step.Description}");
                        if (ctx.LastStepInspectResults?.Count > 0)
                        {
                            labelSb.AppendLine("\n[Tool outputs:]");
                            foreach (var (toolName, output) in ctx.LastStepInspectResults)
                            {
                                labelSb.AppendLine($"// {toolName}:");
                                labelSb.AppendLine(
                                    output.Length > 4000 ? output[..4000] + "\n…(truncated)" : output);
                            }
                        }
                        if (ctx.History.Count > historyMarker)
                            ctx.History[historyMarker] = new ChatMessage(ChatRole.User, labelSb.ToString());
                        // Trim assistant response — raw outputs are already in the label above.
                        while (ctx.History.Count > historyMarker + 1)
                            ctx.History.RemoveAt(historyMarker + 1);
                    }
                    else
                    {
                        // Write/mutation step: trim everything and leave a compact summary so
                        // each subsequent step gets a clean, focused context.
                        while (ctx.History.Count > historyMarker)
                            ctx.History.RemoveAt(historyMarker);
                        ctx.History.Add(new ChatMessage(ChatRole.User,
                            $"[Step {step.Step} of {total} complete] {step.Description}"));
                    }
                    ctx.LastStepWasInspectOnly = false;
                    ctx.LastStepInspectResults = null;
                }
                // Checkpoint after every step so a crash mid-plan can be recovered on --resume.
                await SaveSnapshotAsync(ctx);
                continue;
            }

            var turnLabel = (ctx.TurnIndex + 1).ToString();
            var modeTags = new List<string>();
            if (ctx.SafeMode) modeTags.Add("safe");
            if (ctx.HitlMode) modeTags.Add("hitl");
            // The TUI has its own prompt, and shows what was sent once the REPL takes it.
            if (!ctx.JsonMode && ReplInput.Screen is null && ctx.Exec is null)
                AnsiConsole.Markup((modeTags.Count > 0 ? $"[dim][[{string.Join("·", modeTags)}]] {turnLabel}[/]" : $"[dim]{turnLabel}[/]") + "[bold cyan]>[/] ");

            // Runs alongside the next prompt: a title isn't worth making anyone wait.
            if (ctx.Exec is null) _ = ReplAutoTitle.MaybeStart(ctx);
            if (ctx.TitleUnsaved) await SaveSnapshotAsync(ctx);

            // Sent while the REPL was busy with something no turn read from (a command, plan steps): it starts the next turn.
            if (!ctx.Interjections.IsEmpty)
            {
                var left = new List<string>();
                while (ctx.Interjections.TryDequeue(out var text)) left.Add(text);
                if (ctx.CarriedInput is { } earlier) left.Insert(0, earlier);
                ctx.CarriedInput = string.Join("\n\n", left);
            }

            await ReportSkillChangesAsync(ctx, cancellationToken);
            foreach (var announcement in ReplBackgroundTasks.TakeAnnouncements(ctx))
            {
                if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "info", text = announcement });
                else AnsiConsole.MarkupLine($"[cyan]●[/] {Markup.Escape(announcement)}");
            }

            string? raw;
            IReadOnlyList<DataContent> bridgeImages = [];
            var quietCommand = false;
            ctx.AwaitingInput = true;
            try
            {
                if (ctx.Exec is { } exec)
                {
                    if (exec.Sent) break;
                    exec.Sent = true;
                    raw = exec.Task;
                    if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "turn_start", text = raw });
                }
                else if (ReplInput.Screen is { } screen)
                {
                    var shownStatus = BuildStatus(ctx, modeTags);
                    screen.Status(shownStatus);
                    ShowCustomStatus(ctx, shownStatus, screen.Status);
                    if (ctx.CarriedInput is { } carried)
                    {
                        ctx.CarriedInput = null;
                        AnsiConsole.MarkupLine("[dim]  (the turn ended before reading your message, so it starts the next one)[/]");
                        raw = carried;
                    }
                    else
                        raw = await screen.ReadAsync(cancellationToken);
                }
                else if (ctx.JsonMode)
                {
                    if (ctx.CarriedInput is { } carried)
                    {
                        // The panel already shows what was sent; it only needs to know a turn is starting.
                        ctx.CarriedInput = null;
                        ReplJsonBridge.Emit(new { type = "turn_start", text = carried });
                        raw = carried;
                    }
                    else
                    {
                        // The panel takes this as the REPL being ready for its next message.
                        var bridgeStatus = BuildStatus(ctx, modeTags);
                        ReplJsonBridge.Emit(StatusEvent(bridgeStatus));
                        ShowCustomStatus(ctx, bridgeStatus, s => ReplJsonBridge.Emit(StatusEvent(s)));
                        var msg = await ctx.StdinPump!.ReadMessageAsync();
                        raw = msg?.Text;
                        quietCommand = msg?.Quiet == true;
                        if (msg is not null)
                        {
                            ReplImages.ReportErrors(ctx, msg.Errors);
                            bridgeImages = msg.Images;
                        }
                    }
                }
                else raw = ctx.LineReader.ReadLine();
            }
            catch (OperationCanceledException) { break; }
            finally { ctx.AwaitingInput = false; }

            if (raw is null) break;

            raw = raw.Trim();
            // A picture with no words is still a message.
            if (raw.Length == 0 && bridgeImages.Count > 0)
                raw = bridgeImages.Count == 1 ? "Describe this image." : "Describe these images.";
            if (string.IsNullOrEmpty(raw)) continue;

            if (raw.StartsWith('/'))
            {
                var parts   = raw.Split(' ', 2, StringSplitOptions.TrimEntries);
                var command = parts[0].ToLowerInvariant();
                var arg     = parts.Length > 1 ? parts[1] : string.Empty;

                CommandResult result;
                if (ctx.JsonMode)
                {
                    // In JSON mode stdout must be a clean JSONL stream, so we
                    // redirect both Console.Out and AnsiConsole to a StringWriter
                    // while the command runs, then emit the captured text as a
                    // token event so the webview can render it.
                    using var capture    = new StringWriter();
                    var savedOut         = Console.Out;
                    var savedAnsiConsole = AnsiConsole.Console;
                    Console.SetOut(capture);
                    AnsiConsole.Console  = AnsiConsole.Create(new AnsiConsoleSettings
                    {
                        Out         = new AnsiConsoleOutput(capture),
                        ColorSystem = ColorSystemSupport.NoColors,
                        Ansi        = AnsiSupport.No,
                    });
                    try
                    {
                        result = await ReplCommands.HandleAsync(ctx, command, arg, cancellationToken);
                    }
                    finally
                    {
                        Console.SetOut(savedOut);
                        AnsiConsole.Console = savedAnsiConsole;
                        var captured = ReplConsole.StripAnsi(capture.ToString()).Trim();
                        if (!string.IsNullOrWhiteSpace(captured) && !quietCommand)
                            ReplJsonBridge.Emit(new { type = "token", text = captured });
                    }
                }
                else
                {
                    result = await ReplCommands.HandleAsync(ctx, command, arg, cancellationToken);
                    AnsiConsole.WriteLine();
                }

                if (result.Outcome == CommandOutcome.Exit) break;
                if (result.Outcome == CommandOutcome.Continue)
                {
                    if (ctx.JsonMode)
                        ReplJsonBridge.Emit(new { type = "message_end", turnIndex = ctx.TurnIndex, toolCalls = Array.Empty<string>() });
                    continue;
                }

                if (await PrepareUserTurnAsync(ctx, result.InputOverride!, cancellationToken) is not { } commandInput) continue;
                await ExecuteAsync(
                    ctx,
                    commandInput,
                    isStepRequest: false,
                    capturePlan:   result.CapturePlan,
                    activeStep:    null,
                    cancellationToken,
                    attachments:   result.Attachments);
                _ = SaveSnapshotAsync(ctx);
                continue;
            }

            if (ReplShellEscape.IsShellEscape(raw))
            {
                if (ctx.JsonMode) await ReplShellEscape.RunBridgedAsync(ctx, raw, cancellationToken);
                else
                {
                    await ReplShellEscape.RunAsync(ctx, raw, cancellationToken);
                    AnsiConsole.WriteLine();
                }
                continue;
            }

            if (raw.StartsWith('$'))
            {
                var parts = raw.Split(' ', 2, StringSplitOptions.TrimEntries);
                var slug  = parts[0][1..]; // strip '$'
                var args  = parts.Length > 1 ? parts[1] : string.Empty;

                var skill = FindSkill(ctx, slug);
                // Installed while the prompt was open.
                if (skill is null && await ctx.RefreshSkillsAsync(cancellationToken))
                    skill = FindSkill(ctx, slug);
                if (skill is null)
                {
                    var available = ctx.Skills.Count > 0
                        ? $"Available: {string.Join(", ", ctx.Skills.Select(s => s.Frontmatter.Name).Take(10))}"
                        : "No skills are loaded in this session.";
                    var errMsg = UnknownSkillMessage(slug, ctx.Skills.Select(s => s.Frontmatter.Name), available);
                    if (ctx.JsonMode)
                        ReplJsonBridge.Emit(new { type = "error", text = errMsg });
                    else
                        AnsiConsole.MarkupLine($"[red]{Markup.Escape(errMsg)}[/]");
                    continue;
                }

                var turn = await BuildSkillTurnAsync(ctx, skill, args, bridgeImages, cancellationToken);
                if (await PrepareUserTurnAsync(ctx, turn.Input, cancellationToken) is not { } skillInput) continue;
                var growthFrom = ctx.EstimateTokens();
                await ExecuteAsync(
                    ctx, skillInput,
                    isStepRequest: false, capturePlan: false, activeStep: null,
                    cancellationToken, attachments: turn.Attachments, mentioned: turn.Mentioned,
                    typed: string.IsNullOrEmpty(args) ? $"${skill.Frontmatter.Name}" : $"${skill.Frontmatter.Name} {args}");
                ctx.LastTurnGrowth = Math.Max(0, ctx.EstimateTokens() - growthFrom);
                _ = SaveSnapshotAsync(ctx);
                continue;
            }

            if (raw.Equals("exit", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("quit", StringComparison.OrdinalIgnoreCase))
                break;

            // `@shot.png` mentions attach the image; anything that merely looks like a mention is left alone.
            var inline = ImageAttachments.ExtractInlineReferences(raw, ctx.Cwd);
            ReplImages.ReportErrors(ctx, inline.Errors);
            ReplImages.Announce(ctx, inline.Images);
            var all = bridgeImages.Count == 0 ? inline.Images : [.. bridgeImages, .. inline.Images];

            // A goal paused on a question: this message is the answer, so it continues the goal
            // (and is audited) rather than starting a free-standing turn that would strand it.
            if (ctx.LastGoal is { AwaitsReply: true } paused)
            {
                await ReplCommands.ContinuePausedGoalAsync(ctx, paused, raw, all, cancellationToken);
                if (ctx.JsonMode)
                    ReplJsonBridge.Emit(new { type = "message_end", turnIndex = ctx.TurnIndex, toolCalls = Array.Empty<string>() });
                continue;
            }

            if (await PrepareUserTurnAsync(ctx, raw, cancellationToken) is not { } prepared) continue;
            var mentioned = await AttachMentionsAsync(ctx, raw, cancellationToken);
            var before = ctx.EstimateTokens();
            await ExecuteAsync(
                ctx, prepared,
                isStepRequest: false, capturePlan: false, activeStep: null,
                cancellationToken, attachments: all, mentioned: mentioned);
            ctx.LastTurnGrowth = Math.Max(0, ctx.EstimateTokens() - before);
            _ = SaveSnapshotAsync(ctx);
        }
    }

    /// <summary>
    /// Runs the userPromptSubmit hooks on a message about to become a turn, and adds what they and a sessionStart hook
    /// printed. Null when a hook blocked it, after telling the user why.
    /// </summary>
    internal static async Task<string?> PrepareUserTurnAsync(ReplSessionContext ctx, string input, CancellationToken cancellationToken)
    {
        if (ctx.PendingReview is { } review)
        {
            ctx.PendingReview = null;
            input = $"<review>\n{review}\n</review>\n\n{input}";
        }
        if (ctx.Hooks is not { } hooks) return input;
        var decision = await hooks.UserPromptSubmittedAsync(input, cancellationToken);
        if (decision.BlockedBy is { } hook)
        {
            var text = $"Your userPromptSubmit hook ({hook}) blocked this message" + (string.IsNullOrEmpty(decision.Reason) ? "." : $": {decision.Reason}");
            if (ctx.JsonMode)
            {
                ReplJsonBridge.Emit(new { type = "warning", text });
                ReplJsonBridge.Emit(new { type = "message_end", turnIndex = ctx.TurnIndex, toolCalls = Array.Empty<string>() });
            }
            else AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(text)}[/]");
            if (ctx.Exec is { } exec) { exec.Failed = true; exec.Error = text; }
            return null;
        }
        var context = string.Join("\n\n", new[] { ctx.PendingHookContext, decision.Context }.Where(c => !string.IsNullOrWhiteSpace(c)));
        ctx.PendingHookContext = null;
        return context.Length == 0 ? input : $"{input}\n\n<hook-context>\n{context}\n</hook-context>";
    }

    // What the user sent mid-turn since the turn last looked, as one message, with any files it names with @.
    static async Task<string?> TakeInterjectionsAsync(ReplSessionContext ctx, CancellationToken ct)
    {
        var texts = new List<string>();
        while (ctx.Interjections.TryDequeue(out var text)) texts.Add(text);
        if (texts.Count == 0) return null;
        if (ctx.JsonMode)
            ReplJsonBridge.Emit(new { type = "interjection", status = "joined", count = texts.Count });
        var typed = string.Join("\n\n", texts);
        await ctx.Emitter.EmitAsync(EventTypes.UserInput, turn: ctx.TurnIndex, payload: new { content = typed, images = 0, interjection = true });
        return await AttachMentionsAsync(ctx, typed, ct) is { } mentioned ? typed + "\n\n" + mentioned : typed;
    }

    // What an earlier turn of this busy stretch left unread (already reported as carried) and what was sent since.
    static async Task<string?> TakeHeldInputAsync(ReplSessionContext ctx, CancellationToken ct)
    {
        var carried = ctx.CarriedInput;
        ctx.CarriedInput = null;
        var joined = await TakeInterjectionsAsync(ctx, ct);
        if (carried is null) return joined;
        await ctx.Emitter.EmitAsync(EventTypes.UserInput, turn: ctx.TurnIndex, payload: new { content = carried, images = 0, interjection = true });
        var withMentions = await AttachMentionsAsync(ctx, carried, ct) is { } mentioned ? carried + "\n\n" + mentioned : carried;
        return joined is null ? withMentions : withMentions + "\n\n" + joined;
    }

    /// <summary>
    /// A <c>$skill args</c> turn: the skill with its placeholders filled from the user's words, or the words after it when
    /// nothing took them (as Claude Code does), with what they name with @ attached like any message's.
    /// </summary>
    internal static async Task<(string Input, IReadOnlyList<DataContent> Attachments, string? Mentioned)> BuildSkillTurnAsync(
        ReplSessionContext ctx, Microsoft.Agents.AI.AgentSkill skill, string args, IReadOnlyList<DataContent> bridgeImages, CancellationToken ct)
    {
        var content = await skill.GetContentAsync(ct);
        var input = fuseraft.Core.Skills.SkillArguments.Expand(content, args, ReplSkillHints.SpecOf(skill));

        // Only the user's words: a skill body can hold @ that isn't a mention, such as git's @{upstream}.
        var inline = ImageAttachments.ExtractInlineReferences(args, ctx.Cwd);
        ReplImages.ReportErrors(ctx, inline.Errors);
        ReplImages.Announce(ctx, inline.Images);
        IReadOnlyList<DataContent> images = bridgeImages.Count == 0 ? inline.Images : [.. bridgeImages, .. inline.Images];
        var mentioned = args.Length == 0 ? null : await AttachMentionsAsync(ctx, args, ct);
        return (input, images, mentioned);
    }

    // The files and directories the message names with @, read through the session's tools, and what was attached.
    internal static Task<string?> AttachMentionsAsync(ReplSessionContext ctx, string text, CancellationToken ct) =>
        ReplMentions.AttachAsync(text, ctx.Cwd, ctx.GetActiveTools(), (what, ok) =>
        {
            if (ctx.JsonMode) return;
            AnsiConsole.MarkupLine(ok ? $"[dim]  + attached {Markup.Escape(what)}[/]" : $"[yellow]  {Markup.Escape(what)}[/]");
        }, ct);

    // The VS Code panel's status line, from the same numbers as the TUI's.
    internal static object StatusEvent(ReplStatus status) => new
    {
        type    = "status",
        model   = status.Model,
        turn    = status.Turn,
        context = Math.Round(status.Context, 4),
        level   = status.Level.ToString().ToLowerInvariant(),
        modes   = status.Modes,
        input   = status.Input,
        output  = status.Output,
        cached  = status.Cached,
        costUsd = status.CostUsd,
        custom  = status.Custom,
    };

    // Runs repl.statusLine in the background and shows its line once it answers, unless the next prompt came first.
    private static int _statusGeneration;
    private static void ShowCustomStatus(ReplSessionContext ctx, ReplStatus status, Action<ReplStatus> show)
    {
        if (ctx.UserCfg?.Repl?.StatusLine is not { Count: > 0 } command) return;
        var generation = Interlocked.Increment(ref _statusGeneration);
        var json = ReplStatusLine.Payload(status, ctx.Cwd, ctx.SessionId);
        _ = Task.Run(async () =>
        {
            if (await ReplStatusLine.RunAsync(command, json, ctx.Cwd, CancellationToken.None) is { } line
                && Volatile.Read(ref _statusGeneration) == generation)
                show(status with { Custom = line });
        });
    }

    // The TUI's status line: the model, the turn, how full the context is (and how near auto-compaction), and the modes.
    /// <summary>What a <c>$name</c> that matches no skill answers: the closest skill when one is near, else the ones there are.</summary>
    internal static string UnknownSkillMessage(string slug, IEnumerable<string> skillNames, string available) =>
        string.IsNullOrEmpty(slug) ? $"Usage: $<skill-name> [args]. {available}"
        : fuseraft.Core.NearMiss.Suggest(slug, skillNames) is { } near ? $"Skill '{slug}' not found. Did you mean ${near}?"
        : $"Skill '{slug}' not found. {available}";

    private static Microsoft.Agents.AI.AgentSkill? FindSkill(ReplSessionContext ctx, string slug) =>
        ctx.Skills.FirstOrDefault(s => string.Equals(s.Frontmatter.Name, slug, StringComparison.OrdinalIgnoreCase));

    /// <summary>Before each prompt and turn: scans the skill folders again if one changed, and tells the user what did.</summary>
    internal static async Task ReportSkillChangesAsync(ReplSessionContext ctx, CancellationToken cancellationToken)
    {
        if (ctx.SkillLibrary is not { } library) return;
        await ctx.RefreshSkillsAsync(cancellationToken);
        var changes = library.TakeUserChanges();
        if (!changes.Any) return;
        var line = ReplSkillLibrary.UserLine(changes);
        if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "info", text = line });
        else AnsiConsole.MarkupLine($"[dim]{Markup.Escape(line)}[/]");
    }

    internal static ReplStatus BuildStatus(ReplSessionContext ctx, IReadOnlyList<string> modeTags)
    {
        var tokens  = ctx.EstimateTokens();
        var budget  = Math.Max(1, ctx.ContextTokenBudget);
        var trigger = budget * ctx.Limits.AutoCompactThreshold;
        var level   = tokens > trigger ? ContextLevel.Compacting
                    : tokens + ctx.LastTurnGrowth > trigger ? ContextLevel.Near
                    : ContextLevel.Clear;
        return new ReplStatus(ctx.ModelId, ctx.TurnIndex + 1, (double)tokens / budget, level, modeTags,
            ctx.CumulativeInputTokens, ctx.CumulativeOutputTokens, ctx.CumulativeCacheReadTokens, ctx.CumulativeCostUsd);
    }

    internal static async Task SaveSnapshotAsync(ReplSessionContext ctx)
    {
        if (!ctx.SaveChats) return;
        await SnapshotGate.WaitAsync();
        try
        {
            var snap = ReplSessionSnapshot.Capture(
                ctx.SessionId, ctx.ModelId, ctx.Cwd,
                ctx.TurnIndex, ctx.History, ctx.StartedAt,
                currentPlan:     ctx.CurrentPlan,
                executionQueue:  ctx.ExecutionQueue.Count > 0
                                 ? [.. ctx.ExecutionQueue.Select(x => new PlanStepEntry(x.Step, x.Total))]
                                 : null,
                haltedAt:        ctx.HaltedAt is null ? null
                                 : new PlanStepEntry(ctx.HaltedAt.Value.Step, ctx.HaltedAt.Value.Total),
                haltedRemaining: ctx.HaltedRemaining.Count > 0
                                 ? [.. ctx.HaltedRemaining.Select(x => new PlanStepEntry(x.Step, x.Total))]
                                 : null,
                haltedToolCalls: ctx.HaltedToolCalls.Count > 0
                                 ? [.. ctx.HaltedToolCalls]
                                 : null,
                recoveryHint:    ctx.RecoveryHint,
                todoItems:       ctx.Todo?.Snapshot() is { Count: > 0 } todoItems
                                 ? [.. todoItems]
                                 : null,
                goal:            ctx.LastGoal?.ToSaved(),
                lastExtractedTurnIndex: ctx.LastExtractedTurnIndex >= 0 ? ctx.LastExtractedTurnIndex : null,
                title:           ctx.Title,
                autoTitle:       ctx.AutoTitle,
                bot:             ctx.Bot,
                profile:         ctx.Profile);
            await ReplSessionSnapshot.SaveAsync(snap);
            ctx.TitleUnsaved = false;
            if (ctx.UserCfg?.Repl?.PersistReasoning != false)
                ReplReasoningStore.Record(ctx.SessionId, ctx.ModelId, ctx.History);
        }
        catch { }
        finally { SnapshotGate.Release(); }
    }

    // A generated title can be saved from a background task while the REPL loop saves too.
    private static readonly SemaphoreSlim SnapshotGate = new(1, 1);

    // -------------------------------------------------------------------------
    // Turn execution
    // -------------------------------------------------------------------------

    internal static async Task<bool> ExecuteAsync(
        ReplSessionContext ctx,
        string input,
        bool isStepRequest,
        bool capturePlan,
        PlanStep? activeStep,
        CancellationToken cancellationToken,
        int stepTotal = 0,
        bool isCorrectionTurn = false,
        string? originalInput = null,
        int todoCorrectionRound = 0,
        int todoCriticRound = 0,
        bool emptyResponseRetried = false,
        IReadOnlyList<DataContent>? attachments = null,
        string? mentioned = null,
        bool toolsOff = false,
        string? typed = null)
    {
        // Every request this turn makes, its subagents' included, names the session (see SessionAffinityHandler).
        fuseraft.Infrastructure.Context.RequestSession.Id.Value = ctx.SessionId;

        // Before anything copies the request (history, the event log, the todo critic): a long paste becomes its excerpt.
        if (originalInput is null && !isStepRequest)
            input = OffloadLargePaste(ctx, input);

        // The true original user request, preserved across every level of recursive
        // self-correction below — `input` itself becomes the injected correction text on
        // recursive calls, but the todo-critic escalation needs the real task, not the last
        // canned nudge.
        var rootInput = originalInput ?? input;
        // A new user request (not one of this request's own correction turns): todo items written
        // before this point belong to an earlier request and are no reason to nudge.
        if (originalInput is null)
            ctx.TodoVersionAtRequestStart = ctx.Todo?.Version ?? 0;

        if (originalInput is null && !isStepRequest && !capturePlan)
            await CompactWhileColdAsync(ctx, cancellationToken);

        ctx.BeginTurn();
        ctx.Emitter.SetTurn(ctx.TurnIndex);
        // Image bytes never go into the event log — only how many were attached.
        await ctx.Emitter.EmitAsync(EventTypes.UserInput, turn: ctx.TurnIndex,
            payload: typed is null
                ? new { content = input, images = attachments?.Count ?? 0 }
                : (object)new { content = input, images = attachments?.Count ?? 0, typed });
        ctx.History.Add(BuildUserMessage(input, attachments, mentioned, typed));
        if (originalInput is null && !isStepRequest
            && LargeMessageWarning(input.Length + (mentioned?.Length ?? 0), ctx.ContextTokenBudget) is { } large)
        {
            if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "warning", text = large });
            else AnsiConsole.MarkupLine($"[dim yellow]  ⚠ {Markup.Escape(large)}[/]");
            await ctx.Emitter.EmitAsync(EventTypes.ReplWarning, turn: ctx.TurnIndex, payload: new { message = "large_message" });
        }
        // Files the model has seen that changed while it waited (an edit in the user's editor, say), before it answers from its copy.
        if (FileLedger.Shared.Sweep() is { Count: > 0 } changed)
            ctx.History.Add(new ChatMessage(ChatRole.User, FileChangeNotice.Build(changed, during: null)));
        // Skills installed, edited or removed since the model last heard: at the end, so the cached prefix stays.
        if (originalInput is null && ctx.SkillLibrary is { } skills)
        {
            await ReportSkillChangesAsync(ctx, cancellationToken);
            if (skills.TakeModelNotice() is { } skillNotice)
                ctx.History.Add(new ChatMessage(ChatRole.User, skillNotice));
        }
        if (attachments is { Count: > 0 })
        {
            var dropped = ImageAttachments.StripOlderImages(ctx.History);
            if (dropped > 0 && !ctx.JsonMode)
                AnsiConsole.MarkupLine(
                    $"[dim]  ({dropped} older image{(dropped == 1 ? "" : "s")} dropped from context — only the last {ImageAttachments.KeepRecentImages} stay attached)[/]");
        }
        // What the user sent while the REPL was busy that no turn has read yet: this turn's first model call takes it.
        if (!isStepRequest && await TakeHeldInputAsync(ctx, cancellationToken) is { } held)
            ctx.History.Add(new ChatMessage(ChatRole.User, OffloadLargePaste(ctx, held)));
        await ctx.Emitter.EmitAsync(EventTypes.TurnStart, turn: ctx.TurnIndex, payload: new { is_step = isStepRequest, is_correction = isCorrectionTurn });

        // Preserve the user's input before the LLM call so a crash mid-turn still
        // leaves a recoverable snapshot with the typed text.
        if (!isStepRequest)
            _ = SaveSnapshotAsync(ctx);

        var turnStart = DateTime.UtcNow;
        var historyAtStart = ctx.History.Count;
        var stream = await StreamTurnResponseAsync(ctx, input, isStepRequest, capturePlan, turnStart, cancellationToken, toolsOff);
        if (!stream.Success)
        {
            // A plan step whose turn was cancelled or hit an unrecoverable streaming error
            // never reaches HandleStepResult below, so without this the queue-drain loop in
            // RunLoopAsync would just lose the rest of the plan with no HaltedAt set for
            // /resume or /recover to act on.
            if (isStepRequest && activeStep is not null)
                ReplTurnOutcome.HaltStepOnStreamFailure(ctx, activeStep, stepTotal, stream.ToolCallsThisTurn);
            if (ctx.Exec is { } failedExec) failedExec.Failed = true;
            return false;
        }

        var responseText      = stream.ResponseText;
        var toolCallsThisTurn = stream.ToolCallsThisTurn;
        var fileChanges       = stream.FileChanges;
        var toolRounds        = stream.ToolRounds;
        var capturedResults   = stream.CapturedResults;
        var rawUpdates        = stream.RawUpdates;
        var turnInputTokens   = stream.TurnInputTokens;
        var turnOutputTokens  = stream.TurnOutputTokens;
        var turnCacheReadTokens = stream.TurnCacheReadTokens;
        var turnUncachedInputTokens = stream.TurnUncachedInputTokens;
        var hitConsecutiveFailureLimit = stream.HitConsecutiveFailureLimit;
        var lastToolFailureDetail      = stream.LastToolFailureDetail;
        var hitRepeatedToolCallLimit   = stream.HitRepeatedToolCallLimit;
        var lastRepeatedToolCallDetail = stream.LastRepeatedToolCallDetail;
        var repeatedToolCallLimit      = stream.RepeatedToolCallLimit;
        var hitTurnTokenBudget         = stream.HitTurnTokenBudget;
        var hitRunawayOutput           = stream.HitRunawayOutput;
        // The turn was cut off by one of its own guards rather than finishing. Its tool calls and
        // results are kept even when no closing text arrived, and no correction turn follows —
        // re-prompting the model is exactly the spending the guard just stopped.
        var stoppedEarly = hitConsecutiveFailureLimit || hitRepeatedToolCallLimit || hitTurnTokenBudget || hitRunawayOutput;

        // An answer given again after nothing but bookkeeping is kept once, in the history and in the reply. A client
        // fed by the bridge has already shown both as they streamed.
        if (!stoppedEarly && RepeatedAnswer.Find(rawUpdates) is { } repeat)
        {
            DropTrailingText(rawUpdates, repeat.Length);
            rawUpdates.RemoveAll(u => !u.Contents.Any(c => c is not UsageContent));
            // The first answer reaches the reply only when it streamed apart from its tool call; when it came in the
            // same update, the repeat is the reply's only copy, so it stays.
            var trimmed = responseText.TrimEnd();
            if (trimmed.EndsWith(repeat.TrimEnd(), StringComparison.Ordinal) && trimmed[..^repeat.TrimEnd().Length].Trim().Length > 0)
                responseText = trimmed[..^repeat.TrimEnd().Length].TrimEnd();
            await ctx.Emitter.EmitAsync(EventTypes.ReplWarning, turn: ctx.TurnIndex, payload: new { message = "repeated_answer_dropped" });
        }

        responseText = SanitizeAssistantResponse(responseText, out var warningMessage);
        if (!capturePlan && responseText.Length == 0 && !stoppedEarly)
        {
            // The reply is dropped, but the tools it called have run. Keep their calls and results, so the retry below
            // and later turns know what was done: told nothing, the model ran a refused write again, and would rerun
            // a commit or a deploy the same way.
            var kept = CompletedRounds(rawUpdates);
            if (kept.Count > 0)
            {
                ctx.History.AddRange(kept);
                RepairDanglingToolCalls(ctx.History);
                AppendStoppedEarlyNote(ctx.History, "the reply after these tool calls was empty or not a user-facing answer, so it was dropped");
            }

            // Gated on its own emptyResponseRetried flag rather than the shared isCorrectionTurn
            // flag — an empty response can legitimately occur mid-way through an in-progress
            // todo-correction chain (a nudge message can provoke a bare tool call with no
            // trailing text), and that chain's own isCorrectionTurn=true must not starve this
            // retry of its one shot.
            if (!emptyResponseRetried)
            {
                const string correctionMsg =
                    EmptyReplyCorrectionPrefix + " " +
                    "Respond to the user with a concise, user-facing answer. " +
                    "If you need tools, call them first and then provide the answer in the same turn.";
                return await ExecuteAsync(
                    ctx, correctionMsg,
                    isStepRequest: false, capturePlan: false, activeStep: null,
                    cancellationToken, isCorrectionTurn: true,
                    originalInput: rootInput, todoCorrectionRound: todoCorrectionRound,
                    todoCriticRound: todoCriticRound, emptyResponseRetried: true);
            }

            warningMessage ??= "Model returned an empty response twice. Provide a real user-facing answer next turn.";
        }

        // The full-screen REPL showed the reply as it streamed.
        if (!capturePlan && responseText.Length > 0 && !ctx.JsonMode && ReplInput.Screen is null)
        {
            if (!Console.IsOutputRedirected)
                ReplConsole.ClearSpinnerLine();
            AnsiConsole.WriteLine();
            AnsiConsole.Write(MarkdownRenderer.Render(responseText, lead: ReplConsole.ReplyMarkup));
        }
        if (!ctx.JsonMode) AnsiConsole.WriteLine();
        if (responseText.Length > 0 || stoppedEarly)
        {
            // Append the full reconstructed transcript (assistant tool calls + tool-role
            // results, then final text) rather than just the final text — otherwise the
            // model has no record of what it actually did once this turn scrolls out of
            // view, and re-does or re-verifies work it already has evidence for.
            ctx.History.AddMessages(rawUpdates);
            RepairDanglingToolCalls(ctx.History);
            // Say why the turn stopped — and, when it stopped mid tool loop on a tool result, close
            // it with an assistant message so the history keeps its user/assistant alternation.
            if (stoppedEarly)
                AppendStoppedEarlyNote(ctx.History,
                    hitRunawayOutput           ? "its reply stopped saying anything new and kept repeating itself, so fuseraft cut it off; what came before the repetition is kept" :
                    hitTurnTokenBudget         ? $"it reached the per-turn uncached input-token budget ({ctx.Limits.MaxTurnInputTokens:N0}, repl.maxTurnInputTokens)" :
                    hitConsecutiveFailureLimit ? $"{ctx.Limits.MaxConsecutiveToolFailures} rounds of tool calls in a row failed" :
                                                 "the same tool calls kept repeating without progress");
        }
        else if (!capturePlan)
        {
            var warningText = warningMessage ?? "Model returned an empty response. Try sending your message again.";

            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "warning", text = warningText });
            else
                AnsiConsole.MarkupLine($"[dim]  ↯ {Markup.Escape(warningText)}[/]");

            await ctx.Emitter.EmitAsync(EventTypes.ReplWarning, turn: ctx.TurnIndex, payload: new
            {
                message = warningMessage is null ? "empty_response" : "invalid_response_content",
            });
        }

        if (capturePlan && responseText.Length > 0)
            ReplTurnOutcome.HandlePlanCapture(ctx, responseText);

        // Free-form/plan-capture turns run on ctx.Client (cap ChatIterationLimit); step turns
        // run on ctx.StepClient (cap StepIterationLimit) — one flag covers whichever applied.
        var hitIterationCap = toolRounds >= (isStepRequest ? StepIterationLimit : ChatIterationLimit);

        bool stepPassed = true;
        if (isStepRequest && activeStep is not null)
            stepPassed = await ReplTurnOutcome.HandleStepResult(ctx, activeStep, stepTotal, toolCallsThisTurn,
                capturedResults ?? [], hitIterationCap, hitConsecutiveFailureLimit, responseText, cancellationToken);

        var postEst = ctx.EstimateTokens();
        if (ctx.PrevTurnTokenEstimate > 0)
            ctx.TurnTokenDeltas.Add(postEst - ctx.PrevTurnTokenEstimate);
        ctx.PrevTurnTokenEstimate = postEst;

        // Compact status line after each free-form response.
        if (!ctx.JsonMode && !isStepRequest && !capturePlan && responseText.Length > 0 && !Console.IsOutputRedirected)
        {
            var elapsed    = DateTime.UtcNow - turnStart;
            var elapsedStr = elapsed.TotalSeconds >= 1 ? $" · {(int)elapsed.TotalSeconds}s" : string.Empty;
            var toolStr    = toolCallsThisTurn.Count > 0
                ? $" · {toolCallsThisTurn.Count} tool{(toolCallsThisTurn.Count == 1 ? "" : "s")}"
                : string.Empty;
            AnsiConsole.MarkupLine(
                $"[dim]  ── turn {ctx.TurnIndex + 1} · ~{postEst:N0} tok{toolStr}{elapsedStr}[/]");
            foreach (var (sigil, path) in fileChanges)
            {
                var sigilColor = sigil == 'D' ? "red" : sigil == 'A' ? "green" : "yellow";
                AnsiConsole.MarkupLine($"  [{sigilColor}]{sigil}[/] [dim]{Markup.Escape(path)}[/]");
            }
            if (ctx.Todo is not null && toolCallsThisTurn.Contains("todo_write", StringComparer.OrdinalIgnoreCase))
            {
                foreach (var item in ctx.Todo.Snapshot())
                {
                    var (glyph, color) = item.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ? ("x", "green")
                        : item.Status.Equals("in_progress", StringComparison.OrdinalIgnoreCase) ? ("~", "yellow")
                        : (" ", "dim");
                    AnsiConsole.MarkupLine($"  [{color}]{Markup.Escape($"[{glyph}]")}[/] [dim]{Markup.Escape(item.Content)}[/]");
                }
            }
        }

        if (!isStepRequest && !capturePlan && responseText.Length > 0)
            ReplTips.Show(ctx, ReplTips.AfterTurn(new ReplTips.TurnFacts(
                ChangedFiles:        fileChanges.Count > 0,
                OneOffApprovals:     ConsoleHumanApprovalService.OneOffYeses,
                PlainHitl:           ctx.HitlMode && !ctx.Hitl.AutoApproveReadOnly && ctx.Approvals?.Policy?.Active != true,
                SkillTheModelLoaded: ReplTips.SkillLoaded(ctx.History.Skip(Math.Min(historyAtStart, ctx.History.Count))),
                ToolCalls:           toolCallsThisTurn.Count), ReplTips.Seen()));

        // Tool-iteration cap warning. Step turns already get an equivalent notice via
        // HandleStepResult above; free-form and plan-capture turns run on ctx.Client, whose
        // FunctionInvokingChatClient middleware silently strips tools on the forced last
        // iteration and returns whatever text the model manages to produce — so without this,
        // a response cut off mid tool-loop looks like an ordinary complete answer.
        if (!isStepRequest && hitIterationCap && responseText.Length > 0)
        {
            await ctx.Emitter.EmitAsync(EventTypes.ReplWarning, turn: ctx.TurnIndex, payload: new
            {
                message     = "hit_iteration_cap",
                tool_rounds = toolRounds,
                limit       = ChatIterationLimit,
            });
            // "Round" here is LLM round-trips (toolRounds), not the visible tool-call badge
            // count — a round with no tool call (pure narration) still consumes the cap, so
            // toolCallsThisTurn.Count is routinely lower than ChatIterationLimit even when the
            // cap is hit. Naming it a "tool-call limit" reads as a claim about that badge
            // count, so keep the wording scoped to rounds (matches the step-turn message below).
            var capMsg = $"Hit the {ChatIterationLimit}-round limit for this turn — the response may be incomplete or cut short.";
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "warning", text = capMsg });
            else
                AnsiConsole.MarkupLine($"[dim yellow]  ⚠ {capMsg}[/]");
        }

        // Consecutive-tool-failure cutoff — mirrors Cline's MistakeTracker / Codex's guardian
        // consecutive-denial cap: the turn stopped itself after MaxConsecutiveToolFailures
        // failures in a row rather than burning through the rest of ChatIterationLimit on a
        // loop that's stuck, not making progress. Step turns get an equivalent notice via
        // HandleStepResult above.
        if (!isStepRequest && hitConsecutiveFailureLimit)
        {
            var lastTool = toolCallsThisTurn.Count > 0 ? toolCallsThisTurn[^1] : "tool";
            var snippet  = lastToolFailureDetail?.Trim();
            var detail   = string.IsNullOrEmpty(snippet) ? ""
                : $" Last failure ({lastTool}): {(snippet.Length > 200 ? snippet[..200] + "…" : snippet)}";

            await ctx.Emitter.EmitAsync(EventTypes.ReplWarning, turn: ctx.TurnIndex, payload: new
            {
                message   = "hit_consecutive_failure_limit",
                failures  = ctx.Limits.MaxConsecutiveToolFailures,
                last_tool = lastTool,
            });
            var failMsg = $"Stopped after {ctx.Limits.MaxConsecutiveToolFailures} rounds of tool calls in a row failed.{detail} " +
                          "Progress so far was kept — send a follow-up once the issue is addressed.";
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "warning", text = failMsg });
            else
                AnsiConsole.MarkupLine($"[dim yellow]  ⚠ {Markup.Escape(failMsg)}[/]");
        }

        // Repeated-identical-tool-call cutoff — mirrors Cline's LoopDetectionTracker hard
        // escalation (see MaxConsecutiveIdenticalToolCalls above): a model re-running the same
        // call verbatim produces no failure signal at all, so the consecutive-failure cutoff
        // above never engages for this failure mode, and neither would ChatIterationLimit even
        // when it was a real flat cap.
        if (!isStepRequest && hitRepeatedToolCallLimit)
        {
            await ctx.Emitter.EmitAsync(EventTypes.ReplWarning, turn: ctx.TurnIndex, payload: new
            {
                message = "hit_repeated_tool_call_limit",
                limit   = repeatedToolCallLimit,
                detail  = lastRepeatedToolCallDetail,
            });
            var repeatMsg = $"Stopped after {lastRepeatedToolCallDetail ?? $"{ctx.Limits.MaxIdenticalToolCalls} identical tool calls in a row"} " +
                            "— the model may be stuck in a loop. Progress so far was kept — send a follow-up to try a different approach.";
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "warning", text = repeatMsg });
            else
                AnsiConsole.MarkupLine($"[dim yellow]  ⚠ {Markup.Escape(repeatMsg)}[/]");
        }

        if (hitRunawayOutput)
        {
            await ctx.Emitter.EmitAsync(EventTypes.ReplWarning, turn: ctx.TurnIndex, payload: new { message = "runaway_output" });
            const string runawayMsg = "Stopped the reply: it kept repeating itself instead of finishing. What came before the repetition was kept.";
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "warning", text = runawayMsg });
            else
                AnsiConsole.MarkupLine($"[dim yellow]  ⚠ {Markup.Escape(runawayMsg)}[/]");
        }

        // Per-turn input-token budget (see ReplLimits.MaxTurnInputTokens) — the one guard that
        // also stops a turn that is making progress, just too expensively.
        if (hitTurnTokenBudget)
        {
            await ctx.Emitter.EmitAsync(EventTypes.ReplWarning, turn: ctx.TurnIndex, payload: new
            {
                message      = "hit_turn_token_budget",
                input_tokens          = turnInputTokens,
                uncached_input_tokens = turnUncachedInputTokens,
                limit                 = ctx.Limits.MaxTurnInputTokens,
            });
            var budgetMsg = $"Stopped after {turnUncachedInputTokens:N0} uncached input tokens this turn " +
                            $"(repl.maxTurnInputTokens is {ctx.Limits.MaxTurnInputTokens:N0}). " +
                            "Progress so far was kept — send a follow-up to continue.";
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "warning", text = budgetMsg });
            else
                AnsiConsole.MarkupLine($"[dim yellow]  ⚠ {Markup.Escape(budgetMsg)}[/]");
        }

        // Tracks whether either auto-compact branch below already replaced ctx.History this
        // turn, so the second branch doesn't redundantly re-compact the summary the first one
        // just produced. Unlike CompactionCoordinator's `_justCompacted` (fuseraft run), which
        // suppresses re-firing across the *next* turn, this only needs to cover the two checks
        // within a single post-turn pass — both call the same CompactHistoryAsync and can
        // legitimately both be true on one turn (a turn that pushes cumulative context past 75%
        // is very often the same turn whose own provider call needed adaptive trimming).
        var alreadyCompactedThisTurn = false;

        // One-time 75 % context check. Fires on free-form turns only (not plan steps or
        // plan-capture) so it never interrupts /execute flow. Resets after a successful
        // compaction (manual or auto) or /clear so it can fire once per "fill cycle".
        // Takes the larger of the provider-reported input count for this turn's first round
        // (LastActualContextTokens) and the estimate of the history as kept (postEst). The
        // provider count alone can't be trusted here: it measures the request *after* in-turn
        // trimming, which caps it near maxInTurnChars no matter how large ctx.History grows, so
        // on its own it never reaches the threshold and every later turn resends a history that
        // has to be re-trimmed — with the prompt-cache misses that brings — on every round.
        // With auto-compaction on, the check runs after every turn while the context is over the threshold, not once:
        // a compaction that failed (or found nothing it could fold) must be retried, or the history grows until
        // TrimHistory below drops the oldest turns, the user's request among them, without a summary.
        var autoCompactOn = ctx.UserCfg?.Repl?.AutoCompact ?? true;
        if ((!ctx.ContextWarningShown || autoCompactOn) && !isStepRequest && !capturePlan && (responseText.Length > 0 || stoppedEarly))
        {
            var isActual  = ctx.LastActualContextTokens >= postEst;
            var effective = Math.Max(ctx.LastActualContextTokens ?? 0, postEst);
            var pct       = (double)effective / ctx.ContextTokenBudget;
            if (pct >= ctx.Limits.AutoCompactThreshold)
            {
                ctx.ContextWarningShown = true;
                var autoCompact = autoCompactOn;
                await ctx.Emitter.EmitAsync(EventTypes.ContextWarning, turn: ctx.TurnIndex, payload: new
                {
                    estimated_tokens = effective,
                    is_actual        = isActual,
                    budget           = ctx.ContextTokenBudget,
                    pct              = Math.Round(pct, 3),
                    auto_compact     = autoCompact,
                });

                var autoCompacted = false;
                string? compactError = null;
                if (autoCompact)
                {
                    if (!ctx.JsonMode) AnsiConsole.Markup($"[dim]  ⚡ context is {pct:P0} full — auto-compacting…[/]");
                    (var compacted, compactError, var beforeTok, var afterTok) = await ReplCommands.CompactHistoryAsync(
                        ctx, focus: null, cancellationToken, source: "auto_compact_threshold");
                    if (!ctx.JsonMode) ReplConsole.ClearLine(60);

                    if (compacted)
                    {
                        autoCompacted = true;
                        alreadyCompactedThisTurn = true;
                        ctx.TurnIndex = 0;
                        ctx.LastExtractedTurnIndex = -1;
                        if (ctx.JsonMode)
                            ReplJsonBridge.Emit(new
                            {
                                type = "warning",
                                text = $"Context was {pct:P0} full — auto-compacted ({beforeTok:N0} → {afterTok:N0} tok).",
                            });
                        else
                            AnsiConsole.MarkupLine(
                                $"[dim yellow]  ⚡ Context was {pct:P0} full — auto-compacted[/] " +
                                $"[dim]({beforeTok:N0} → {afterTok:N0} tok)[/]");
                    }
                    else if (ctx.JsonMode)
                        ReplJsonBridge.Emit(new { type = "warning", text = $"Auto-compaction didn't run: {ReplCommands.CompactionFailureText(compactError)}." });
                    else
                    {
                        AnsiConsole.MarkupLine(
                            $"[red]  Auto-compaction didn't run:[/] {Markup.Escape(ReplCommands.CompactionFailureText(compactError))}");
                    }
                }

                // Suggesting /compact right after it found nothing to fold sends the user to a command that can't help.
                if (!autoCompacted && (!autoCompact || ReplCommands.CompactionCouldSucceedLater(compactError)))
                {
                    if (ctx.JsonMode)
                        ReplJsonBridge.Emit(new
                        {
                            type = "warning",
                            text = $"Context is {pct:P0} full. Consider /compact to summarise and free space.",
                        });
                    else
                        AnsiConsole.MarkupLine(
                            $"[dim yellow]  ⚠ Context {pct:P0} full — consider [/][bold]/compact[/]" +
                            $"[dim yellow] to summarise and free space.[/]");
                }
                else if (!autoCompacted)
                {
                    const string advice = "Older turns will be dropped to fit if it grows. /clear starts a new chat.";
                    if (ctx.JsonMode)
                        ReplJsonBridge.Emit(new { type = "warning", text = $"Context is {pct:P0} full. {advice}" });
                    else
                        AnsiConsole.MarkupLine($"[dim yellow]  ⚠ Context {pct:P0} full. {advice}[/]");
                }
            }
        }

        // Surviving that last provider call only by truncating tool-result content in-flight
        // (AgentMiddlewareBuilder's adaptive-trim retry) doesn't shrink what's persisted in
        // ctx.History — without this, the identical oversized history would be resent, untouched,
        // on the very next turn. Force a real compaction now instead, mirroring
        // CompactionCoordinator's ContextExceeded branch in the `fuseraft run` pipeline.
        //
        // Always consume the flag (even when skipping the compaction call below) so a stale hit
        // never leaks into a future turn: if the 75 %-full check above already compacted this
        // turn, ctx.History is already a small fresh summary and re-running CompactHistoryAsync
        // on it would just re-summarize that summary for no benefit — see alreadyCompactedThisTurn.
        var neededAdaptiveTrim = ctx.AdaptiveTrimTracker.ConsumeTrim(ReplFactory.ReplAgentName);
        if (neededAdaptiveTrim && !alreadyCompactedThisTurn)
        {
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new
                {
                    type = "warning",
                    text = "Needed adaptive context trimming to fit the last provider call. Compacting now.",
                });
            else
                AnsiConsole.MarkupLine(
                    "[yellow]  ⚡ Needed adaptive context trimming to fit the last provider call. " +
                    "Compacting now to fix the underlying size, not just that one call.[/]");
            var (compacted, compactError, _, _) = await ReplCommands.CompactHistoryAsync(
                ctx, focus: null, cancellationToken, source: "adaptive_trim_forced");
            if (compacted)
            {
                ctx.TurnIndex = 0;
                ctx.LastExtractedTurnIndex = -1;
            }
            else if (!ctx.JsonMode)
            {
                AnsiConsole.MarkupLine(
                    $"[red]  Forced compaction didn't run:[/] {Markup.Escape(ReplCommands.CompactionFailureText(compactError))} " +
                    "[dim](falling back to normal history trim)[/]");
            }
        }

        var trimmedCount = TrimHistory(ctx.History, ctx.ContextTokenBudget, ctx.AdaptiveTrimTracker.Policy.LowWaterRatio);
        if (trimmedCount > 0)
        {
            // The panel has to say so too: a model that lost earlier turns otherwise looks like it forgot them on its own.
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "warning", text = "Older turns were dropped to fit the context budget." });
            else
                AnsiConsole.MarkupLine("[dim]  (old messages trimmed to fit context window)[/]");
            await ctx.Emitter.EmitAsync(EventTypes.HistoryTrimmed, turn: ctx.TurnIndex,
                payload: new { messages_removed = trimmedCount, estimated_tokens = ctx.EstimateTokens() });
        }

        if (!ctx.JsonMode && ctx.Verbose)
            AnsiConsole.MarkupLine(
                $"[dim]  tokens (est.): {postEst:N0} / {ctx.ContextTokenBudget:N0}  rounds: {toolRounds}  tool calls: {toolCallsThisTurn.Count}" +
                (turnCacheReadTokens > 0 ? $"  cached: {turnCacheReadTokens:N0}[/]" : "[/]"));

        if (responseText.Length > 0)
            await ctx.Emitter.EmitAsync(EventTypes.AssistantResponse, turn: ctx.TurnIndex, payload: new { content = responseText });
        await ctx.Emitter.EmitAsync(EventTypes.TurnEnd, turn: ctx.TurnIndex, payload: new
        {
            elapsed_ms        = (int)(DateTime.UtcNow - turnStart).TotalMilliseconds,
            estimated_tokens  = postEst,
            input_tokens      = turnInputTokens  > 0 ? turnInputTokens  : (long?)null,
            output_tokens     = turnOutputTokens > 0 ? turnOutputTokens : (long?)null,
            cached_input_tokens = turnCacheReadTokens > 0 ? turnCacheReadTokens : (long?)null,
            tool_rounds       = toolRounds,
            tool_count        = toolCallsThisTurn.Count,
            hit_iteration_cap = hitIterationCap,
            is_step           = isStepRequest,
            is_correction     = isCorrectionTurn,
        });
        await ContextTurnEnd.RecordAsync(ctx.AdaptiveTrimTracker, ctx.Emitter, agent: null, turn: ctx.TurnIndex);
        ctx.Hooks?.TurnEnded(ctx.TurnIndex, originalInput ?? input, responseText);

        if (ctx.PendingSave && responseText.Length > 0)
        {
            UserConfigStore.Save(ctx.UserCfg!);
            if (!ctx.JsonMode)
            {
                AnsiConsole.MarkupLine($"[dim]Settings saved to[/] [bold]{Markup.Escape(UserConfigStore.ConfigPath)}[/]");
                if (ctx.KeyStored)
                    AnsiConsole.MarkupLine($"[dim]API key stored in[/] [bold]{Markup.Escape(ctx.KeyStore.StoreName)}[/]");
            }
            ctx.PendingSave = false;
        }

        if (ctx.Exec is { } exec)
        {
            exec.LastReply = responseText;
            exec.AddFiles(fileChanges);
        }
        if (fileChanges.Count > 0)
        {
            var changeArray = fileChanges.Select(f => new { sigil = f.Sigil.ToString(), path = f.Path }).ToArray();
            await ctx.Emitter.EmitAsync(EventTypes.FileChanges, turn: ctx.TurnIndex, payload: new { changes = changeArray });
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "file_changes", changes = changeArray });
        }
        if (ctx.JsonMode)
            ReplJsonBridge.Emit(new
            {
                type      = "message_end",
                turnIndex = ctx.TurnIndex,
                toolCalls = toolCallsThisTurn.ToArray(),
                inputTokens                = turnInputTokens     > 0 ? turnInputTokens     : (long?)null,
                outputTokens               = turnOutputTokens    > 0 ? turnOutputTokens    : (long?)null,
                cachedInputTokens          = turnCacheReadTokens > 0 ? turnCacheReadTokens : (long?)null,
                cumulativeCacheReadTokens  = ctx.CumulativeCacheReadTokens > 0 ? ctx.CumulativeCacheReadTokens : (long?)null,
            });

        ctx.TurnIndex++;

        // Run only after this turn has fully closed out (index incremented, its own
        // TurnEnd/message_end emitted) so a triggered correction becomes a genuinely new
        // next turn with its own turn index and events, instead of a nested call whose
        // TurnIndex++ and emits would otherwise land inside this turn's own tail and get
        // relabeled onto the wrong turn.
        //
        // At most one of these fires per turn. Each one that fires runs a whole new turn, which
        // makes its own checks against its own, fresher response — so once one has fired, this
        // turn's response is stale and its remaining checks (with this turn's round counters, not
        // the nested turn's) would only repeat work the nested turn already decided on.
        // Nobody was there to ask at the failure limit (see CanAskAtFailureLimit), so the turn ended on a
        // failed tool result: one more reply, with tools off, tells the user what was tried and what went wrong.
        // It runs once — a turn with tools off can't reach the limit again by calling them.
        if (hitConsecutiveFailureLimit && !isStepRequest && !capturePlan && !toolsOff && !CanAskAtFailureLimit(ctx, isStepRequest))
        {
            await ExecuteAsync(
                ctx,
                $"{FailureLimitSummaryPrefix}{ctx.Limits.MaxConsecutiveToolFailures} rounds of them in a row failed. " +
                "Without calling any tools, tell the user briefly what you tried, what failed and why, and what they could do next.",
                isStepRequest: false, capturePlan: false, activeStep: null, cancellationToken,
                isCorrectionTurn: true, originalInput: rootInput, todoCorrectionRound: todoCorrectionRound,
                todoCriticRound: todoCriticRound, toolsOff: true);
            return stepPassed;
        }
        if (stoppedEarly) return stepPassed;

        if (await TryApplyMutationCorrectionAsync(
                ctx, responseText, toolCallsThisTurn, isStepRequest, capturePlan, isCorrectionTurn,
                rootInput, todoCorrectionRound, todoCriticRound, cancellationToken))
            return stepPassed;

        if (await TryApplyRefusalCorrectionAsync(
                ctx, responseText, stream.AnyToolFailed, isStepRequest, capturePlan, isCorrectionTurn,
                rootInput, todoCorrectionRound, todoCriticRound, cancellationToken))
            return stepPassed;

        if (await TryApplyCriticReviewAsync(
                ctx, input, responseText, toolCallsThisTurn, isStepRequest, capturePlan, isCorrectionTurn,
                rootInput, todoCorrectionRound, todoCriticRound, cancellationToken))
            return stepPassed;

        await TryApplyTodoCompletionCorrectionAsync(
            ctx, responseText, isStepRequest, capturePlan, isCorrectionTurn,
            rootInput, todoCorrectionRound, todoCriticRound, cancellationToken);

        return stepPassed;
    }

    internal static string SanitizeAssistantResponse(string responseText, out string? warningMessage)
    {
        var trimmed = responseText.Trim();
        if (trimmed.Length == 0)
        {
            warningMessage = null;
            return string.Empty;
        }

        if (trimmed.StartsWith("to=functions.", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Wait must be valid JSON", StringComparison.OrdinalIgnoreCase) ||
            IsDominatedByToolResultLines(trimmed))
        {
            warningMessage = "Model returned internal tool-call text instead of a user-facing answer. Try again.";
            return string.Empty;
        }

        warningMessage = null;
        return responseText;
    }

    // True when tool-result-prefixed lines (see ToolResultLinePattern) account for most of the
    // response's non-blank content, by character count rather than raw line count — a leaked
    // single tool result is often accompanied by a short structural wrapper (e.g. a "Tool
    // Calls]" header or a bare tool name line) that would otherwise dilute a naive per-line
    // majority check below the threshold that actually caught the real #119 incident. Lines in a code
    // fence don't count as leaked: a model quoting a tool's error to the user puts it in one.
    private static bool IsDominatedByToolResultLines(string trimmed)
    {
        var totalChars   = 0;
        var matchedChars = 0;
        var hasMatch     = false;
        var inFence      = false;

        foreach (var rawLine in trimmed.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            totalChars += line.Length;
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (!inFence && ToolResultLinePattern.IsMatch(line))
            {
                hasMatch = true;
                matchedChars += line.Length;
            }
        }

        return hasMatch && matchedChars * 2 >= totalChars;
    }

    // Free-form turns: if the response claims a mutation but no write tool was called,
    // auto-inject a correction so the agent is required to actually call the tool.
    // On the correction turn itself fall back to a warning to avoid infinite recursion.
    // Returns true when it ran a correction turn.
    private static async Task<bool> TryApplyMutationCorrectionAsync(
        ReplSessionContext ctx,
        string responseText,
        List<string> toolCallsThisTurn,
        bool isStepRequest,
        bool capturePlan,
        bool isCorrectionTurn,
        string rootInput,
        int todoCorrectionRound,
        int todoCriticRound,
        CancellationToken cancellationToken)
    {
        if (!isStepRequest && !capturePlan && responseText.Length > 0 &&
            !toolCallsThisTurn.Any(t => MutationTools.Contains(t)) &&
            ContainsMutationClaim(responseText))
        {
            if (!isCorrectionTurn)
            {
                await ctx.Emitter.EmitAsync(EventTypes.CorrectionInjected, turn: ctx.TurnIndex, payload: new { reason = "mutation_claimed_without_write_tool" });
                if (!ctx.JsonMode)
                    AnsiConsole.MarkupLine("[dim]  ↺ mutation claimed without write tool — injecting correction[/]");
                const string correctionMsg =
                    NoWriteToolCorrectionPrefix + " " +
                    "Please call write_file or patch_file now to actually apply the changes. " +
                    "Do not re-describe the changes — just call the tool.";
                await ExecuteAsync(
                    ctx, correctionMsg,
                    isStepRequest: false, capturePlan: false, activeStep: null,
                    cancellationToken, isCorrectionTurn: true,
                    originalInput: rootInput, todoCorrectionRound: todoCorrectionRound,
                    todoCriticRound: todoCriticRound);
                return true;
            }

            if (!ctx.JsonMode)
                AnsiConsole.MarkupLine(
                    "[yellow]  ⚠ No write tool called after correction — verify the agent did not fabricate this result.[/]");
        }
        return false;
    }

    // A model that says a call was blocked when none was (Grok did, after a get_file_info, with HITL off) stops
    // working and hands the user commands to run; it then treats later tools as blocked too. Send it back once, but only
    // when every tool call this turn worked: any failure might be what the reply is describing.
    private static async Task<bool> TryApplyRefusalCorrectionAsync(
        ReplSessionContext ctx,
        string responseText,
        bool anyToolFailed,
        bool isStepRequest,
        bool capturePlan,
        bool isCorrectionTurn,
        string rootInput,
        int todoCorrectionRound,
        int todoCriticRound,
        CancellationToken cancellationToken)
    {
        if (isStepRequest || capturePlan || anyToolFailed || !ClaimsToolRefusal(responseText)) return false;

        if (isCorrectionTurn)
        {
            if (!ctx.JsonMode)
                AnsiConsole.MarkupLine("[yellow]  ⚠ The reply says a tool was blocked, but nothing was denied this turn.[/]");
            return false;
        }

        await ctx.Emitter.EmitAsync(EventTypes.CorrectionInjected, turn: ctx.TurnIndex, payload: new { reason = "refusal_claimed_without_denial" });
        if (!ctx.JsonMode)
            AnsiConsole.MarkupLine("[dim]  ↺ refusal claimed with nothing denied — injecting correction[/]");
        await ExecuteAsync(
            ctx,
            NoDenialCorrectionPrefix + " " +
            "Only a tool result that starts with [DENIED] means a call was blocked, and you didn't make the call. " +
            "If the action is still needed, call the tool now. Don't ask the user to run it.",
            isStepRequest: false, capturePlan: false, activeStep: null,
            cancellationToken, isCorrectionTurn: true,
            originalInput: rootInput, todoCorrectionRound: todoCorrectionRound,
            todoCriticRound: todoCriticRound);
        return true;
    }

    // "that call was blocked", "those actions were denied", "blocked by the approval settings", "I can't commit from here".
    private static readonly Regex RefusalClaimRegex = new(
        @"\b(?:call|calls|tool|tools|action|actions|command|commands|operation|it|that|those|this|they)\s+(?:was|were|is|are|got|has been|have been)\s+(?:blocked|denied)\b" +
        @"|\b(?:blocked|denied)\s+by\s+(?:the\s+|this\s+|your\s+)?(?:user|approvals?|hitl|sandbox|policy|session|permissions?)\b" +
        @"|\b(?:can't|can’t|cannot|can not|couldn't|couldn’t|am unable to|'m unable to|’m unable to)\s+[^.\n]{0,60}\bfrom here\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool ClaimsToolRefusal(string text) =>
        !string.IsNullOrEmpty(text) && RefusalClaimRegex.IsMatch(text);

    // Free-form turns under adversarial mode: a critic agent reviews the response for
    // fabrication/correctness, same infrastructure /execute steps use. Skipped on the
    // correction turn itself so a rejection can't recurse forever. Returns true when the critic
    // rejected the response and a correction turn ran.
    private static async Task<bool> TryApplyCriticReviewAsync(
        ReplSessionContext ctx,
        string input,
        string responseText,
        List<string> toolCallsThisTurn,
        bool isStepRequest,
        bool capturePlan,
        bool isCorrectionTurn,
        string rootInput,
        int todoCorrectionRound,
        int todoCriticRound,
        CancellationToken cancellationToken)
    {
        if (ctx.AdversarialMode && ctx.Subagent is not null &&
            !isStepRequest && !capturePlan && !isCorrectionTurn && responseText.Length > 0)
        {
            if (!ctx.JsonMode) AnsiConsole.Markup("[dim]  critic reviewing…[/]");
            var (approved, reason) = await ctx.Subagent.CriticReviewAsync(
                input, expectedTool: null, toolCallsThisTurn, responseText, cancellationToken: cancellationToken);
            if (!ctx.JsonMode) ReplConsole.ClearLine(40);
            if (!approved)
            {
                await ctx.Emitter.EmitAsync(EventTypes.CorrectionInjected, turn: ctx.TurnIndex, payload: new { reason = "critic_rejected", detail = reason });
                if (!ctx.JsonMode)
                    AnsiConsole.MarkupLine($"[yellow]  ✗ Critic: {Markup.Escape(reason ?? "no reason given")}[/]");
                var correctionMsg =
                    $"{CriticRejectedCorrectionPrefix}your last response and rejected it: {reason}\n" +
                    "Verify the disputed claim with a tool call and correct your answer. " +
                    "Do not just restate the same claim.";
                await ExecuteAsync(
                    ctx, correctionMsg,
                    isStepRequest: false, capturePlan: false, activeStep: null,
                    cancellationToken, isCorrectionTurn: true,
                    originalInput: rootInput, todoCorrectionRound: todoCorrectionRound,
                    todoCriticRound: todoCriticRound);
                return true;
            }
        }
        return false;
    }

    // Free-form turns: if the self-directed todo list (see TodoPlugin) still has pending or
    // in_progress items when the agent stops calling tools and returns final text, nudge it to
    // keep going instead of silently abandoning the rest of the checklist — the system prompt
    // asks the model to track completeness itself, but nothing previously enforced it, unlike
    // /execute's per-step VerifyStepAsync. Skipped when the response asks the user something — the
    // agent may legitimately be waiting on the user before it can continue — and when the list
    // wasn't written during this request: a list left open by an earlier request (or restored
    // from a snapshot) would otherwise send nudges after every later answer, however unrelated.
    // Retries up to ReplLimits.MaxTodoNudges times with the same canned nudge; once that budget is exhausted,
    // hands the decision to TryApplyTodoCriticEscalationAsync instead of looping forever on a
    // task the agent genuinely can't finish.
    private static async Task TryApplyTodoCompletionCorrectionAsync(
        ReplSessionContext ctx,
        string responseText,
        bool isStepRequest,
        bool capturePlan,
        bool isCorrectionTurn,
        string rootInput,
        int todoCorrectionRound,
        int todoCriticRound,
        CancellationToken cancellationToken)
    {
        if (isStepRequest || capturePlan || responseText.Length == 0 || ctx.Todo is null) return;
        var maxNudges = ctx.Limits.MaxTodoNudges;
        if (maxNudges == 0 || ctx.Todo.Version == ctx.TodoVersionAtRequestStart) return;
        if (AsksTheUser(responseText)) return;

        var incomplete = ctx.Todo.Snapshot()
            .Where(i => !i.Status.Equals("completed", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (incomplete.Count == 0) return;

        if (todoCorrectionRound < maxNudges)
        {
            await ctx.Emitter.EmitAsync(EventTypes.CorrectionInjected, turn: ctx.TurnIndex,
                payload: new { reason = "todo_incomplete", remaining = incomplete.Count, round = todoCorrectionRound + 1 });
            if (!ctx.JsonMode)
                AnsiConsole.MarkupLine(
                    $"[dim]  ↺ {incomplete.Count} todo item{(incomplete.Count == 1 ? "" : "s")} still open — injecting correction ({todoCorrectionRound + 1}/{maxNudges})[/]");
            var remainingList = string.Join("\n", incomplete.Select(i => $"- [{i.Status}] {i.Content}"));
            var correctionMsg =
                $"{TodoOpenCorrectionPrefix}{incomplete.Count} incomplete item(s):\n{remainingList}\n\n" +
                "Continue working through them now. If an item genuinely no longer applies, call " +
                "todo_write to update its status and say why in one sentence — do not just stop with it left open. " +
                "When you do mark this checklist complete, state how you verified it against the original " +
                "source (e.g. re-count the source list/data and report the matching total) — a mismatch " +
                "between an expected and actual count is not resolved by asserting they're equivalent; " +
                "name the specific missing items or re-check your work.";
            await ExecuteAsync(
                ctx, correctionMsg,
                isStepRequest: false, capturePlan: false, activeStep: null,
                cancellationToken, isCorrectionTurn: true,
                originalInput: rootInput, todoCorrectionRound: todoCorrectionRound + 1,
                todoCriticRound: todoCriticRound);
        }
        else
        {
            await TryApplyTodoCriticEscalationAsync(
                ctx, rootInput, incomplete, responseText, todoCriticRound, cancellationToken);
        }
    }

    // Fires once TryApplyTodoCompletionCorrectionAsync's automatic-nudge budget is exhausted.
    // Rather than keep repeating the same canned nudge text (which a model can start pattern-
    // matching against and stall on), a critic subagent reviews the original task, the still-
    // open items, and the agent's last response, and either agrees stopping is reasonable (e.g.
    // genuinely blocked or ambiguous) or writes a fresh, specific correction itself. The critic
    // gets exactly one shot at this — todoCriticRound caps it at one escalation round so a task
    // the critic also can't unstick still terminates.
    private static async Task TryApplyTodoCriticEscalationAsync(
        ReplSessionContext ctx,
        string rootInput,
        List<TodoItem> incomplete,
        string responseText,
        int todoCriticRound,
        CancellationToken cancellationToken)
    {
        if (ctx.Subagent is null || todoCriticRound >= 1)
        {
            if (!ctx.JsonMode)
                AnsiConsole.MarkupLine(
                    $"[yellow]  ⚠ {incomplete.Count} todo item(s) still open after correction — task may be incomplete.[/]");
            return;
        }

        var remainingList = string.Join("\n", incomplete.Select(i => $"- [{i.Status}] {i.Content}"));
        var taskDescription =
            $"The agent's todo list still has {incomplete.Count} incomplete item(s) after " +
            $"{ctx.Limits.MaxTodoNudges} automatic follow-up attempts:\n{remainingList}\n\n" +
            "Decide whether it is reasonable for the agent to stop here (e.g. genuinely blocked, " +
            "waiting on missing information, or the remaining items no longer apply) or whether " +
            "it should keep working.";

        if (!ctx.JsonMode) AnsiConsole.Markup("[dim]  critic reviewing todo completion…[/]");
        var (approved, reason) = await ctx.Subagent.CriticReviewAsync(
            taskDescription, expectedTool: null, toolsCalled: [], responseText,
            originalUserRequest: rootInput, cancellationToken: cancellationToken);
        if (!ctx.JsonMode) ReplConsole.ClearLine(48);

        await ctx.Emitter.EmitAsync(EventTypes.CorrectionInjected, turn: ctx.TurnIndex,
            payload: new { reason = "todo_critic_escalation", approved, detail = reason, remaining = incomplete.Count });

        if (approved)
        {
            if (!ctx.JsonMode)
                AnsiConsole.MarkupLine(
                    $"[dim]  critic: OK to stop — {Markup.Escape(reason ?? "no further action needed")}[/]");
            return;
        }

        if (!ctx.JsonMode)
            AnsiConsole.MarkupLine($"[yellow]  ✗ critic: {Markup.Escape(reason ?? "no reason given")}[/]");
        var correctionMsg =
            $"{CriticRejectedCorrectionPrefix}the still-incomplete todo list and disagreed that it's reasonable to " +
            $"stop: {reason}\nAct on that feedback now.";
        await ExecuteAsync(
            ctx, correctionMsg,
            isStepRequest: false, capturePlan: false, activeStep: null,
            cancellationToken, isCorrectionTurn: true,
            originalInput: rootInput, todoCorrectionRound: ctx.Limits.MaxTodoNudges,
            todoCriticRound: 1);
    }

    // Carrier for the outcome of streaming one turn's response, retrying on transient
    // stream disconnections. Mirrors SessionRunner.HandlerOutcome's shape — avoids the ~10
    // mutable accumulator locals (sb, toolCallsThisTurn, fileChanges, token counters, etc.)
    // that used to be threaded through the rest of ExecuteAsync after this method returns.
    private readonly record struct TurnStreamResult(
        bool Success,
        string ResponseText,
        List<string> ToolCallsThisTurn,
        List<(char Sigil, string Path)> FileChanges,
        int ToolRounds,
        List<(string ToolName, string Output)>? CapturedResults,
        long TurnInputTokens,
        long TurnOutputTokens,
        long TurnCacheReadTokens,
        long TurnUncachedInputTokens,
        int? TurnFirstInputTokens,
        List<ChatResponseUpdate> RawUpdates,
        bool HitConsecutiveFailureLimit,
        string? LastToolFailureDetail,
        bool HitRepeatedToolCallLimit,
        string? LastRepeatedToolCallDetail,
        int RepeatedToolCallLimit,
        bool HitTurnTokenBudget,
        bool HitRunawayOutput = false,
        bool AnyToolFailed = false)
    {
        // toolCallsThisTurn is preserved from the aborted attempt (not always empty) so a
        // step halted mid-stream can still report which tools it managed to call before
        // failing — see ReplTurnOutcome.HaltStepOnStreamFailure.
        internal static TurnStreamResult MakeFailed(List<string> toolCallsThisTurn, int repeatedToolCallLimit) =>
            new(false, "", toolCallsThisTurn, [], 0, null, 0, 0, 0, 0, null, [], false, null, false, null, repeatedToolCallLimit, false);
    }

    /// <summary>
    /// Streams one turn's response from <paramref name="ctx"/>'s active client, retrying
    /// automatically on transient mid-stream disconnections (up to <see cref="ReplLimits.MaxStreamRetries"/>
    /// times). Owns the spinner lifecycle and the in-flight request's <see cref="CancellationTokenSource"/>
    /// entirely — nothing about it leaks into the caller. Returns <see cref="TurnStreamResult.Success"/>
    /// <see langword="false"/> on cancellation or a non-retryable/exhausted-retry failure, in which
    /// case the caller must stop processing this turn (the error has already been surfaced to the
    /// user and the trailing user message rolled back).
    /// </summary>
    private static async Task<TurnStreamResult> StreamTurnResponseAsync(
        ReplSessionContext ctx,
        string input,
        bool isStepRequest,
        bool capturePlan,
        DateTime turnStart,
        CancellationToken cancellationToken,
        bool toolsOff = false)
    {
        var limits            = ctx.Limits;
        var sb                = new StringBuilder();
        // Automatic function invocation drives multiple model round trips within this
        // single streaming enumeration. Each round's leading/trailing text has no
        // knowledge of the round before or after it, so once a tool call has been seen,
        // the next round's text needs an explicit paragraph break inserted before it —
        // otherwise consecutive rounds' narration runs together mid-sentence (e.g.
        // "...the full diff.Branch tip matches main...").
        var pendingParagraphBreak = false;
        var rawUpdates        = new List<ChatResponseUpdate>();
        var toolCallsThisTurn = new List<string>();
        var fileChanges        = new List<(char Sigil, string Path)>();
        var fileChangeSeen     = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A file-mutating call is only a *request* until its result arrives — a HITL denial, sandbox
        // refusal or tool error means nothing changed. Held here by call id, committed to fileChanges
        // (what the status line and file_changes event report) only when a non-failing result comes back.
        var pendingFileChanges = new Dictionary<string, (char Sigil, string Path)>();
        var toolRounds        = 0;
        var usageRounds       = 0;
        var finishRounds      = 0;
        var turnInputTokens   = 0L;
        var turnOutputTokens  = 0L;
        var turnCacheReadTokens = 0L;
        // What ReplLimits.MaxTurnInputTokens is measured against — see UncachedInputTokens.
        var turnUncachedInputTokens = 0L;
        int? turnFirstInputTokens = null;
        // Captured tool outputs for inspect-step history injection (step execution only).
        List<(string ToolName, string Output)>? capturedResults = isStepRequest ? [] : null;
        Dictionary<string, string>? callIdToName = isStepRequest ? [] : null;
        // See MaxConsecutiveToolFailures — rounds in a row in which every call failed; any success resets it.
        var consecutiveToolFailures    = 0;
        var hitConsecutiveFailureLimit = false;
        string? lastToolFailureDetail  = null;
        var anyToolFailed              = false;
        // See MaxConsecutiveIdenticalToolCalls — resets whenever a call's name or arguments
        // differ from the immediately preceding call.
        var lastToolCallName               = string.Empty;
        var lastToolCallSignature          = string.Empty;
        var consecutiveIdenticalToolCalls  = 0;
        var hitRepeatedToolCallLimit       = false;
        string? lastRepeatedToolCallDetail = null;
        // Which limit tripped hitRepeatedToolCallLimit — the identical-call cap, or the (longer)
        // A/B/A/B alternation cap — so the warning event reports the one that actually fired.
        var repeatedToolCallLimit          = limits.MaxIdenticalToolCalls;
        // Catches what the identical-call counter above cannot: read → test → read → test.
        var toolCallCycles                 = new ToolCallCycleDetector();
        // See ReplLimits.MaxTurnInputTokens. Armed by the usage chunk of the round that crosses
        // the budget, acted on at that round's end: after its tool results (the tools have already
        // run by the time they stream in, so they belong in the transcript) and before the next
        // MoveNextAsync, which is what would make the next model call.
        var turnTokenBudgetReached         = false;
        var hitTurnTokenBudget             = false;
        var hitRunawayOutput               = false;
        var runawayCut                     = 0;
        var nextRunawayCheck               = RunawayOutput.MinChars;

        var reqCts    = new CancellationTokenSource();
        ctx.ActiveCts = reqCts;
        var spinCts   = CancellationTokenSource.CreateLinkedTokenSource(reqCts.Token);
        if (!ctx.JsonMode && !isStepRequest) AnsiConsole.WriteLine();
        var spinTask  = NoSpinner(ctx)
            ? Task.CompletedTask
            : ReplConsole.RunSpinnerAsync(capturePlan ? "planning…" : "thinking…", spinCts.Token, turnStart);
        var spinning  = !NoSpinner(ctx);

        // Cancels and awaits the spinner; caller disposes spinCts.
        async Task StopSpinnerAsync()
        {
            if (!spinning) return;
            spinning = false;
            spinCts.Cancel();
            await spinTask;
            ReplConsole.ClearSpinnerLine();
        }

        // Keeps the rounds that finished before the turn was cut off (cancelled, or failed for
        // good) — their tools ran, so the model should see that next time rather than redo them —
        // and closes them with an assistant note. With nothing to keep, the turn leaves no trace:
        // its user message is withdrawn, as it always was.
        void CloseInterruptedTurn(string reason)
        {
            ctx.History.AddRange(CompletedRounds(rawUpdates));
            RepairDanglingToolCalls(ctx.History);
            if (ctx.History.Count == 0) return;
            if (ctx.History[^1].Role == ChatRole.User)
                ctx.History.RemoveAt(ctx.History.Count - 1);
            else
                AppendStoppedEarlyNote(ctx.History, reason);
        }

        // Tokens a provider reported are billed whether or not the turn went on to succeed.
        void CommitUsage()
        {
            // The whole prompt, cached part included: Anthropic's input count leaves cache reads out, so the
            // status line's "% cached" ran into the thousands.
            ctx.CumulativeInputTokens  += turnUncachedInputTokens + turnCacheReadTokens;
            ctx.CumulativeOutputTokens += turnOutputTokens;
            ctx.CumulativeCacheReadTokens += turnCacheReadTokens;
        }

        var activeClient   = isStepRequest ? ctx.StepClient : ctx.Client;
        // Counts this turn's rounds exactly when the client has one (see toolRounds below).
        var callCounter    = activeClient.GetService<ModelCallCountingChatClient>();
        var callsAtStart   = callCounter?.Calls ?? 0;

        // The full-screen REPL draws the turn as it happens: the reply as it streams, its thinking, each tool call.
        // The VS Code panel gets the same as bridge events.
        var screen         = ctx.JsonMode ? null : ReplInput.Screen;
        var bridge         = ctx.JsonMode;
        var pump           = bridge ? ctx.StdinPump : null;
        var callNames      = new Dictionary<string, string>();
        // There, what the user sends while a free-form turn runs joins it after its next tool results.
        var interjector    = (screen is null && pump is null) || isStepRequest ? null : activeClient.GetService<ReplInterjectingChatClient>();
        if (interjector is not null)
            interjector.Take = async ct => await TakeInterjectionsAsync(ctx, ct) is { } typed ? OffloadLargePaste(ctx, typed) : null;

        // Whatever the turn didn't read starts the next one, unless the turn was cancelled, which drops it.
        void ReleaseInterjections(bool cancelled)
        {
            screen?.EndMessage(turn: false);
            if (interjector is null) return;
            interjector.Take = null;
            var unread = new List<string>();
            while (ctx.Interjections.TryDequeue(out var text)) unread.Add(text);
            if (unread.Count == 0) return;
            if (bridge)
                ReplJsonBridge.Emit(new { type = "interjection", status = cancelled ? "dropped" : "carried", count = unread.Count });
            else if (cancelled)
                AnsiConsole.MarkupLine("[dim]  (what you sent during the turn was dropped)[/]");
            if (!cancelled)
                ctx.CarriedInput = string.Join("\n\n", unread);
        }
        var requestOptions = toolsOff ? WithoutToolCalls(ctx.ChatOptions) : BuildRequestOptions(ctx.ChatOptions, input);
        var streamAttempt  = 0;
        while (true) // retry loop for transient streaming errors
        {
        try
        {
            await foreach (var chunk in activeClient.GetStreamingResponseAsync(
                ctx.History, requestOptions, cancellationToken: reqCts.Token))
            {
                // The round that crossed the budget ended without tool results to wait for.
                if (turnTokenBudgetReached && !chunk.Contents.OfType<FunctionResultContent>().Any())
                {
                    hitTurnTokenBudget = true;
                    break;
                }

                // Captured verbatim so a successful turn can reconstruct the full message
                // transcript (assistant tool calls + tool-role results, not just final text)
                // via ChatResponseExtensions.AddMessages — see the history-append comment below.
                rawUpdates.Add(chunk);

                // A message the user sent mid-turn, which the turn has just read: it's in the transcript already.
                if (chunk.Role == ChatRole.User)
                {
                    pendingParagraphBreak = true;
                    continue;
                }

                // Providers emit a trailing usage-only chunk per underlying LLM call — a turn
                // with tool round trips produces one per round trip, so sum rather than overwrite.
                // The *first* chunk's input count is kept separately: it reflects the exact size
                // of everything sent to the model as this turn began, before this turn's own
                // tool-call round trips inflated the request further.
                // usageRounds/finishRounds estimate toolRounds from the stream, and are used only
                // for a client with no ModelCallCountingChatClient in it (one not built by
                // ReplFactory.BuildClient — in practice, tests' stub clients); real REPL clients
                // count their model calls directly. The stream can't be counted exactly: a usage
                // chunk marks one call, but Ollama reports none, and Microsoft.Extensions.AI's
                // OpenAI adapter repeats the finish reason on two or three updates per call. So
                // usage chunks are preferred and finish reasons are only the fallback.
                var sawUsageThisChunk = false;
                foreach (var usage in chunk.Contents.OfType<UsageContent>())
                {
                    turnInputTokens  += usage.Details.InputTokenCount  ?? 0;
                    turnOutputTokens += usage.Details.OutputTokenCount ?? 0;
                    turnCacheReadTokens += usage.Details.CacheReadTokens();
                    turnUncachedInputTokens += usage.Details.UncachedInputTokens();
                    ctx.CumulativeCacheWriteTokens += usage.Details.CacheWriteTokens();
                    if (ModelPricing.Cost(ctx.ModelId, usage.Details, ctx.UserCfg?.Prices) is { } callCost)
                        ctx.CumulativeCostUsd = (ctx.CumulativeCostUsd ?? 0) + callCost;
                    else if ((usage.Details.InputTokenCount ?? 0) + (usage.Details.OutputTokenCount ?? 0) > 0)
                        ctx.UnpricedCalls++;
                    turnFirstInputTokens ??= usage.Details.PromptTokens() is > 0 and var prompt ? (int)prompt : null;
                    sawUsageThisChunk = true;
                    // Per model call, so a host can hold a session to a token budget inside one long turn (bot wakes do).
                    if (bridge)
                        ReplJsonBridge.Emit(new
                        {
                            type              = "usage",
                            // The whole prompt, cached part included: Anthropic's own input count leaves the cache out.
                            inputTokens       = usage.Details.PromptTokens(),
                            outputTokens      = usage.Details.OutputTokenCount ?? 0,
                            cachedInputTokens = usage.Details.CacheReadTokens(),
                        });
                }
                if (sawUsageThisChunk) usageRounds++;

                if ((screen is not null || bridge) && !capturePlan && ctx.UserCfg?.Repl?.ShowReasoning != false)
                    foreach (var reasoning in chunk.Contents.OfType<TextReasoningContent>())
                        if (reasoning.Text.Length > 0)
                        {
                            if (screen is not null) screen.Thinking(reasoning.Text);
                            else ReplJsonBridge.Emit(new { type = "thinking", text = reasoning.Text });
                        }
                if (turnUncachedInputTokens >= limits.MaxTurnInputTokens) turnTokenBudgetReached = true;
                if (chunk.FinishReason is not null) finishRounds++;
                toolRounds = usageRounds > 0 ? usageRounds : finishRounds;

                // A round can end without ever producing a FunctionCallContent this loop
                // recognises — e.g. the FunctionInvokingChatClient middleware strips tools on
                // the forced last iteration (see the hit_iteration_cap comment below) and the
                // model just keeps narrating text-only round after text-only round, or a
                // malformed/failed tool-call attempt never surfaces as a valid FunctionCallContent
                // at all. Those boundaries are still visible via the same usage/finish signals
                // used for toolRounds above, so arm the break there too — otherwise the next
                // round's narration glues onto this one's with no separator (the same symptom
                // 78edb6b fixed for the tool-call case, recurring for boundaries it didn't cover).
                // Armed *after* this chunk's own text is appended below (not here) so a trailing
                // usage/finish chunk that also happens to carry this round's tail text isn't
                // mistaken for the start of the next round.
                var isRoundBoundary = sawUsageThisChunk || chunk.FinishReason is not null;

                if (screen is not null || bridge)
                    foreach (var call in chunk.Contents.OfType<FunctionCallContent>())
                    {
                        callNames[call.CallId ?? string.Empty] = call.Name;
                        screen?.ToolStarted(call.CallId ?? string.Empty, call.Name, TuiRenderer.Summarize(call.Arguments, ctx.Cwd),
                            arguments: TuiRenderer.FormatArguments(call.Arguments));
                    }

                if (screen is not null || bridge)
                    foreach (var result in chunk.Contents.OfType<FunctionResultContent>())
                    {
                        var callId = result.CallId ?? string.Empty;
                        var ok     = !IsToolFailure(result);
                        var name   = callNames.GetValueOrDefault(callId, "tool");
                        var output = result.Exception?.Message ?? McpToolResult.Display(result.Result, indentJson: true);
                        if (screen is not null) screen.ToolFinished(callId, name, ok, output);
                        else
                        {
                            ReplJsonBridge.Emit(new { type = "tool_result", id = callId, name, ok, output = ReplJsonBridge.Cap(output) });
                            if (ok && ctx.Todo is not null && name.Equals("todo_write", StringComparison.OrdinalIgnoreCase))
                                ReplJsonBridge.Emit(ReplJsonBridge.TodoEvent(ctx.Todo.Snapshot()));
                        }
                        if (ok && pendingFileChanges.TryGetValue(callId, out var change))
                        {
                            var known = ctx.FileWriteStats.TryRemove(Path.GetFullPath(change.Path, ctx.Cwd), out var stats);
                            int? added = known ? stats.Added : null, removed = known ? stats.Removed : null;
                            if (screen is not null) screen.FileChanged(change.Path, added, removed);
                            else
                            {
                                var diff = ctx.FileWriteDiffs.TryRemove(Path.GetFullPath(change.Path, ctx.Cwd), out var texts) ? texts : default((string Old, string New)?);
                                ReplJsonBridge.Emit(new
                                {
                                    type = "file_changed", id = callId, path = change.Path, sigil = change.Sigil.ToString(), added, removed,
                                    oldText = diff?.Old, newText = diff?.New,
                                });
                            }
                        }
                    }

                // A model that calls several tools at once sends them all in one chunk.
                var funcCalls = chunk.Contents.OfType<FunctionCallContent>().ToList();
                if (funcCalls.Count > 0)
                {
                    pendingParagraphBreak = true;
                    foreach (var funcCall in funcCalls)
                    {
                        toolCallsThisTurn.Add(funcCall.Name);
                        if (DescribeFileChange(funcCall.Name, funcCall.Arguments, ctx.Cwd) is { } requested)
                            pendingFileChanges[funcCall.CallId ?? string.Empty] = requested;
                        if (callIdToName is not null && funcCall.CallId is not null)
                            callIdToName[funcCall.CallId] = funcCall.Name;

                        var callSignature = ToolCallSignature.Compute(funcCall.Arguments);
                        consecutiveIdenticalToolCalls =
                            funcCall.Name == lastToolCallName && callSignature == lastToolCallSignature
                                ? consecutiveIdenticalToolCalls + 1 : 1;
                        lastToolCallName      = funcCall.Name;
                        lastToolCallSignature = callSignature;
                        var cycleVerdict      = toolCallCycles.Observe($"{funcCall.Name}|{callSignature}");

                        if (ctx.JsonMode)
                        {
                            // Include arguments so the webview can show them on hover/expand.
                            // Values are typically JsonElement from the model's JSON response and
                            // serialise correctly; null Arguments → omit the field entirely.
                            var args = funcCall.Arguments is { Count: > 0 }
                                ? (object)funcCall.Arguments
                                : null;
                            ReplJsonBridge.Emit(new
                            {
                                type    = "tool_call",
                                id      = funcCall.CallId,
                                name    = funcCall.Name,
                                summary = TuiRenderer.Summarize(funcCall.Arguments, ctx.Cwd),
                                args,
                            });
                        }

                        if (consecutiveIdenticalToolCalls >= limits.MaxIdenticalToolCalls)
                        {
                            hitRepeatedToolCallLimit = true;
                            lastRepeatedToolCallDetail =
                                $"{consecutiveIdenticalToolCalls} consecutive identical calls to '{funcCall.Name}'";
                            break;
                        }
                        if (cycleVerdict == ToolCallCycleVerdict.Hard)
                        {
                            hitRepeatedToolCallLimit   = true;
                            repeatedToolCallLimit      = ToolCallCycleDetector.HardThreshold;
                            lastRepeatedToolCallDetail =
                                $"{toolCallCycles.LastLength} tool calls alternating between the same two calls";
                            break;
                        }
                    }

                    // Stop enumerating now, before the automatic-invocation loop ever requests
                    // another round — same early-break technique as the consecutive-failure
                    // cutoff below (a dangling call with no result is repaired by
                    // RepairDanglingToolCalls, so breaking mid-call here is safe).
                    if (hitRepeatedToolCallLimit) break;

                    if (!ctx.JsonMode)
                    {
                        // Update spinner label to show the accumulating tool chain live.
                        var chain = toolCallsThisTurn.Count <= 4
                            ? string.Join(" → ", toolCallsThisTurn)
                            : string.Join(" → ", toolCallsThisTurn.TakeLast(4)) +
                              $" (+{toolCallsThisTurn.Count - 4})";
                        spinCts.Cancel();
                        await spinTask;
                        spinCts.Dispose();
                        spinCts  = CancellationTokenSource.CreateLinkedTokenSource(reqCts.Token);
                        var verb = toolCallsThisTurn.Count % 2 == 0 ? "fusing" : "rafting";
                        spinTask = ReplConsole.RunSpinnerAsync($"{verb}…  {chain}", spinCts.Token, turnStart);
                        spinning = true;
                    }
                    continue;
                }

                var funcResults = chunk.Contents.OfType<FunctionResultContent>().ToList();
                if (funcResults.Count > 0)
                {
                    // A round's results arrive together, so this chunk is the round: it counts once, and only
                    // when none of its calls worked.
                    var roundSucceeded = false;
                    foreach (var funcResult in funcResults)
                    {
                        CommitFileChange(pendingFileChanges, funcResult, fileChanges, fileChangeSeen);

                        if (IsToolFailure(funcResult))
                            lastToolFailureDetail = McpToolResult.Display(funcResult.Result);
                        else
                            roundSucceeded = true;
                        if (IsToolFailure(funcResult) || McpToolResult.Display(funcResult.Result).Contains("blocked", StringComparison.OrdinalIgnoreCase))
                            anyToolFailed = true;

                        if (capturedResults is not null)
                        {
                            var toolName = funcResult.CallId is not null &&
                                          callIdToName?.TryGetValue(funcResult.CallId, out var n) == true
                                          ? n : "tool";
                            capturedResults.Add((toolName, McpToolResult.Display(funcResult.Result)));
                        }
                    }
                    consecutiveToolFailures = roundSucceeded ? 0 : consecutiveToolFailures + 1;
                    if (isRoundBoundary) pendingParagraphBreak = true;

                    // Stop enumerating now, before the automatic-invocation loop ever requests
                    // another round — GetStreamingResponseAsync only advances past this chunk
                    // (and only then invokes the next round) on the *next* MoveNextAsync, so
                    // breaking here means no further request is ever made for this turn. Asking
                    // happens here too, for the same reason: the next round waits on the answer.
                    if (consecutiveToolFailures >= limits.MaxConsecutiveToolFailures)
                    {
                        if (CanAskAtFailureLimit(ctx, isStepRequest) &&
                            await KeepGoingAfterFailuresAsync(ctx, consecutiveToolFailures, lastToolFailureDetail, interjector is not null, reqCts.Token))
                        {
                            consecutiveToolFailures = 0;
                        }
                        else
                        {
                            hitConsecutiveFailureLimit = true;
                            break;
                        }
                    }
                    if (turnTokenBudgetReached)
                    {
                        hitTurnTokenBudget = true;
                        break;
                    }
                    continue;
                }

                var text = chunk.Text;
                if (string.IsNullOrEmpty(text))
                {
                    if (isRoundBoundary) pendingParagraphBreak = true;
                    continue;
                }
                // Held off while sb currently ends inside an unclosed **bold** span (odd
                // count of ** markers) — e.g. a round that finishes right as the model
                // opens a "**" for a section header, with the matching close arriving in
                // the next round's first chunk. Injecting the blank line there would split
                // the pair across it, and fuseraft-vscode's per-block markdown renderer
                // can't heal a bold span that crosses a paragraph gap (each block is parsed
                // independently, so both "**" delimiters render as literal asterisks).
                // pendingParagraphBreak stays armed and is retried on the next chunk, once
                // the span closes — a delayed separator beats a corrupted one.
                if (pendingParagraphBreak && sb.Length > 0 && !HasOpenBoldSpan(sb))
                {
                    text = "\n\n" + text;
                    pendingParagraphBreak = false;
                }
                // With no text before it there's nothing to separate: this chunk starts the reply, and the break
                // must not wait for the next one, which would split the reply's own text ("Fixed" / ".").
                else if (sb.Length == 0)
                    pendingParagraphBreak = false;
                sb.Append(text);
                if (isRoundBoundary) pendingParagraphBreak = true;

                // A reply that has stopped saying anything new would otherwise stream until it's killed.
                if (sb.Length >= nextRunawayCheck)
                {
                    nextRunawayCheck = sb.Length + 2_000;
                    if (RunawayOutput.LoopStart(sb.ToString()) is { } cut)
                    {
                        hitRunawayOutput = true;
                        runawayCut       = cut;
                        if (!capturePlan && ctx.JsonMode)
                            ReplJsonBridge.Emit(new { type = "token", text });
                        else if (!capturePlan && screen is not null)
                            screen.Text(text);
                        break;
                    }
                }

                // Terminal REPL never prints text live — only the spinner/tool chain is
                // shown while generating; the full response is markdown-rendered once the
                // turn completes (see below). JSON mode still streams tokens for the
                // VS Code integration's own renderer.
                if (!capturePlan && ctx.JsonMode)
                    ReplJsonBridge.Emit(new { type = "token", text });
                else if (!capturePlan && screen is not null)
                    screen.Text(text);
            }
            break; // streaming succeeded — exit retry loop
        }
        catch (OperationCanceledException)
        {
            await StopSpinnerAsync();
            spinCts.Dispose();
            await ctx.Emitter.EmitAsync(EventTypes.Cancelled, turn: ctx.TurnIndex);
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "cancelled" });
            else
                AnsiConsole.MarkupLine("[dim](cancelled)[/]");
            if (ctx.Exec is { } cancelledExec) cancelledExec.Error = "cancelled";
            CloseInterruptedTurn("the user cancelled it");
            ReleaseInterjections(cancelled: true);
            CommitUsage();
            if (!ctx.JsonMode) AnsiConsole.WriteLine();
            reqCts.Dispose();
            ctx.ActiveCts = null;
            return TurnStreamResult.MakeFailed(toolCallsThisTurn, limits.MaxIdenticalToolCalls);
        }
        catch (Exception ex) when (requestOptions?.ToolMode is RequiredChatToolMode && rawUpdates.Count == 0 && IsToolChoiceRejection(ex))
        {
            // Some models refuse a forced tool call (Anthropic's thinking models: "tool_choice ... not supported for this
            // model"). Forcing one only nudges a where-is question toward evidence, so ask again without it.
            requestOptions = ctx.ChatOptions;
        }
        catch (Exception ex) when (IsTransientStreamError(ex) && streamAttempt < limits.MaxStreamRetries)
        {
            // Transient stream disconnection — retry automatically with back-off.
            streamAttempt++;
            await StopSpinnerAsync();
            spinCts.Dispose();

            await ctx.Emitter.EmitAsync(EventTypes.ReplError, turn: ctx.TurnIndex, payload: new
            {
                exception_type = ex.GetType().Name,
                message        = ex.Message,
                attempt        = streamAttempt,
                final          = false,
            });

            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new { type = "retrying", attempt = streamAttempt, max = limits.MaxStreamRetries });
            else
                AnsiConsole.MarkupLine(
                    $"[dim]  ↺ {Markup.Escape(ex.Message)} — retrying ({streamAttempt}/{limits.MaxStreamRetries})…[/]");

            // Exponential back-off: 2 s, 4 s, … (at most 32 s for the last of the 5 permitted retries).
            // Not wired to the cancellation token so the short sleep is never interrupted.
            await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, streamAttempt)));

            // Resume rather than restart: the rounds that finished move into ctx.History, so the
            // reissued request carries on from them. Resending the request as it stood when the
            // turn began re-ran every model call and every tool call — writes and shell commands
            // included — from the start, once per retry. Token counts carry over either way:
            // what the failed attempt used was billed, and the per-turn budget must see it.
            var kept = CompletedRounds(rawUpdates);
            rawUpdates.Clear(); pendingFileChanges.Clear();
            if (kept.Count > 0)
            {
                ctx.History.AddRange(kept);
                RepairDanglingToolCalls(ctx.History);
                // Only what was kept: the cut-off round's partial text is regenerated by the retry.
                sb.Clear();
                sb.AppendJoin("\n\n", kept
                    .Where(m => m.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(m.Text))
                    .Select(m => m.Text));
                pendingParagraphBreak = sb.Length > 0;
                toolCallsThisTurn.Clear();
                toolCallsThisTurn.AddRange(kept.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Select(c => c.Name));
            }
            else
            {
                // Nothing finished — a clean restart of this turn.
                sb.Clear(); toolCallsThisTurn.Clear();
                pendingParagraphBreak = false;
                fileChanges.Clear(); fileChangeSeen.Clear();
                capturedResults?.Clear(); callIdToName?.Clear();
                toolRounds = 0; usageRounds = 0; finishRounds = 0;
                consecutiveToolFailures = 0; hitConsecutiveFailureLimit = false; lastToolFailureDetail = null; anyToolFailed = false;
                lastToolCallName = string.Empty; lastToolCallSignature = string.Empty;
                consecutiveIdenticalToolCalls = 0; hitRepeatedToolCallLimit = false; lastRepeatedToolCallDetail = null;
                repeatedToolCallLimit = limits.MaxIdenticalToolCalls; toolCallCycles.Reset();
            }

            // Restart spinner for the fresh attempt.
            spinCts  = CancellationTokenSource.CreateLinkedTokenSource(reqCts.Token);
            spinTask = NoSpinner(ctx)
                ? Task.CompletedTask
                : ReplConsole.RunSpinnerAsync(capturePlan ? "planning…" : "thinking…", spinCts.Token, turnStart);
            spinning = !NoSpinner(ctx);
            // continue while-loop → reissue GetStreamingResponseAsync
        }
        catch (Exception ex)
        {
            await StopSpinnerAsync();
            spinCts.Dispose();

            await ctx.Emitter.EmitAsync(EventTypes.ReplError, turn: ctx.TurnIndex, payload: new
            {
                exception_type = ex.GetType().Name,
                message        = ex.Message,
                attempt        = streamAttempt + 1,
                final          = true,
            });

            var toolSurfaceHint = BuildLargeToolSurfaceHint(ex, ctx.GetActiveTools().Count)
                ?? BuildImageRejectionHint(ex, ctx.History.Count > 0 && ctx.History[^1] is { Role: var r } lastMsg
                                               && r == ChatRole.User && ImageAttachments.CountImages(lastMsg) > 0);
            if (ctx.JsonMode)
                ReplJsonBridge.Emit(new
                {
                    type = "error",
                    text = toolSurfaceHint is null ? ex.Message : $"{ex.Message}\n{toolSurfaceHint}",
                });
            else
            {
                AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
                if (toolSurfaceHint is not null)
                    AnsiConsole.MarkupLine($"[dim]  ↪ {Markup.Escape(toolSurfaceHint)}[/]");
            }
            if (ctx.Exec is { } erroredExec) erroredExec.Error = ex.Message;
            CloseInterruptedTurn($"it failed with an error ({(ex.Message.Length > 200 ? ex.Message[..200] + "…" : ex.Message)})");
            ReleaseInterjections(cancelled: false);
            CommitUsage();
            reqCts.Dispose();
            ctx.ActiveCts = null;
            return TurnStreamResult.MakeFailed(toolCallsThisTurn, limits.MaxIdenticalToolCalls);
        }
        } // end while (retry loop)

        reqCts.Dispose();
        ctx.ActiveCts = null;
        await StopSpinnerAsync();
        spinCts.Dispose();
        ReleaseInterjections(cancelled: false);

        // Keep the reply up to where it started looping, in what's shown and in what history keeps.
        if (hitRunawayOutput && runawayCut < sb.Length)
        {
            DropTrailingText(rawUpdates, sb.Length - runawayCut);
            sb.Length = runawayCut;
        }

        CommitUsage();
        ctx.LastActualContextTokens = turnFirstInputTokens;
        // Every model call this turn made, retried attempts included — they were real calls.
        if (callCounter is not null) toolRounds = callCounter.Calls - callsAtStart;

        return new TurnStreamResult(
            true, sb.ToString(), toolCallsThisTurn, fileChanges, toolRounds, capturedResults,
            turnInputTokens, turnOutputTokens, turnCacheReadTokens, turnUncachedInputTokens, turnFirstInputTokens, rawUpdates,
            hitConsecutiveFailureLimit, lastToolFailureDetail,
            hitRepeatedToolCallLimit, lastRepeatedToolCallDetail, repeatedToolCallLimit,
            hitTurnTokenBudget, hitRunawayOutput, anyToolFailed);
    }

    // Removes the last `count` characters of streamed text from the updates, newest first.
    internal static void DropTrailingText(List<ChatResponseUpdate> updates, int count)
    {
        for (var u = updates.Count - 1; u >= 0 && count > 0; u--)
        {
            var contents = updates[u].Contents;
            for (var c = contents.Count - 1; c >= 0 && count > 0; c--)
            {
                if (contents[c] is not TextContent { Text: { Length: > 0 } t }) continue;
                if (t.Length <= count)
                {
                    count -= t.Length;
                    contents.RemoveAt(c);
                }
                else
                {
                    contents[c] = new TextContent(t[..^count]);
                    count = 0;
                }
            }
        }
    }

    /// <summary>
    /// Extracts memories from the current history, saves them to the workspace, and removes the
    /// ones the extractor marked as merged, wrong or finished. On success
    /// (anything but unparseable output) records the turn as extracted and checkpoints the
    /// session, so neither the exit save nor a later resume re-extracts the same history.
    /// Throws when the model call fails, so callers can say so.
    /// </summary>
    internal static async Task<(int Saved, int Removed, bool ParseFailed)> ExtractMemoriesAsync(
        ReplSessionContext ctx, CancellationToken ct = default)
    {
        var history   = ctx.History.ToList();
        var turnIndex = ctx.TurnIndex;
        var memoryModelCfg = ReplFactory.MemoryModel(ctx);
        var mc = ctx.Factory.Create(memoryModelCfg);
        using var _ = mc as IDisposable;
        var existing             = await ctx.MemoryStore.LoadAllAsync(ctx.Cwd, ct);
        var (saved, removals, parseFailed) = await new MemoryExtractor(mc).ExtractAsync(history, existing, ct);
        foreach (var m in saved) await ctx.MemoryStore.SaveAsync(m, ctx.Cwd, sessionId: ctx.SessionId, ct: ct);
        var removed = 0;
        foreach (var name in removals)
            if (await ctx.MemoryStore.DeleteAsync(name, ctx.Cwd, ct)) removed++;
        if (saved.Count > 0 || removed > 0)
            ctx.MemoryCount = (await ctx.MemoryStore.LoadAllAsync(ctx.Cwd, ct)).Count;
        if (!parseFailed)
        {
            ctx.LastExtractedTurnIndex = turnIndex;
            await SaveSnapshotAsync(ctx);
        }
        return (saved.Count, removed, parseFailed);
    }

    /// <summary>"2 entries saved, 1 removed." — or null when nothing changed.</summary>
    internal static string? DescribeMemoryChanges(int saved, int removed)
    {
        var parts = new List<string>();
        if (saved > 0)   parts.Add($"{saved} entr{(saved == 1 ? "y" : "ies")} saved");
        if (removed > 0) parts.Add($"{removed} removed");
        return parts.Count == 0 ? null : string.Join(", ", parts) + ".";
    }

    /// <summary>True when the history holds turns whose memories haven't been extracted yet.</summary>
    internal static bool HasUnextractedTurns(ReplSessionContext ctx) =>
        ctx.TurnIndex > 0 && ctx.LastExtractedTurnIndex != ctx.TurnIndex;

    /// <summary>
    /// Saves memories before the history is thrown away (/clear, /switch, /provider setup, or
    /// compaction folding old turns into a summary), so those turns aren't lost to memory.
    /// Only with <c>memory.autoSave</c> on. Never throws. <paramref name="quiet"/> keeps it off the console, for callers that are
    /// showing their own progress line.
    /// </summary>
    internal static async Task SaveMemoriesBeforeDiscardAsync(
        ReplSessionContext ctx, bool quiet = false, CancellationToken ct = default)
    {
        if (ctx.UserCfg?.Memory?.AutoSave != true || !HasUnextractedTurns(ctx)) return;
        var show = !quiet && !ctx.JsonMode;
        try
        {
            if (show) AnsiConsole.Markup("[dim]saving memory…[/]");
            var (saved, removed, parseFailed) = await ExtractMemoriesAsync(ctx, ct);
            if (show)
            {
                ReplConsole.ClearLine(30);
                if (parseFailed)
                    AnsiConsole.MarkupLine("[dim](memory extraction returned unparseable output)[/]");
                else if (DescribeMemoryChanges(saved, removed) is { } changes)
                    AnsiConsole.MarkupLine($"[dim]Memory: {changes}[/]");
            }
        }
        catch (Exception ex)
        {
            if (show)
            {
                ReplConsole.ClearLine(30);
                AnsiConsole.MarkupLine(ex is OperationCanceledException
                    ? "[dim]Memory not saved: timed out.[/]"
                    : $"[dim]Memory not saved: {Markup.Escape(ex.Message)}[/]");
            }
        }
    }

    // How long the exit save may take before the session ends without it.
    private static readonly TimeSpan ExitExtractionTimeout = TimeSpan.FromSeconds(60);

    internal static async Task ExtractMemoriesOnExitAsync(ReplSessionContext ctx)
    {
        using var cts = new CancellationTokenSource(ExitExtractionTimeout);
        await SaveMemoriesBeforeDiscardAsync(ctx, ct: cts.Token);
    }

    // -------------------------------------------------------------------------
    // Static utilities
    // -------------------------------------------------------------------------

    // Guards against a trailing FunctionCallContent left unresolved when the underlying
    // stream ends without throwing right after a tool call — before its FunctionResultContent
    // ever arrives (e.g. a dropped connection mid tool-round). Providers require every
    // tool_use to be immediately followed by a matching tool_result, so an unrepaired
    // dangling call permanently 400s every subsequent turn ("tool_use ids were found
    // without tool_result blocks") — the malformed history never fixes itself. Safe to call
    // on a fully-paired history (no-op) and cheap enough to also run once after restoring
    // a snapshot, in case an earlier (unpatched) run already persisted one.
    internal static void RepairDanglingToolCalls(List<ChatMessage> history)
    {
        var pendingCallIds = new List<string>();
        foreach (var message in history)
        {
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call)
                    pendingCallIds.Add(call.CallId);
                else if (content is FunctionResultContent result)
                    pendingCallIds.Remove(result.CallId);
            }
        }

        if (pendingCallIds.Count == 0) return;

        var resultContents = pendingCallIds
            .Select(callId => (AIContent)new FunctionResultContent(
                callId, "[interrupted — turn ended before this tool call could run]"))
            .ToList();
        history.Add(new ChatMessage(ChatRole.Tool, resultContents));
    }

    /// <summary>
    /// The messages of the rounds that finished — up to and including the last tool result — out
    /// of a stream that was cut off. A tool result only streams in after its tool has run, so
    /// everything up to it really happened. What follows is a round still being generated: its
    /// partial text or calls would leave the history ending on a half-written assistant message.
    /// Empty when no tool result had arrived.
    /// </summary>
    internal static List<ChatMessage> CompletedRounds(List<ChatResponseUpdate> updates)
    {
        var messages = new List<ChatMessage>();
        messages.AddMessages(updates);
        var last = messages.FindLastIndex(m => m.Contents.OfType<FunctionResultContent>().Any());
        return last < 0 ? [] : messages[..(last + 1)];
    }

    // A chat near its compaction threshold whose cache has gone cold (the person was away) is compacted before the new
    // message: its next request misses the cache anyway, where compacting a turn or two later costs a miss of its own.
    private static async Task CompactWhileColdAsync(ReplSessionContext ctx, CancellationToken cancellationToken)
    {
        if (!(ctx.UserCfg?.Repl?.AutoCompact ?? true) || ctx.ContextTokenBudget <= 0) return;
        var tokens = Math.Max(ctx.LastActualContextTokens ?? 0, ctx.EstimateTokens());
        var used = (double)tokens / ctx.ContextTokenBudget;
        var meter = ctx.AdaptiveTrimTracker.Meter;
        var ttl = meter.Lifetimes?.TtlFor(ctx.ModelId);
        // Read before compacting: the summary call is a request of its own and resets the idle clock.
        var idle = meter.Idle;
        if (!ctx.AdaptiveTrimTracker.Policy.CompactWhileCold(used, ctx.Limits.AutoCompactThreshold, idle, ttl)) return;

        if (!ctx.JsonMode) AnsiConsole.Markup($"[dim]  ⚡ context is {used:P0} full and the prompt cache has expired — compacting now…[/]");
        var (compacted, error, beforeTok, afterTok) = await ReplCommands.CompactHistoryAsync(ctx, focus: null, cancellationToken, source: "cold_cache");
        if (!ctx.JsonMode) ReplConsole.ClearLine(120);
        await ctx.Emitter.EmitAsync(EventTypes.ContextWarning, turn: ctx.TurnIndex, payload: new
        {
            estimated_tokens = tokens,
            budget           = ctx.ContextTokenBudget,
            pct              = Math.Round(used, 3),
            auto_compact     = true,
            cold_cache       = true,
            idle_seconds     = (int)(idle?.TotalSeconds ?? 0),
            cache_ttl_seconds = (int)(ttl ?? ContextPolicy.DefaultCacheTtl).TotalSeconds,
            compacted,
            error,
        });
        if (!compacted)
        {
            if (error is "nothing_to_compact" or "cancelled") return;
            var why = $"Compaction while the cache was cold didn't run: {ReplCommands.CompactionFailureText(error)}.";
            if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "warning", text = why });
            else AnsiConsole.MarkupLine($"[red]  {Markup.Escape(why)}[/]");
            return;
        }

        ctx.ContextWarningShown    = false;
        ctx.TurnIndex              = 0;
        ctx.LastExtractedTurnIndex = -1;
        var note = $"Context was {used:P0} full and the prompt cache had expired — compacted ({beforeTok:N0} → {afterTok:N0} tok).";
        if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "warning", text = note });
        else AnsiConsole.MarkupLine($"[dim yellow]  ⚡ {Markup.Escape(note)}[/]");
    }

    // Returns the number of ChatMessage entries removed (0 when no trimming was needed).
    // Past the budget it drops turns down to the low-water mark, not just under the budget: dropping only the oldest
    // turn each time rewrote the start of the history on every turn once it was full, and the provider's prompt cache
    // then served nothing past the system prompt.
    internal static int TrimHistory(List<ChatMessage> history, int contextTokenBudget,
        double lowWaterRatio = CacheStableRequestView.DefaultLowWaterRatio)
    {
        static int EstimateMessage(ChatMessage m) =>
            TokenEstimator.EstimateTokens(m.Contents.Sum(AgentContextCompactionFilters.EstimateContentChars));

        var total = history.Sum(EstimateMessage);
        if (total <= contextTokenBudget) return 0;
        var target = (int)(contextTokenBudget * lowWaterRatio);

        int evictAt = history.Count > 0 && history[0].Role == ChatRole.System ? 1 : 0;
        // A compaction summary is all that's left of the turns before it, so the turns after it go first.
        if (evictAt < history.Count && history[evictAt].Role == ChatRole.User
            && ReplCommands.IsCompactedSummary(history[evictAt].Text))
        {
            evictAt++;
            while (evictAt < history.Count && history[evictAt].Role != ChatRole.User)
                evictAt++;
        }

        int removed = 0;
        while (total > target)
        {
            // Evict the oldest complete turn group (User + all following non-User
            // messages). Removing partial groups can leave orphaned FunctionCallContent
            // without a preceding User message, which is invalid for Anthropic.
            if (evictAt >= history.Count || history[evictAt].Role != ChatRole.User)
                break;

            int nextUserIdx = evictAt + 1;
            while (nextUserIdx < history.Count && history[nextUserIdx].Role != ChatRole.User)
                nextUserIdx++;

            // Always keep at least one turn group.
            if (nextUserIdx >= history.Count)
                break;

            int groupSize = nextUserIdx - evictAt;
            for (int i = 0; i < groupSize; i++)
            {
                total -= EstimateMessage(history[evictAt]);
                history.RemoveAt(evictAt);
                removed++;
            }
        }
        return removed;
    }

    internal static string BuildStepMessage(PlanStep step, int total)
    {
        var sb = new StringBuilder();
        sb.Append($"Execute step {step.Step} of {total}: {step.Description}");
        if (step.Tool      is not null) sb.Append($"\nExpected tool: {step.Tool}");
        if (step.Creates   is not null) sb.Append($"\nExpected artifact: {step.Creates}");
        if (step.Verifies  is not null) sb.Append($"\nVerification command (must exit 0): {step.Verifies}");
        if (step.DependsOn is { Length: > 0 })
            sb.Append($"\nDepends on: steps {string.Join(", ", step.DependsOn)} (already completed)");
        if (step.Tool is not null)
            sb.Append($"\n\nYou MUST call '{step.Tool}' for this step. Do NOT call any other tool that modifies files or state. Do NOT do work that belongs to a later step.");
        else
            sb.Append("\n\nCall only the tools needed for this step. Do NOT do work that belongs to a later step.");
        sb.Append("\n\nCRITICAL: Never fabricate or simulate tool output. Do not describe what the result would look like. If the action is genuinely not needed, say so in one sentence and call no tool. Otherwise, call the tool — the actual output will be shown automatically.");
        return sb.ToString();
    }

    // Write-class tools whose presence confirms the agent actually mutated state.
    // When none appear in a turn that contains mutation-claim language the agent may
    // have fabricated output — see the post-turn check in ExecuteAsync.
    private static readonly HashSet<string> MutationTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file", "patch_file", "edit_notebook", "create_directory", "delete_file",
        "move_file", "copy_file", "set_permissions", "shell_run",
        "git_commit", "git_add", "git_rebase",
        "write_docx", "write_xlsx", "write_pptx",
    };

    // Matches "I updated", "I've created", "I have fixed", "I just patched", etc.
    // First-person anchor prevents false positives when the agent is describing tool failures
    // or analysing third-party content that happens to mention file paths and past-tense verbs.
    private static readonly Regex FirstPersonMutationRegex = new(
        @"\bI(?:'ve| have| just)?\s+(updated|created|fixed|modified|patched|deleted|saved|written)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool ContainsMutationClaim(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (!FirstPersonMutationRegex.IsMatch(text)) return false;
        // Require a file-like reference so purely conversational "I fixed the explanation" doesn't fire.
        var lower = text.ToLowerInvariant();
        return lower.Contains('/') || lower.Contains('\\') ||
               lower.Contains(".md") || lower.Contains(".cs")   || lower.Contains(".py")  ||
               lower.Contains(".js") || lower.Contains(".ts")   || lower.Contains(".json") ||
               lower.Contains(".xml") || lower.Contains(".yaml") || lower.Contains(".txt") ||
               lower.Contains(".drawio") || lower.Contains(".sh") || lower.Contains(".toml") ||
               lower.Contains(".go")  || lower.Contains(".java") || lower.Contains(".rb")  ||
               lower.Contains(".rs")  || lower.Contains(".cpp")  || lower.Contains(".c")   ||
               lower.Contains(".h")   || lower.Contains(".html") || lower.Contains(".css") ||
               lower.Contains(".vue") || lower.Contains(".kt")   || lower.Contains(".swift");
    }

    /// <summary>
    /// What a file-mutating tool call would change — sigil (<c>A</c>dded / <c>M</c>odified / <c>D</c>eleted)
    /// and display path — or <c>null</c> for any other tool. The A-vs-M decision is made here, at call time,
    /// because that is before the write can have created the file.
    /// </summary>
    internal static (char Sigil, string Path)? DescribeFileChange(
        string toolName, IDictionary<string, object?>? args, string cwd)
    {
        var n = toolName.Replace("_", "").ToLowerInvariant();
        string? rawPath;
        char sigil;
        if (n is "writefile" or "patchfile" or "editnotebook" or "writedocx" or "writexlsx" or "writepptx")
        {
            rawPath = GetArg(args, "path");
            var abs = rawPath is null ? null
                : Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(cwd, rawPath);
            sigil = abs is not null && File.Exists(abs) ? 'M' : 'A';
        }
        else if (n is "createdirectory")  { rawPath = GetArg(args, "path");                                 sigil = 'A'; }
        else if (n is "deletefile" or "deletedirectory") { rawPath = GetArg(args, "path");                  sigil = 'D'; }
        else if (n is "copyfile")         { rawPath = GetArg(args, "destination") ?? GetArg(args, "path");  sigil = 'A'; }
        else if (n is "movefile")         { rawPath = GetArg(args, "destination");                          sigil = 'M'; }
        else return null;
        return string.IsNullOrWhiteSpace(rawPath) ? null : (sigil, MakeRelativePath(rawPath, cwd));
    }

    /// <summary>
    /// Moves the pending change for <paramref name="result"/>'s call into <paramref name="fileChanges"/> — but only
    /// when the tool did not fail. A denied or errored write leaves the file untouched, so reporting it as
    /// changed would tell the user something false.
    /// </summary>
    internal static void CommitFileChange(
        Dictionary<string, (char Sigil, string Path)> pending,
        FunctionResultContent result,
        List<(char Sigil, string Path)> fileChanges,
        HashSet<string> seen)
    {
        if (!pending.Remove(result.CallId ?? string.Empty, out var change)) return;
        if (IsToolFailure(result)) return;
        if (seen.Add(change.Path)) fileChanges.Add(change);
    }

    // Recognises the codebase-wide failure-signalling conventions plugins use in their string
    // results — PluginResult's bracketed tags (ProcessHelper.cs) plus ProcessResult.ToPluginOutput's
    // "[EXIT n]" prefix, which only ever appears on a non-zero exit — in addition to a hard .NET
    // exception during invocation. Anything else, including plain "[OK]"/"[INFO]" results and
    // un-prefixed raw success output (e.g. ordinary shell stdout), counts as a success and resets
    // the consecutive-failure streak. Not exhaustive — a handful of plugins don't route through
    // PluginResult — but it covers the common, high-traffic failure paths (shell, filesystem, git,
    // http) without requiring every plugin to adopt a shared result envelope.
    private static readonly string[] ToolFailurePrefixes =
        ["[ERROR]", "[FAIL]", "[DENIED]", "[NOT FOUND]", "[TIMEOUT]", "[EXIT "];

    internal static bool IsToolFailure(FunctionResultContent funcResult) =>
        funcResult.Exception is not null || IsToolFailureText(funcResult.Result?.ToString());

    // Shared with ReplToolLoopGuard so its "one failure from the cutoff" notice and this class's
    // consecutive-failure counter can never disagree about what a failure is.
    internal static bool IsToolFailureText(string? text) =>
        text is not null && (ToolFailurePrefixes.Any(p => text.StartsWith(p, StringComparison.Ordinal)) ||
                             McpToolResult.TryRead(text, out _, out var isError) && isError);

    // True when the turn's accumulated text so far ends inside an unclosed **bold**
    // span (an odd number of "**" markers). Only called right before a round-boundary
    // paragraph break would be inserted, so the occasional full-buffer scan is cheap —
    // it happens once per round, not once per streamed chunk.
    private static bool HasOpenBoldSpan(StringBuilder sb)
    {
        var count = 0;
        for (var i = 0; i + 1 < sb.Length; i++)
        {
            if (sb[i] == '*' && sb[i + 1] == '*')
            {
                count++;
                i++; // skip the second '*' so "***" counts as one pair, not two overlapping ones
            }
        }
        return count % 2 == 1;
    }

    private static string? GetArg(IDictionary<string, object?>? args, string key)
    {
        if (args is null) return null;
        return args.TryGetValue(key, out var v) ? v?.ToString() : null;
    }

    private static string MakeRelativePath(string path, string cwd)
    {
        try { return DisplayPath.Relative(Path.GetFullPath(path, cwd), cwd); }
        catch { return path; }
    }

}
