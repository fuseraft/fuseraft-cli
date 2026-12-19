using System.Text;
using Microsoft.Extensions.AI;
using fuseraft.Core.Models;

namespace fuseraft.Orchestration.Context;

/// <summary>
/// Enforces a sliding window over tool-result messages in a context list.
///
/// <para>
/// When the cumulative estimated token cost of all <see cref="FunctionResultContent"/>
/// items in <paramref name="context"/> exceeds <see cref="ContextBudgetConfig.MaxToolResultTokens"/>,
/// the oldest results beyond the last <see cref="ContextBudgetConfig.InTurnToolWindow"/>
/// are replaced with one-line tombstones of the form:
/// <c>[tool result — evicted after tool window exceeded]</c>
/// </para>
///
/// <para>
/// The trimmer operates only on the slice passed to the LLM; the canonical shared history
/// maintained by <c>AgentOrchestrator</c> is never modified. This preserves the full audit
/// trail while preventing tool-result token accumulation from growing unboundedly within
/// a single agent invocation.
/// </para>
/// </summary>
public static class ToolResultWindowTrimmer
{
    // Characters per token estimate — consistent with the rest of the codebase.
    private const int CharsPerToken = 4;
    // Keep previews small so many evictions do not create a second token spike.
    private const int PreviewChars = 160;
    private const int PreviewToolLimit = 3;
    private const int MaxManifestEvictedLabels = 5;

    internal const string TombstonePrefix = "[tool result — evicted";

    private static readonly string[] s_labelKeys = ["path", "command", "query", "content", "name"];

    /// <summary>
    /// Returns a new list with old tool results tombstoned when the budget is exceeded,
    /// or returns <paramref name="context"/> unchanged when trimming is not needed.
    ///
    /// <para>
    /// Each tombstone names the evicted tool and includes a short content preview so
    /// the model can judge whether to re-read with a targeted range, without fetching
    /// the full result again.
    /// </para>
    /// </summary>
    public static IList<ChatMessage> Apply(IList<ChatMessage> context, ContextBudgetConfig budget)
    {
        var (trimmed, _, _) = ApplyCore(context, budget);
        return trimmed;
    }

    /// <summary>
    /// Applies the tool-result window budget and returns a context manifest alongside
    /// the trimmed message list. The manifest is non-null only when evictions occurred;
    /// it lists active tool results and superseded (evicted) ones so the model knows
    /// which reads are still available and which must be re-issued with targeted ranges.
    /// </summary>
    /// <param name="pins">Results the person pinned, which are never evicted.</param>
    /// <param name="byUse">Evict by use (see <see cref="fuseraft.Infrastructure.Context.ContextUse.CutOrder"/>) rather than oldest first.</param>
    /// <param name="evictions">
    /// One agent's evictions across its turns: what an earlier turn evicted stays evicted with the same tombstone, and an
    /// eviction goes down to a low-water mark, so the agent's request prefix changes only when a new batch is evicted.
    /// The manifest is returned only for a call that evicted something new.
    /// </param>
    public static (IList<ChatMessage> Messages, string? Manifest) ApplyWithManifest(
        IList<ChatMessage> context,
        ContextBudgetConfig budget,
        fuseraft.Infrastructure.Context.ContextPins? pins = null,
        bool byUse = false,
        ToolResultEvictions? evictions = null)
    {
        var (trimmed, callLabels, evicted) = ApplyCore(context, budget, pins, byUse, evictions);
        if (!evicted) return (trimmed, null);

        var activeCount = 0;
        var superseded = new List<string>();

        foreach (var msg in trimmed)
        {
            foreach (var fr in msg.Contents.OfType<FunctionResultContent>())
            {
                var callId = fr.CallId ?? "unknown";
                var label = callLabels.GetValueOrDefault(callId, callId);
                var result = fr.Result?.ToString() ?? "";

                if (result.StartsWith(TombstonePrefix, StringComparison.Ordinal))
                {
                    if (superseded.Count < MaxManifestEvictedLabels)
                        superseded.Add(label);
                }
                else
                {
                    activeCount++;
                }
            }
        }

        if (activeCount == 0 && superseded.Count == 0) return (trimmed, null);

        var sb = new StringBuilder();
        sb.AppendLine("[Context Manifest]");
        sb.AppendLine();
        sb.AppendLine($"Tool results retained: {activeCount}");
        sb.AppendLine($"Older tool results evicted: {trimmed.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Count(fr => (fr.Result?.ToString() ?? string.Empty).StartsWith(TombstonePrefix, StringComparison.Ordinal))}");

        if (superseded.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Most recent evicted:");
            foreach (var s in superseded) sb.AppendLine($"- {s}");
        }

        sb.AppendLine();
        sb.Append("Re-read targeted ranges if needed.");
        return (trimmed, sb.ToString().TrimEnd());
    }

