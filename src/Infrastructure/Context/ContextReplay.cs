using fuseraft.Infrastructure.Agents;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Context;

/// <summary>What one policy would have sent for a recorded chat.</summary>
public sealed record ContextReplayResult
{
    public required string Policy { get; init; }
    public int  Requests             { get; init; }
    public long SentTokens           { get; init; }
    /// <summary>Tokens each request shared, message for message, with the one before it: what a warm prompt cache would serve.</summary>
    public long CacheableTokens      { get; init; }
    public int  CutResults           { get; init; }
    public long CutTokens            { get; init; }
    /// <summary>Cut results whose file or path a later message in the recording named: likely needed again.</summary>
    public int  NeededAfterCut       { get; init; }
    public long NeededAfterCutTokens { get; init; }
    /// <summary>Re-fetches in the recording whose earlier copy this policy had cut.</summary>
    public int  Refetches            { get; init; }
    public long RefetchTokens        { get; init; }

    public double CacheableShare => SentTokens > 0 ? (double)CacheableTokens / SentTokens : 0;
}

/// <summary>Replays a recorded chat's requests through the real trimming under a policy, without calling a model.</summary>
public static class ContextReplay
{
    private const string Conversation = "replay";

    /// <summary>Replays <paramref name="history"/> with a <paramref name="budgetTokens"/> budget under <paramref name="mode"/>.</summary>
    public static async Task<ContextReplayResult> RunAsync(
        IReadOnlyList<ChatMessage> history, int budgetTokens, ContextPolicyMode mode,
        int maxInTurnToolPairs = 12, CancellationToken ct = default)
    {
        var policy = new ContextPolicy { Mode = mode };
        var meter = new ContextMeter();
        var byUse = mode == ContextPolicyMode.Adaptive;
        var view = new CacheStableRequestView((stored, target, token) => AgentContextCompactionFilters.TrimNearBudget(
                AgentContextCompactionFilters.DropSupersededContent(stored), maxInTurnToolPairs, target, triggerChars: 0, token, byUse: byUse),
            policy: policy, time: new FrozenTime());
        var budgetChars = Math.Max(1, fuseraft.Core.TokenEstimator.EstimateChars(budgetTokens));

        var calls = new Dictionary<string, FunctionCallContent>(StringComparer.Ordinal);
        foreach (var call in history.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
            calls[call.CallId] = call;

        IReadOnlyList<ChatMessage>? previous = null;
        long sentChars = 0, cacheableChars = 0;
        var cutAt = new Dictionary<string, int>(StringComparer.Ordinal);
        var originalChars = new Dictionary<string, int>(StringComparer.Ordinal);
        var requests = 0;

        for (var i = 1; i < history.Count; i++)
        {
            if (history[i].Role != ChatRole.Assistant) continue;
            if (history[i - 1].Role == ChatRole.User && requests > 0)
            {
                var (turn, session) = meter.EndTurn();
                policy.Adapt(turn, session);
            }

            var stored = history.Take(i).ToList();
            meter.ObserveStored(Conversation, stored);
            var sent = await view.RenderAsync(Conversation, stored, budgetChars, ct);
            meter.ObserveSent(Conversation, sent);
            requests++;

            var chars = AgentContextCompactionFilters.EstimateTotalChars(sent);
            sentChars += chars;
            if (previous is not null) cacheableChars += SharedPrefixChars(previous, sent);
            previous = sent;

            // Some providers number calls per response, so a call id can repeat across a chat.
            var sentResults = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var r in sent.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
                sentResults[r.CallId] = fuseraft.Core.ToolResultText.ToStringOrDefault(r.Result);
            foreach (var result in stored.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
            {
                var text = fuseraft.Core.ToolResultText.ToStringOrDefault(result.Result);
                originalChars.TryAdd(result.CallId, text.Length);
                if (cutAt.ContainsKey(result.CallId)) continue;
                if (!sentResults.TryGetValue(result.CallId, out var sentText) || sentText != text)
                    cutAt[result.CallId] = i;
            }
        }

        int needed = 0;
        long neededChars = 0, cutChars = 0;
        foreach (var (callId, at) in cutAt)
        {
            var size = originalChars.GetValueOrDefault(callId);
            cutChars += size;
            if (!calls.TryGetValue(callId, out var call)) continue;
            var anchors = ContextMeter.AnchorsOf(call);
            if (anchors.Length == 0) continue;
            if (history.Skip(at).Any(m => m.Role == ChatRole.Assistant && Mentions(m, anchors)))
            {
                needed++;
                neededChars += size;
            }
        }

        var totals = meter.Snapshot();
        return new ContextReplayResult
        {
            Policy               = mode == ContextPolicyMode.Adaptive ? "adaptive" : "fixed",
            Requests             = requests,
            SentTokens           = Tokens(sentChars),
            CacheableTokens      = Tokens(cacheableChars),
            CutResults           = cutAt.Count,
            CutTokens            = Tokens(cutChars),
            NeededAfterCut       = needed,
            NeededAfterCutTokens = Tokens(neededChars),
            Refetches            = totals.Refetches,
            RefetchTokens        = totals.RefetchTokens,
        };
    }

    private static long Tokens(long chars) => chars / fuseraft.Core.TokenEstimator.CharsPerToken;

    private static bool Mentions(ChatMessage message, string[] anchors) =>
        message.Contents.Any(c => c switch
        {
            TextContent t         => anchors.Any(a => t.Text.Contains(a, StringComparison.Ordinal)),
            FunctionCallContent f => (f.Arguments ?? new Dictionary<string, object?>()).Values
                .Select(v => v is System.Text.Json.JsonElement j ? j.ToString() : v?.ToString() ?? "")
                .Any(v => anchors.Any(a => v.Contains(a, StringComparison.Ordinal))),
            _ => false,
        });

    private static long SharedPrefixChars(IReadOnlyList<ChatMessage> previous, IReadOnlyList<ChatMessage> current)
    {
        long chars = 0;
        for (var i = 0; i < Math.Min(previous.Count, current.Count); i++)
        {
            if (RequestPrefixTracker.Hash(previous[i]) != RequestPrefixTracker.Hash(current[i])) break;
            chars += current[i].Contents.Sum(AgentContextCompactionFilters.EstimateContentChars);
        }
        return chars;
    }

    // Recordings carry no timing, so replay never sees the cache go cold.
    private sealed class FrozenTime : TimeProvider
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
