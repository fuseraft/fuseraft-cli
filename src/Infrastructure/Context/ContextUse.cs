using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Context;

/// <summary>Orders tool results for trimming by use: unnamed first, then named longest ago, young last, pinned never.</summary>
public static class ContextUse
{
    /// <summary>A result this many assistant messages old or newer is still young: the model may not have used it yet.</summary>
    public const int YoungAssistantMessages = 3;

    /// <summary>The candidate indices in the order they should be cut (oldest first when not <paramref name="byUse"/>), without those the pins keep.</summary>
    public static List<int> CutOrder(IList<ChatMessage> messages, IReadOnlyList<int> candidates, ContextPins? pins = null, bool byUse = true) =>
        [.. Rank(messages, candidates, pins, byUse).OrderBy(r => r.Group).ThenBy(r => r.LastUse).ThenBy(r => r.Index).Select(r => r.Index)];

    /// <summary>The call ids of results in <paramref name="candidates"/> that name a path, are past their first few replies, and that nothing after them has named.</summary>
    public static HashSet<string> Unused(IList<ChatMessage> messages, IReadOnlyList<int> candidates)
    {
        var calls = Calls(messages);
        var (mentions, assistantAfter) = Mentions(messages);
        var unused = new HashSet<string>(StringComparer.Ordinal);
        foreach (var index in candidates)
        {
            if (assistantAfter[index + 1] < YoungAssistantMessages) continue;
            foreach (var result in messages[index].Contents.OfType<FunctionResultContent>())
            {
                var anchors = calls.TryGetValue(result.CallId, out var c) ? ContextMeter.AnchorsOf(c) : [];
                if (anchors.Length > 0 && LastUse(mentions, index, anchors) < 0) unused.Add(result.CallId);
            }
        }
        return unused;
    }

    private static Dictionary<string, FunctionCallContent> Calls(IList<ChatMessage> messages)
    {
        var calls = new Dictionary<string, FunctionCallContent>(StringComparer.Ordinal);
        foreach (var m in messages)
            foreach (var call in m.Contents.OfType<FunctionCallContent>())
                calls[call.CallId] = call;
        return calls;
    }

    private static int LastUse(string[] mentions, int index, string[] anchors)
    {
        for (var j = mentions.Length - 1; j > index; j--)
            if (mentions[j].Length > 0 && anchors.Any(a => mentions[j].Contains(a, StringComparison.Ordinal)))
                return j;
        return -1;
    }

    private static (string[] Mentions, int[] AssistantAfter) Mentions(IList<ChatMessage> messages)
    {
        // Text a later message names things in: its own text and its calls' arguments.
        var mentions = new string[messages.Count];
        var assistantAfter = new int[messages.Count + 1];
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var m = messages[i];
            assistantAfter[i] = assistantAfter[i + 1] + (m.Role == ChatRole.Assistant ? 1 : 0);
            mentions[i] = m.Role == ChatRole.Assistant
                ? string.Join("\n", m.Contents.Select(c => c switch
                {
                    TextContent t        => t.Text,
                    FunctionCallContent f => string.Join(" ", (f.Arguments ?? new Dictionary<string, object?>()).Values
                                                 .Select(v => v is System.Text.Json.JsonElement j ? j.ToString() : v?.ToString())),
                    _                    => null,
                }).Where(s => !string.IsNullOrEmpty(s)))
                : string.Empty;
        }
        return (mentions, assistantAfter);
    }

    private static List<(int Index, int Group, int LastUse)> Rank(
        IList<ChatMessage> messages, IReadOnlyList<int> candidates, ContextPins? pins, bool byUse)
    {
        var calls = Calls(messages);
        var (mentions, assistantAfter) = Mentions(messages);
        var ranked = new List<(int Index, int Group, int LastUse)>();
        foreach (var index in candidates)
        {
            var anchors = messages[index].Contents.OfType<FunctionResultContent>()
                .SelectMany(r => calls.TryGetValue(r.CallId, out var c) ? ContextMeter.AnchorsOf(c) : [])
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (pins is not null && pins.IsPinned(anchors)) continue;
            if (!byUse)
            {
                ranked.Add((index, 0, index));
                continue;
            }

            if (assistantAfter[index + 1] < YoungAssistantMessages)
            {
                ranked.Add((index, 2, index));
                continue;
            }

            var lastUse = anchors.Length > 0 ? LastUse(mentions, index, anchors) : -1;
            ranked.Add(lastUse < 0 ? (index, 0, index) : (index, 1, lastUse));
        }

        return ranked;
    }
}
