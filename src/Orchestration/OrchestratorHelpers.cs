using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Agents;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Orchestration;

internal static class OrchestratorHelpers
{
    // How many recent agent messages to scan for routing keywords or signals.
    internal const int AgentMessageLookback = 3;

    // Inject a loop-warning message when the same agent has been invoked this many
    // consecutive turns without completing its task.
    internal const int ConsecutiveTurnWarningThreshold = 5;

    internal static TokenUsage? ExtractUsage(AgentResponse response)
    {
        if (response.Usage is null) return null;

        var usage        = response.Usage;
        var inputTokens  = (int)(usage.InputTokenCount  ?? 0L);
        var outputTokens = (int)(usage.OutputTokenCount ?? 0L);
        var cost         = usage.CostUsd();

        if (inputTokens == 0 && outputTokens == 0 && cost is null) return null;

        var read  = usage.CacheReadTokens();
        var write = usage.CacheWriteTokens();
        var knowsCache = read > 0 || write > 0;
        return new TokenUsage(inputTokens, outputTokens)
        {
            PromptTokens     = knowsCache ? usage.PromptTokens() : null,
            CacheReadTokens  = knowsCache ? read : null,
            CacheWriteTokens = knowsCache ? write : null,
            CostUsd          = cost,
            CostReported     = usage.CostReported(),
        };
    }