    // Returns (trimmed list, callLabels map, evicted flag). The flag is true only when this call evicted something new;
    // the list can still carry earlier evictions' tombstones when it's false.
    private static (IList<ChatMessage> Trimmed, Dictionary<string, string> CallLabels, bool Evicted)
        ApplyCore(IList<ChatMessage> context, ContextBudgetConfig budget,
            fuseraft.Infrastructure.Context.ContextPins? pins = null, bool byUse = false,
            ToolResultEvictions? evictions = null)
    {
        if (budget.MaxToolResultTokens <= 0) return (context, [], false);

        // Pass 1: collect budget info and build callId → label map for enriched tombstones.
        var resultMessages = new List<(int MsgIdx, int EstTokens)>();
        int totalEstTokens = 0;
        var callLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hasEarlierEviction = false;

        for (int i = 0; i < context.Count; i++)
        {
            var msg = context[i];

            foreach (var call in msg.Contents.OfType<FunctionCallContent>())
                if (call.CallId is not null)
                    callLabels[call.CallId] = FormatCallLabel(call);

            int resultChars = 0;
            var allEvicted = true;
            foreach (var fr in msg.Contents.OfType<FunctionResultContent>())
            {
                if (evictions?.TryGet(fr.CallId, out var stone) == true)
                {
                    resultChars += stone.Length;
                    hasEarlierEviction = true;
                }
                else
                {
                    resultChars += fr.Result?.ToString()?.Length ?? 0;
                    allEvicted = false;
                }
            }
            if (resultChars > 0)
            {
                int est = resultChars / CharsPerToken;
                if (!allEvicted) resultMessages.Add((i, est));
                totalEstTokens += est;
            }
        }

        var evictIndices = new HashSet<int>();
        if (totalEstTokens > budget.MaxToolResultTokens)
        {
            // Evict only as many oldest results as needed to get back under budget (with evictions to remember them,
            // down to the low-water mark, so the next turns grow without evicting again).
            // Always keep at least the last InTurnToolWindow results verbatim.
            var target = evictions is null
                ? budget.MaxToolResultTokens
                : (int)(budget.MaxToolResultTokens * ToolResultEvictions.LowWaterRatio);
            int retainCount = Math.Max(0, budget.InTurnToolWindow);
            int protectedStart = Math.Max(0, resultMessages.Count - retainCount);

            var order = Enumerable.Range(0, protectedStart).ToList();
            if (pins is not null || byUse)
            {
                var byIndex = Enumerable.Range(0, protectedStart).ToDictionary(i => resultMessages[i].MsgIdx);
                order = [.. fuseraft.Infrastructure.Context.ContextUse
                    .CutOrder(context, [.. byIndex.Keys], pins, byUse)
                    .Select(msgIdx => byIndex[msgIdx])];
            }

            int runningTokens = totalEstTokens;
            foreach (var i in order)
            {
                if (runningTokens <= target) break;
                evictIndices.Add(resultMessages[i].MsgIdx);
                runningTokens -= resultMessages[i].EstTokens;
            }
        }

        if (evictIndices.Count == 0 && !hasEarlierEviction) return (context, callLabels, false);

        // Pass 2: build trimmed list with enriched tombstones.
        var trimmed = new List<ChatMessage>(context.Count);
        int previewedResults = 0;
        foreach (var msg in context)
        {
            var evictNow = evictIndices.Contains(trimmed.Count);
            if (evictNow || (hasEarlierEviction && msg.Contents.OfType<FunctionResultContent>().Any(fr => evictions!.TryGet(fr.CallId, out _))))
            {
                // Replace tool result content with tombstones; keep function-call
                // content intact so the model can still see what was requested.
                var tombstoned = new List<AIContent>();
                foreach (var item in msg.Contents)
                {
                    if (item is FunctionResultContent fr)
                    {
                        var callId = fr.CallId ?? "unknown";
                        if (evictions?.TryGet(fr.CallId, out var earlier) == true)
                        {
                            tombstoned.Add(new FunctionResultContent(callId, earlier));
                            continue;
                        }
                        if (!evictNow)
                        {
                            tombstoned.Add(item);
                            continue;
                        }

                        var label = callLabels.GetValueOrDefault(callId, callId);
                        var content = fr.Result?.ToString() ?? "";
                        var excerpt = previewedResults < PreviewToolLimit
                            ? BuildPreview(content)
                            : string.Empty;

                        var tombstone = string.IsNullOrEmpty(excerpt)
                            ? $"{TombstonePrefix}: {label}. Re-read with targeted ranges if needed.]"
                            : $"{TombstonePrefix}: {label}. Preview: \"{excerpt}\". Re-read with targeted ranges if needed.]";

                        tombstoned.Add(new FunctionResultContent(callId, tombstone));
                        evictions?.Remember(fr.CallId, tombstone);
                        previewedResults++;
                    }
                    else
                    {
                        tombstoned.Add(item);
                    }
                }
                trimmed.Add(new ChatMessage(msg.Role, tombstoned) { AuthorName = msg.AuthorName });
            }
            else
            {
                trimmed.Add(msg);
            }
        }

        return (trimmed, callLabels, evictIndices.Count > 0);
    }

