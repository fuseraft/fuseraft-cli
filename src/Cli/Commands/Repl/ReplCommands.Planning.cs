using Microsoft.Extensions.AI;
using fuseraft.Infrastructure.Agents;
using Spectre.Console;
using fuseraft.Core;
using fuseraft.Core.Models;

namespace fuseraft.Cli.Commands.Repl;

internal static partial class ReplCommands
{
    // Leads the user-role message that /compact leaves in place of the summarised history;
    // ReplReplay matches on it to know earlier turns were folded into a summary.
    // Says plainly that this is the same conversation, summarized: "from previous session" framed it as a handoff to
    // take over, and models answered it by calling the compact tool again.
    internal const string CompactedContextPrefix = "[Earlier messages in this conversation, summarized to save context]";
    // What sessions saved before that wording carry.
    internal const string LegacyCompactedContextPrefix = "[Compacted context from previous session]";

    /// <summary>True for the user-role message /compact leaves in place of the summarised history, either wording.</summary>
    internal static bool IsCompactedSummary(string? text) =>
        text is not null &&
        (text.StartsWith(CompactedContextPrefix, StringComparison.Ordinal) ||
         text.StartsWith(LegacyCompactedContextPrefix, StringComparison.Ordinal));

    /// <summary>The summary's own text, without the compaction prefix.</summary>
    internal static string StripCompactedPrefix(string text) =>
        text.StartsWith(CompactedContextPrefix, StringComparison.Ordinal)       ? text[CompactedContextPrefix.Length..].Trim()
        : text.StartsWith(LegacyCompactedContextPrefix, StringComparison.Ordinal) ? text[LegacyCompactedContextPrefix.Length..].Trim()
        : text;

    // -------------------------------------------------------------------------
    // /plan
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdPlanAsync(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            if (ctx.CurrentPlan is null)
            {
                AnsiConsole.MarkupLine("[dim]No plan. Use[/] [bold]/plan <task>[/] [dim]to create one.[/]");
            }
            else
            {
                AnsiConsole.MarkupLine($"[dim]Current plan ({ctx.CurrentPlan.Length} steps):[/]");
                AnsiConsole.WriteLine();
                foreach (var ps in ctx.CurrentPlan)
                {
                    AnsiConsole.MarkupLine($"  [bold]{ps.Step}.[/] {Markup.Escape(ps.Description)}");
                    if (ps.Tool    is not null) AnsiConsole.MarkupLine($"       [dim]tool: {Markup.Escape(ps.Tool)}[/]");
                    if (ps.Creates is not null) AnsiConsole.MarkupLine($"       [dim]creates: {Markup.Escape(ps.Creates)}[/]");
                }
            }
            return CommandResult.Continue;
        }

        var planPrompt =
            $"Think through the following task and output a plan as a JSON array only. " +
            $"No prose before or after — output ONLY valid JSON starting with '[' and ending with ']'. " +
            $"Each element MUST have: \"step\" (integer), \"description\" (string, the action to take), " +
            $"and \"tool\" (string, the exact name of the tool you will call for this step — e.g. " +
            $"list_files, read_file, patch_file, shell_run, git_add, git_commit). " +
            $"Optionally include \"creates\" (path of a file or directory you will create, relative to " +
            $"the working directory). " +
            $"Focus on intentful actions only — no defensive steps like verifying CWD or reading files back." +
            $"\n\nTask: {arg}";