    internal static IReadOnlyList<ToolCallRecord>? ExtractToolCalls(
        IList<ChatMessage> messages,
        ILogger? logger = null,
        string agentName = AgentNames.Unknown)
    {
        var calls   = new List<(string CallId, string Name, string? ArgsSummary, int ArgsCharCount, string? Command)>();
        var results = new Dictionary<string, bool>(StringComparer.Ordinal);

        try
        {
            foreach (var msg in messages)
            {
                foreach (var content in msg.Contents)
                {
                    if (content is FunctionCallContent fc)
                    {
                        var argsJson     = fc.Arguments is null ? "" : JsonSerializer.Serialize(fc.Arguments);
                        var argsCharCount = argsJson.Length;
                        var command = fc.Name.Contains("shell_run", StringComparison.OrdinalIgnoreCase)
                            ? Validation.HistoryHelpers.CommandOf(fc.Arguments)
                            : null;
                        calls.Add((fc.CallId ?? fc.Name, fc.Name, ToolCallHelper.SummarizeArgs(fc.Arguments), argsCharCount, command));
                    }
                    else if (content is FunctionResultContent fr)
                    {
                        var key  = fr.CallId ?? string.Empty;
                        var text = fr.Result?.ToString() ?? string.Empty;
                        var ok   = !text.StartsWith("[ERROR]",     StringComparison.Ordinal)
                                && !text.StartsWith("[DENIED]",    StringComparison.Ordinal)
                                && !text.StartsWith("[TIMEOUT]",   StringComparison.Ordinal)
                                && !text.StartsWith("[NOT FOUND]", StringComparison.Ordinal)
                                && !text.StartsWith("[EXIT ",      StringComparison.Ordinal);
                        if (!string.IsNullOrEmpty(key)) results[key] = ok;

                        if (!ok && logger is not null)
                        {
                            var toolName = calls.LastOrDefault(c => c.CallId == key).Name ?? key;
                            // Debug: the turn's output already marks the call as failed.
                            var firstLine = text.Split('\n', 2)[0].TrimEnd('\r');
                            var preview   = firstLine.Length > 60 ? firstLine[..57] + "…" : firstLine;
                            logger.LogDebug(
                                "[{Agent}] Tool '{Tool}' failed: {ResultPreview}",
                                agentName, toolName, preview);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex,
                "[{Agent}] Failed to parse tool calls from agent response — tool call records will be incomplete.",
                agentName);
        }

        if (calls.Count == 0) return null;

        return calls
            .Select(c => new ToolCallRecord(
                c.Name,
                c.ArgsSummary,
                results.TryGetValue(c.CallId, out var s) ? s : true,
                c.ArgsCharCount,
                c.Command))
            .ToList();
    }

    internal static string? GetArg(IReadOnlyDictionary<string, object?>? args, string key)
    {
        if (args is null || !args.TryGetValue(key, out var val)) return null;
        return val?.ToString();
    }

    // Same lookup as GetArg, but against FunctionCallContent.Arguments' actual declared type
    // (IDictionary<string, object?>) — avoids an unchecked cast to IReadOnlyDictionary that
    // would throw InvalidCastException if a future Arguments implementation didn't also
    // implement IReadOnlyDictionary. Kept separate from GetArg (rather than overloaded) because
    // FunctionInvocationContext.Arguments is the concrete AIFunctionArguments type, which
    // implements both interfaces — an overload on IDictionary would make its call sites
    // ambiguous.
    private static string? GetHandoffArg(IDictionary<string, object?>? args, string key)
    {
        if (args is null || !args.TryGetValue(key, out var val)) return null;
        return val?.ToString();
    }

    /// <summary>The <c>report</c> argument of a handoff call in <paramref name="msg"/>, if any.</summary>
    // Reasoning models often write their verdict only in reasoning and reply with a bare tool call;
    // the argument gives text-reading checks something to read either way.
    internal static string? HandoffReport(ChatMessage msg)
    {
        foreach (var fc in msg.Contents.OfType<FunctionCallContent>())
            if (string.Equals(fc.Name, HandoffPlugin.FunctionName, StringComparison.OrdinalIgnoreCase)
                && GetHandoffArg(fc.Arguments, HandoffPlugin.ReportArgumentName) is { } report
                && !string.IsNullOrWhiteSpace(report))
                return report;
        return null;
    }

    /// <summary>A turn's handoff, read from its calls as a live run reads them: null when the turn called no handoff.</summary>
    internal static HandoffRecord? TurnHandoff(IList<ChatMessage> messages)
    {
        // In the latest message that calls handoff, selection takes the first call naming a route and the directive
        // lookup the first call.
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var calls = messages[i].Contents.OfType<FunctionCallContent>()
                .Where(fc => string.Equals(fc.Name, HandoffPlugin.FunctionName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (calls.Count == 0) continue;
            var route = calls.Select(fc => GetHandoffArg(fc.Arguments, HandoffPlugin.ArgumentName))
                .FirstOrDefault(r => r is { Length: > 0 });
            return new HandoffRecord(route, TryExtractDirective(calls[0]), TurnReport(messages));
        }
        return null;
    }

    /// <summary>The <c>report</c> of the last handoff call in a turn's messages that passed one.</summary>
    internal static string? TurnReport(IList<ChatMessage> messages)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
            if (HandoffReport(messages[i]) is { } report)
                return report;
        return null;
    }

    // A replayed turn is only its text: its tool calls, handoff directive and report, and its full reply, stay in the
    // saved turn, which is kept beside the message instead. Never in it, so no provider is sent them and the
    // history's text stays what was replayed.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ChatMessage, AgentMessage> Replayed = new();

    /// <summary>Records that <paramref name="msg"/> replays <paramref name="prior"/>: an agent's turn, or the routing signal compaction kept of one.</summary>
    internal static void MarkReplayed(ChatMessage msg, AgentMessage prior)
    {
        if (prior.Role == MessageRole.Assistant || IsHandoff(prior))
            Replayed.AddOrUpdate(msg, prior);
    }

    /// <summary>The saved turn <paramref name="msg"/> replays, or null for a message made in this run.</summary>
    internal static AgentMessage? ReplayedTurn(ChatMessage msg) => Replayed.TryGetValue(msg, out var prior) ? prior : null;

    /// <summary>The route of the handoff in the saved turn <paramref name="msg"/> replays.</summary>
    internal static string? ReplayedRoute(ChatMessage msg) => ReplayedTurn(msg) is { } turn ? SavedRoute(turn) : null;

    /// <summary>The tool calls of the saved turn <paramref name="msg"/> replays; none for a message made in this run.</summary>
    internal static IReadOnlyList<ToolCallRecord> ReplayedToolCalls(ChatMessage msg) => ReplayedTurn(msg)?.ToolCalls ?? [];

    /// <summary>The route a saved turn handed off on.</summary>
    internal static string? SavedRoute(AgentMessage turn)
    {
        if (turn.Handoff is { } handoff) return handoff.Route;

        // A turn saved before HandoffRecord: only the call's summary is left, which names the route when it came first.
        var prefix = $"{HandoffPlugin.ArgumentName}=";
        return turn.ToolCalls?.FirstOrDefault(tc =>
                string.Equals(tc.Name, HandoffPlugin.FunctionName, StringComparison.OrdinalIgnoreCase))?.ArgsSummary is { } s
            && s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && s[prefix.Length..].Trim() is { Length: > 0 } route
            ? route
            : null;
    }

    /// <summary>Whether a saved turn called <c>handoff</c>.</summary>
    internal static bool IsHandoff(AgentMessage turn) =>
        turn.Handoff is not null
        || turn.ToolCalls?.Any(tc => string.Equals(tc.Name, HandoffPlugin.FunctionName, StringComparison.OrdinalIgnoreCase)) == true;

    // Builds an AgentDirective from a handoff() FunctionCallContent's optional structured
    // arguments (goal/background/constraints). Returns null when the call omitted `goal` —
    // callers fall back to legacy marker-message behavior in that case.
    internal static AgentDirective? TryExtractDirective(FunctionCallContent fc)
    {
        var args = fc.Arguments;
        var goal = GetHandoffArg(args, HandoffPlugin.GoalArgumentName);
        if (string.IsNullOrWhiteSpace(goal)) return null;

        var background  = GetHandoffArg(args, HandoffPlugin.BackgroundArgumentName);
        var constraints = GetHandoffArg(args, HandoffPlugin.ConstraintsArgumentName);

        return new AgentDirective
        {
            Goal        = goal.Trim(),
            Background  = string.IsNullOrWhiteSpace(background) ? null : background.Trim(),
            Constraints = string.IsNullOrWhiteSpace(constraints)
                ? []
                : constraints.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        };
    }

    /// <summary>The branch results a join agent is waiting on: the merge after the last parallel marker naming it, until another agent works.</summary>
    internal static IReadOnlyList<ChatMessage> PendingBranchResults(string agentName, IList<ChatMessage> history)
    {
        for (int i = history.Count - 1; i >= 0; i--)
        {
            var msg = history[i];
            if (msg.Role == ChatRole.Assistant && !string.Equals(msg.AuthorName, agentName, StringComparison.OrdinalIgnoreCase))
                return [];
            if (msg.Role != ChatRole.User || ParallelJoinOf(msg.Text) is not { } join) continue;
            if (!string.Equals(join, agentName, StringComparison.OrdinalIgnoreCase)) return [];

            var results = new List<ChatMessage>();
            for (int j = i + 1; j < history.Count && history[j].Role == ChatRole.User; j++)
            {
                var text = history[j].Text ?? "";
                if (text.StartsWith("[fuseraft: ", StringComparison.Ordinal) && !text.StartsWith("[fuseraft: parallel merge", StringComparison.Ordinal))
                    break;
                results.Add(history[j]);
            }
            return results;
        }
        return [];
    }

    /// <summary>True for a "[fuseraft: A → B]"-style transition marker; corrections and other injected messages are not.</summary>
    internal static bool IsTransitionMarker(ChatMessage msg) =>
        msg.Role == ChatRole.User
        && msg.Text is { } text
        && text.StartsWith("[fuseraft: ", StringComparison.Ordinal)
        && text.EndsWith(']');

    /// <summary>
    /// Index of the first message of the current agent's visit: just after the last transition marker
    /// or another agent's reply. Corrections don't end a visit, so evidence from the agent's earlier
    /// tries at the same handoff still counts.
    /// </summary>
    internal static int CurrentVisitStart(IList<ChatMessage> history)
    {
        string? agent = null;
        for (int i = history.Count - 1; i >= 0; i--)
        {
            var msg = history[i];
            if (IsTransitionMarker(msg)) return i + 1;
            if (msg.Role != ChatRole.Assistant || string.IsNullOrEmpty(msg.AuthorName)) continue;
            agent ??= msg.AuthorName;
            if (!string.Equals(agent, msg.AuthorName, StringComparison.OrdinalIgnoreCase)) return i + 1;
        }
        return 0;
    }

    // The join agent named by a "[fuseraft: A → parallel(B, C) → J]" marker, or null for any other text.
    internal static string? ParallelJoinOf(string? text)
    {
        if (text is null || !text.StartsWith("[fuseraft: ", StringComparison.Ordinal) || !text.EndsWith(']')) return null;
        var at = text.LastIndexOf(") → ", StringComparison.Ordinal);
        return at > 0 && text.Contains(" → parallel(", StringComparison.Ordinal) ? text[(at + 4)..^1] : null;
    }

    // Scans the tail of history for the most recent handoff() call and extracts its directive,
    // if any. Used where a directive must be recovered after the fact (e.g. at context-assembly
    // time) rather than at the moment the FunctionCallContent is first observed.
    internal static AgentDirective? FindLastDirective(IReadOnlyList<ChatMessage> history, int lookback = AgentMessageLookback)
    {
        for (int i = history.Count - 1, scanned = 0; i >= 0 && scanned < lookback; i--)
        {
            if (ReplayedTurn(history[i]) is { } replayed && IsHandoff(replayed))
                return replayed.Handoff?.Directive;
            foreach (var item in history[i].Contents)
            {
                if (item is FunctionCallContent fc &&
                    string.Equals(fc.Name, HandoffPlugin.FunctionName, StringComparison.OrdinalIgnoreCase))
                {
                    // Stop at the most recent handoff() call regardless of whether it carried a
                    // directive (i.e. declared `goal`). An older handoff's goal/background was
                    // addressed to a *different* recipient and must not be resurrected here.
                    return TryExtractDirective(fc);
                }
            }
            if (history[i].Role == ChatRole.Assistant) scanned++;
        }
        return null;
    }

    // Counts how many consecutive assistant turns from agentName appear at the tail of
    // history, stopping at any user message or a different agent's turn.
    internal static int CountConsecutiveAgentTurns(IList<ChatMessage> history, string agentName)
    {
        int consecutive = 0;
        for (int i = history.Count - 1; i >= 0; i--)
        {
            var msg = history[i];
            if (msg.Role == ChatRole.Tool) continue;
            if (string.IsNullOrEmpty(msg.Text)) continue;
            if (msg.Role == ChatRole.User) break;
            if (!string.Equals(msg.AuthorName, agentName, StringComparison.OrdinalIgnoreCase)) break;
            consecutive++;
        }
        return consecutive;
    }

    // Removes ``` code-fenced blocks from a string, keeping surrounding prose.
    internal static string StripCodeFences(string text)
    {
        var sb   = new System.Text.StringBuilder();
        bool in_ = false;
        foreach (var line in text.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                in_ = !in_;
                continue;
            }
            if (!in_) sb.AppendLine(line);
        }
        return sb.ToString();
    }
}