    private static string BuildPreview(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return string.Empty;

        var normalized = content.Trim();
        return normalized.Length > PreviewChars
            ? normalized[..PreviewChars].TrimEnd() + "…"
            : normalized;
    }

    private static string FormatCallLabel(FunctionCallContent call)
    {
        var name = call.Name ?? "tool";
        if (call.Arguments is null || call.Arguments.Count == 0) return name;

        foreach (var key in s_labelKeys)
        {
            if (call.Arguments.TryGetValue(key, out var val) && val is string s)
                return $"{name}({(s.Length > 50 ? s[..50] + "…" : s)})";
        }

        var first = call.Arguments.Values.FirstOrDefault()?.ToString() ?? "";
        return string.IsNullOrEmpty(first) ? name
            : $"{name}({(first.Length > 50 ? first[..50] + "…" : first)})";
    }
}

/// <summary>The tool results one agent's earlier turns evicted, and the tombstone each was sent as.</summary>
public sealed class ToolResultEvictions
{
    /// <summary>How far below the budget an eviction goes, as with the in-turn request view.</summary>
    internal const double LowWaterRatio = fuseraft.Infrastructure.Agents.CacheStableRequestView.DefaultLowWaterRatio;

    private readonly Dictionary<string, string> _tombstones = new(StringComparer.Ordinal);

    internal bool TryGet(string? callId, out string tombstone)
    {
        tombstone = string.Empty;
        return callId is not null && _tombstones.TryGetValue(callId, out tombstone!);
    }

    internal void Remember(string? callId, string tombstone)
    {
        if (callId is not null) _tombstones[callId] = tombstone;
    }
}
