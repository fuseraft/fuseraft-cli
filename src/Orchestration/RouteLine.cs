using fuseraft.Core.Models.Orchestration;

namespace fuseraft.Orchestration;

/// <summary>
/// The route name an agent ends its reply with, on a line of its own, to hand off (an ACP agent or a check step does).
/// History keeps it, because routing reads it there; what people read leaves it out, since the handoff is shown anyway.
/// </summary>
public static class RouteLine
{
    /// <summary>Every route name in the team's flow.</summary>
    public static IReadOnlyCollection<string> Signals(OrchestrationConfig config) =>
        config.Selection.StateMachine?.States.Values
            .SelectMany(s => s.Transitions)
            .Select(t => t.Signal?.Trim())
            .OfType<string>()
            .Where(s => s.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
        ?? [];

    /// <summary><paramref name="content"/> without its last line when that line is only one of <paramref name="signals"/>.</summary>
    public static string Hide(string content, IReadOnlyCollection<string> signals)
    {
        if (signals.Count == 0 || string.IsNullOrWhiteSpace(content)) return content;
        var text = content.TrimEnd();
        var start = text.LastIndexOf('\n') + 1;
        // Same normalising as the selector's own-line match: markdown emphasis around the name doesn't count.
        var last = text[start..].Trim().Replace("*", "").Replace("_", "").Trim();
        if (!signals.Any(s => string.Equals(s, last, StringComparison.OrdinalIgnoreCase))) return content;
        return text[..start].TrimEnd();
    }
}