        ctx.CurrentPlanRequest = arg;
        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/plan", task = arg });
        return CommandResult.Send(planPrompt, capturePlan: true);
    }

    // -------------------------------------------------------------------------
    // /execute
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdExecuteAsync(ReplSessionContext ctx)
    {
        if (ctx.CurrentPlan is null)
        {
            AnsiConsole.MarkupLine("[dim]No plan to execute. Use[/] [bold]/plan <task>[/] [dim]to create one first.[/]");
            return CommandResult.Continue;
        }

        ctx.ExecutionQueue.Clear();
        var ordered = TopologicalSort(ctx.CurrentPlan);
        var total   = ordered.Length;
        foreach (var ps in ordered)
            ctx.ExecutionQueue.Enqueue((ps, total));
        ctx.CurrentPlan = null;

        AnsiConsole.MarkupLine($"[dim]Executing {total}-step plan…[/]");
        AnsiConsole.WriteLine();
        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/execute", steps = total });
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /resume
    // -------------------------------------------------------------------------

    private static CommandResult CmdResume(ReplSessionContext ctx)
    {
        if (ctx.HaltedAt is null)
        {
            // Not a chat's resume: someone who knows fuseraft --resume types this to get yesterday's chat back.
            AnsiConsole.MarkupLine("[dim]/resume continues a halted /plan step, and no plan is halted. " +
                                   "To continue an earlier chat: /sessions, then /switch <id>.[/]");
            return CommandResult.Continue;
        }
        var (step, total) = ctx.HaltedAt.Value;
        ctx.ExecutionQueue.Enqueue((step, total));
        while (ctx.HaltedRemaining.Count > 0) ctx.ExecutionQueue.Enqueue(ctx.HaltedRemaining.Dequeue());
        ctx.HaltedAt = null;
        ctx.HaltedToolCalls.Clear();
        AnsiConsole.MarkupLine($"[dim]Resuming from step {step.Step} of {total}…[/]");
        AnsiConsole.WriteLine();
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /recover
    // -------------------------------------------------------------------------

    private static CommandResult CmdRecover(ReplSessionContext ctx)
    {
        if (ctx.HaltedAt is null)
        {
            AnsiConsole.MarkupLine("[dim]No halted plan to recover.[/]");
            return CommandResult.Continue;
        }
        var (step, total) = ctx.HaltedAt.Value;
        var toolsCalledStr = ctx.HaltedToolCalls.Count > 0
            ? string.Join(", ", ctx.HaltedToolCalls)
            : "none";

        AnsiConsole.MarkupLine($"[dim]  Halted step:[/] {step.Step} of {total} — {Markup.Escape(step.Description)}");
        if (step.Tool is not null)
        {
            AnsiConsole.MarkupLine($"[dim]  Expected tool:[/] {Markup.Escape(step.Tool)}");
            AnsiConsole.MarkupLine($"[dim]  Tools called:[/]  {Markup.Escape(toolsCalledStr)}");
        }
        AnsiConsole.WriteLine();

        ctx.RecoveryHint =
            $"[Recovery] Step {step.Step} of {total} previously failed: {step.Description}." +
            (step.Tool is not null
                ? $" Expected tool: {step.Tool}. Tools actually called: {toolsCalledStr}."
                : string.Empty) +
            " Diagnose the issue before retrying.";

        ctx.ExecutionQueue.Enqueue((step, total));
        while (ctx.HaltedRemaining.Count > 0) ctx.ExecutionQueue.Enqueue(ctx.HaltedRemaining.Dequeue());
        ctx.HaltedAt = null;
        ctx.HaltedToolCalls.Clear();
        AnsiConsole.MarkupLine($"[dim]Recovery context set. Retrying from step {step.Step}…[/]");
        AnsiConsole.WriteLine();
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /compact
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdCompactAsync(
        ReplSessionContext ctx, string arg, CancellationToken cancellationToken)
    {
        var nonSystem = ctx.History.Where(m => m.Role != ChatRole.System).ToList();
        if (nonSystem.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]Nothing to compact — no conversation turns yet.[/]");
            return CommandResult.Continue;
        }

        if (!ctx.JsonMode) AnsiConsole.Markup("[dim]compacting…[/]");

        var (success, errorReason, _, _) = await CompactHistoryAsync(ctx, arg, cancellationToken);

        if (!ctx.JsonMode) ReplConsole.ClearLine(30);

        if (!success)
        {
            if (errorReason == "cancelled")
                AnsiConsole.MarkupLine("[dim](cancelled)[/]");
            else if (errorReason == "empty")
                AnsiConsole.MarkupLine("[yellow]Compaction returned empty output — history unchanged.[/]");
            else if (errorReason == "nothing_to_compact")
                AnsiConsole.MarkupLine("[dim]Nothing to compact — recent history already fits within the preserved window.[/]");
            else if (errorReason == "not_smaller")
                AnsiConsole.MarkupLine("[yellow]Compaction didn't shrink the history — keeping it as-is rather than risking lost context for no gain.[/]");
            else
                AnsiConsole.MarkupLine($"[red]✗ Compaction failed:[/] {Markup.Escape(errorReason ?? "unknown error")}");
            return CommandResult.Continue;
        }

        // /compact resets the displayed turn counter so status lines restart from 1.
        ctx.TurnIndex = 0;
        ctx.LastExtractedTurnIndex = -1;

        if (ctx.JsonMode)
            ReplJsonBridge.Emit(new { type = "compacted" });
        else
            AnsiConsole.MarkupLine("[dim]Earlier messages summarized to save context.[/]");
        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/compact", arg });
        return CommandResult.Continue;
    }

    /// <summary>
    /// Why the model's compact tool shouldn't compact now, or null when it should. Below the auto-compaction threshold a
    /// compaction only paraphrases away detail the model still has room for, and fuseraft compacts on its own above it;
    /// models called the tool unprompted, even right after a compaction.
    /// </summary>
    internal static string? CompactionNotNeeded(ReplSessionContext ctx)
    {
        var used      = (double)ctx.EstimateTokens() / ctx.ContextTokenBudget;
        var threshold = ctx.Limits.AutoCompactThreshold;
        return used < threshold
            ? $"Not compacted: the context is {used:P0} of its budget, and fuseraft compacts it automatically at {threshold:P0}. " +
              "Nothing to do here; carry on with the user's request."
            : null;
    }

    /// <summary>Why a compaction didn't happen, in words, for the error reason <see cref="CompactHistoryAsync"/> returned.</summary>
    internal static string CompactionFailureText(string? reason) => reason switch
    {
        "nothing_to_compact" => "the recent messages alone fill it, so there's nothing older to summarize",
        "not_smaller"        => "a summary wouldn't have made it smaller",
        "empty"              => "the summary came back empty",
        _                    => reason ?? "unknown error",
    };

    /// <summary>False when running /compact again can't help: the history as it stands has nothing to fold.</summary>
    internal static bool CompactionCouldSucceedLater(string? reason) => reason is not ("nothing_to_compact" or "not_smaller");

    private static int EstimateMessageListTokens(IEnumerable<ChatMessage> messages) =>
        messages.Sum(m => TokenEstimator.EstimateTokens(m.Contents.Sum(AgentContextCompactionFilters.EstimateContentChars)));

    // Returns the index in `history` where the verbatim "preserve recent" tail should begin —
    // the start of a User-led turn group (mirrors ReplTurn.TrimHistory's grouping: a User
    // message plus every following non-User message, so a tool call's FunctionCallContent is
    // never separated from its FunctionResultContent, which providers reject). Walks backward
    // from the end, accumulating whole groups until at least `preserveTokens` are covered —
    // always keeps at least the single most recent group, even when preserveTokens is 0.
    // A most recent group larger than the window on its own (an agentic task run as one long turn) is split instead,
    // at the start of a tool round, so its older rounds can be summarized: kept whole, it left nothing to compact.
    internal static int FindPreserveTailStart(List<ChatMessage> history, int sysEnd, int preserveTokens)
    {
        static int Tokens(ChatMessage m) =>
            TokenEstimator.EstimateTokens(m.Contents.Sum(AgentContextCompactionFilters.EstimateContentChars));

        var groupStarts = new List<int>();
        for (int i = sysEnd; i < history.Count; i++)
            if (history[i].Role == ChatRole.User) groupStarts.Add(i);

        if (groupStarts.Count == 0) return history.Count;

        // A round starts at an assistant message right after a tool result, so every result in the kept tail has its
        // call there too, and the tail follows the summary's user message as an assistant turn.
        var lastStart = groupStarts[^1];
        int recent = 0;
        for (int i = history.Count - 1; i > lastStart; i--)
        {
            recent += Tokens(history[i]);
            if (recent >= preserveTokens && history[i].Role == ChatRole.Assistant && history[i - 1].Role == ChatRole.Tool)
                return i;
        }

        int total = 0;
        int keepFromGroup = groupStarts.Count;
        for (int g = groupStarts.Count - 1; g >= 0; g--)
        {
            int groupEnd = g + 1 < groupStarts.Count ? groupStarts[g + 1] : history.Count;
            for (int i = groupStarts[g]; i < groupEnd; i++)
                total += Tokens(history[i]);
            keepFromGroup = g;
            if (total >= preserveTokens) break;
        }

        // A pasted log or file bigger than the window is summarized, not kept: kept word for word it filled the
        // budget on its own, every later compaction found nothing older to fold, and the trim dropped it with the summary.
        var start = groupStarts[keepFromGroup];
        var oversized = OversizedMessageTokens(preserveTokens);
        while (start + 1 < history.Count && history[start].Role == ChatRole.User && Tokens(history[start]) > oversized)
            start++;
        return start;
    }

    /// <summary>Tokens above which a user message counts as pasted material rather than a request to keep word for word.</summary>
    internal static int OversizedMessageTokens(int preserveTokens) => Math.Max(preserveTokens, 2_000);

    /// <summary><paramref name="text"/> cut to about <paramref name="maxChars"/>: its start and end at line breaks, and a note of what was left out.</summary>
    internal static string KeepStartAndEnd(string text, int maxChars, string why = " when the conversation was compacted")
    {
        if (text.Length <= maxChars) return text;
        var half = Math.Max(1, maxChars / 2);

        var headEnd = text.LastIndexOf('\n', half - 1);
        if (headEnd < half / 2) headEnd = half;
        var tailStart = text.IndexOf('\n', text.Length - half);
        if (tailStart < 0 || tailStart > text.Length - half / 2) tailStart = text.Length - half;
        else tailStart++;

        var omitted = text.AsSpan(headEnd, tailStart - headEnd);
        var lines = omitted.Count('\n');
        return $"{text[..headEnd].TrimEnd()}\n\n" +
               $"[… {lines:N0} lines ({omitted.Length:N0} characters) left out here{why} …]\n\n" +
               text[tailStart..];
    }

    // The instructions every compaction summary gets, after the one sentence that says what to summarize.
    private static string CompactionPrompt(string scope, string suffix) =>
        scope +
        "Quote word for word each request and instruction the user gave in the conversation above, including how they " +
        "asked to be answered. This message is not one of them: don't quote or describe it, or present writing this " +
        "handoff as the user's request. " +
        "Material the user pasted, such as a log, command output or a file, is not a request: say what it was and quote " +
        "only the lines that matter, such as the errors. " +
        "Reference file paths and symbols by name rather than quoting their full content. " +
        "Redact any sensitive values such as API keys or passwords. " +
        "For any facts about files, code, or system state that the assistant stated WITHOUT a corresponding tool call " +
        "in that same turn (e.g. claimed a file exists, described code contents, or reported a command result without " +
        "calling read_file / shell_run / grep_file etc.), do NOT include them as established facts. " +
        "Instead write: [UNVERIFIED ASSUMPTION: <one-line description>]. " +
        "Facts confirmed by actual tool output are verified and should be stated normally." +
        suffix;

    /// <summary>
    /// The session's last request, when a summary can start from it: it holds this conversation, on the session's model,
    /// the provider served part of it from cache and it's still warm, and both the end of what's summarized and the start
    /// of the preserved tail are in it. <paramref name="stopAt"/> is how the tail's first message begins, for the prompt.
    /// </summary>
    internal static LastRequests.Request? CachedSummaryRequest(
        ReplSessionContext ctx, IReadOnlyList<ChatMessage> toSummarize, IReadOnlyList<ChatMessage> preservedTail, out string stopAt)
    {
        stopAt = string.Empty;
        if (ctx.AdaptiveTrimTracker.WarmLastRequest() is not { SeesHistory: true, CacheReadTokens: > 0 } last) return null;
        if (!string.Equals(last.ModelId, ctx.ModelId, StringComparison.OrdinalIgnoreCase)) return null;

        var lastSummarized = toSummarize.Select(m => m.Text?.Trim()).LastOrDefault(t => t is { Length: >= 20 });
        if (lastSummarized is not null && !LastRequests.Holds(last, lastSummarized)) return null;

        var tailStart = preservedTail.Select(m => m.Text?.Trim()).FirstOrDefault(t => t is { Length: >= 20 });
        if (tailStart is null || !LastRequests.Holds(last, tailStart)) return null;
        var firstLine = tailStart.ReplaceLineEndings(" ");
        stopAt = firstLine.Length <= 120 ? firstLine : firstLine[..120] + "…";
        return last;
    }

    /// <summary>The session's options with its tools as declarations only and tool calls turned off, or null with no tools.</summary>
    internal static ChatOptions? SummaryCallOptions(ChatOptions? session)
    {
        if (session?.Tools is not { Count: > 0 } tools) return null;
        var options = session.Clone();
        options.Tools = [.. tools.Select(t => t is AIFunction f ? f.AsDeclarationOnly() : t)];
        options.ToolMode = ChatToolMode.None;
        return options;
    }

    // Oversized user messages go to the summarizer as their start and end, so the summary call fits where the
    // conversation no longer did.
    private static ChatMessage BoundOversizedUserMessage(ChatMessage m, int oversizedTokens)
    {
        if (m.Role != ChatRole.User) return m;
        var maxChars = TokenEstimator.EstimateChars(oversizedTokens);
        var text = m.Text ?? string.Empty;
        if (text.Length <= maxChars) return m;
        var contents = new List<AIContent> { new TextContent(KeepStartAndEnd(text, maxChars)) };
        contents.AddRange(m.Contents.Where(c => c is not TextContent));
        return new ChatMessage(ChatRole.User, contents) { AuthorName = m.AuthorName };
    }

    /// <summary>
    /// Core compaction logic shared by the /compact command and the compact_context tool.
    /// Summarises everything older than a verbatim recent tail via LLM, replaces ctx.History
    /// with [system?, summary, ...preserved tail], and resets per-turn metrics. Returns
    /// (success, errorReason, tokensBefore, tokensAfter).
    /// </summary>
    internal static async Task<(bool Success, string? ErrorReason, int BeforeEst, int AfterEst)>
        CompactHistoryAsync(
            ReplSessionContext ctx, string? focus, CancellationToken cancellationToken,
            string source = "manual")
    {
        if (ctx.Hooks is { } hooks && await hooks.PreCompactAsync(source == "manual" ? "manual" : "auto", cancellationToken) is { } keep)
            focus = string.IsNullOrWhiteSpace(focus) ? keep : $"{focus}\n\n{keep}";
        var beforeEst = ctx.EstimateTokens();

        var sys    = ctx.History.FirstOrDefault(m => m.Role == ChatRole.System);
        int sysEnd = ctx.History.Count > 0 && ctx.History[0].Role == ChatRole.System ? 1 : 0;

        // A fraction of the budget (default 0.20, ReplLimits.PreserveTailRatio) is kept verbatim as the most
        // recent whole turn-groups rather than folded into the summary — mirrors Cline's preserveRecentTokens
        // (fixed 20k / 128k ≈ 15.6%) scaled to fuseraft's per-model budget. Exists so a session that just made
        // several tool calls doesn't have that work paraphrased away right when it's most likely to still matter.
        var preserveTokens = (int)(ctx.ContextTokenBudget * ctx.Limits.PreserveTailRatio);
        var tailStart       = FindPreserveTailStart(ctx.History, sysEnd, preserveTokens);
        var toSummarize     = ctx.History.Skip(sysEnd).Take(tailStart - sysEnd).ToList();
        var preservedTail   = ctx.History.Skip(tailStart).ToList();
        var oversizedTokens = OversizedMessageTokens(preserveTokens);
        // Split inside a turn: the request it's answering would only survive as the summary's paraphrase. A pasted log
        // is quoted as its start and end only; the summary covers the rest.
        var requestInProgress = tailStart < ctx.History.Count && ctx.History[tailStart].Role != ChatRole.User
            ? ctx.History.Take(tailStart).LastOrDefault(m => m.Role == ChatRole.User)?.Text
            : null;
        if (IsCompactedSummary(requestInProgress))
            requestInProgress = null;
        if (requestInProgress is not null)
            requestInProgress = KeepStartAndEnd(requestInProgress, TokenEstimator.EstimateChars(oversizedTokens / 2));

        // Recent history alone already fits the preserved window — nothing old enough to
        // fold into a summary, so don't spend an LLM call summarising nothing.
        if (toSummarize.Count == 0) return (false, "nothing_to_compact", beforeEst, beforeEst);

        fuseraft.Infrastructure.Context.RequestSession.Id.Value = ctx.SessionId;

        var focusNote = string.IsNullOrWhiteSpace(focus) ? string.Empty : $"\n\nFocus for the next session: {focus}";
        var compactionPrompt = CompactionPrompt(
            "Summarize the conversation above concisely. Your summary replaces those messages in this same conversation, " +
            "so the work can carry on from it. " +
            "Include: what was being worked on, key decisions and findings, and the state as of the last message above. " +
            "The conversation continues past that point, and those later messages are kept word for word after this handoff, " +
            "so don't list next steps or describe work as not yet done: the later messages show what happened next. ",
            focusNote);

        // The request the session sent last holds this whole conversation, the preserved tail included, and the provider
        // has just cached it. Sent again with the prompt after it, the summary reads all of it from the cache; built from
        // the history instead, it shares only the system prompt and tools with anything cached, since the newest request
        // that ended where the summarized part ends was sent before the whole tail, and trimming may have changed it since.
        var cached = CachedSummaryRequest(ctx, toSummarize, preservedTail, out var stopAt);
        var cachedPrompt = cached is null ? null : CompactionPrompt(
            $"Summarize the conversation above, up to the message that begins \"{stopAt}\", concisely. Your summary replaces " +
            "the messages before that one in this same conversation, so the work can carry on from it. " +
            "Include: what was being worked on, key decisions and findings, and the state just before that message. " +
            "That message and everything after it are kept word for word after this handoff, so don't summarize them, list " +
            "next steps or describe work as not yet done: those messages show what happened next. ",
            focusNote + "\n\nReply with the summary as plain text. Don't call a tool.");

        // Sent with the conversation's own system prompt and tools, the summary call starts with the prefix the
        // provider just cached; without them it shared nothing with it and was billed whole. The tools are
        // declarations only, so the function-invocation loop can't run one mid-summary.
        var messages = new List<ChatMessage>();
        if (sys is not null) messages.Add(sys);
        messages.AddRange(toSummarize.Select(m => BoundOversizedUserMessage(m, oversizedTokens)));
        messages.Add(new ChatMessage(ChatRole.User, compactionPrompt));
        var summaryOptions = SummaryCallOptions(ctx.ChatOptions);

        // The summary replaces the older turns, so save their memories first. It runs alongside
        // the summary call and must finish before ctx.History changes, since it reads (and
        // checkpoints) the history as it stands now.
        var memorySave = ReplTurn.SaveMemoriesBeforeDiscardAsync(ctx, quiet: true, cancellationToken);
        try
        {
            return await ReplaceWithSummaryAsync();
        }
        finally
        {
            await memorySave;
        }

        async Task<string> SummarizeAsync(ChatOptions? options) =>
            (await ctx.Client.GetResponseAsync(messages, options, cancellationToken)).Text ?? string.Empty;

        async Task<string> SummarizeFromCacheAsync()
        {
            if (cached is null) return string.Empty;
            try { return (await LastRequests.ResendAsync(cached, cachedPrompt!, cancellationToken)).Text?.Trim() ?? string.Empty; }
            catch (OperationCanceledException) { throw; }
            catch { return string.Empty; }
        }

        async Task<(bool, string?, int, int)> ReplaceWithSummaryAsync()
        {
            string summary;
            try
            {
                summary = await SummarizeFromCacheAsync();
                // Route through ctx.Client rather than a bare ctx.Factory.Create client: this call
                // fires exactly when history is largest (75%+ of budget, or a forced post-overflow
                // recovery), so it needs the same AgentMiddlewareBuilder adaptive-trim-and-retry
                // protection normal turns get. Its tools are declarations only, so the wrapped
                // FunctionInvokingChatClient never invokes one mid-summarization.
                if (string.IsNullOrWhiteSpace(summary))
                    summary = await SummarizeAsync(summaryOptions);
                // Some providers reject a "none" tool choice (Bedrock's has none); without tools the call still works,
                // it just isn't cached.
                if (string.IsNullOrWhiteSpace(summary) && summaryOptions is not null)
                    summary = await SummarizeAsync(null);
            }
            catch (OperationCanceledException) { return (false, "cancelled", 0, 0); }
            catch (Exception ex) when (summaryOptions is not null)
            {
                try { summary = await SummarizeAsync(null); }
                catch (OperationCanceledException) { return (false, "cancelled", 0, 0); }
                catch (Exception retryEx)          { return (false, $"{retryEx.Message} (first attempt: {ex.Message})", 0, 0); }
            }
            catch (Exception ex)               { return (false, ex.Message,   0, 0); }

            if (string.IsNullOrWhiteSpace(summary)) return (false, "empty", 0, 0);

            var candidate = new List<ChatMessage>();
            if (sys is not null) candidate.Add(sys);
            candidate.Add(new ChatMessage(ChatRole.User, $"{CompactedContextPrefix}\n\n{summary}" +
                (string.IsNullOrWhiteSpace(requestInProgress) ? "" : $"\n\nThe request being worked on, word for word:\n{requestInProgress}")));
            candidate.AddRange(preservedTail);

            // Acceptance bar (mirrors Cline's overflow-recovery contract): a compaction that
            // doesn't actually shrink the history isn't worth the fidelity loss + LLM round-trip
            // it cost — reject it and leave ctx.History untouched rather than silently accepting
            // a "compaction" that made things worse or no better.
            var afterMsgTokens  = EstimateMessageListTokens(candidate);
            var beforeMsgTokens = EstimateMessageListTokens(ctx.History);
            if (afterMsgTokens >= beforeMsgTokens)
                return (false, "not_smaller", beforeEst, afterMsgTokens);

            await memorySave;
            ctx.History.Clear();
            ctx.History.AddRange(candidate);
            // The last request holds the conversation the summary just replaced; another compaction can't start from it.
            ctx.AdaptiveTrimTracker.LastRequests.Clear();

            ctx.PrevTurnTokenEstimate = 0;
            ctx.PrevCtxEstimate       = 0;
            ctx.TurnTokenDeltas.Clear();
            ctx.ContextWarningShown   = false;
            // The provider's count was for the history before this summary; left in place, it reads as still full.
            ctx.LastActualContextTokens = null;
            ctx.ResetPlanState();

            var afterEst = ctx.EstimateTokens();
            await ctx.Emitter.EmitAsync(EventTypes.Compaction, payload: new
            {
                source,
                before_tokens = beforeEst,
                after_tokens  = afterEst,
                focus,
            });
            return (true, null, beforeEst, afterEst);
        }
    }

    // -------------------------------------------------------------------------
    // Topological sort for plan execution order
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns <paramref name="steps"/> in dependency order using Kahn's algorithm.
    /// Steps with no <c>DependsOn</c> or with already-satisfied dependencies are emitted
    /// first; within the same dependency tier, steps are ordered by their original step
    /// number. Falls back to the original order if a cycle is detected.
    /// </summary>
    private static PlanStep[] TopologicalSort(PlanStep[] steps)
    {
        if (steps.All(s => s.DependsOn is not { Length: > 0 }))
            return steps;

        // Build index tolerating duplicate step numbers — last writer wins.
        var byId       = new Dictionary<int, PlanStep>();
        var inDegree   = new Dictionary<int, int>();
        var dependents = new Dictionary<int, List<int>>();
        foreach (var s in steps)
        {
            byId[s.Step]       = s;
            inDegree[s.Step]   = 0;
            dependents[s.Step] = new List<int>();
        }

        foreach (var step in steps.Where(s => s.DependsOn is { Length: > 0 }))
        {
            foreach (var dep in step.DependsOn!)
            {
                if (!byId.ContainsKey(dep)) continue;
                inDegree[step.Step]++;
                dependents[dep].Add(step.Step);
            }
        }

        var queue  = new Queue<int>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key).OrderBy(id => id));
        var result = new List<PlanStep>(steps.Length);

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            result.Add(byId[id]);
            foreach (var dep in dependents[id].OrderBy(x => x))
            {
                if (--inDegree[dep] == 0)
                    queue.Enqueue(dep);
            }
        }

        return result.Count == steps.Length ? [.. result] : steps;
    }
}
