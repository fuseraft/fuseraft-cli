using System.Text;
using fuseraft.Core.Models;

namespace fuseraft.Orchestration.Context;

/// <summary>Lists the tool calls in a run of messages, so a compaction summary knows what agents actually did.</summary>
public static class ToolTrace
{
    /// <summary>Builds a compact tool-trace block from <see cref="AgentMessage.ToolCalls"/>, or null when there were none.</summary>
    public static string? BuildBlock(IReadOnlyList<AgentMessage> messages)
    {
        if (messages.Count == 0) return null;

        var sb     = new StringBuilder();
        bool any   = false;

        foreach (var msg in messages)
        {
            if (msg.ToolCalls is not { Count: > 0 } calls) continue;
            foreach (var call in calls)
            {
                var icon    = call.Succeeded ? "✓" : "✗";
                var argPart = string.IsNullOrWhiteSpace(call.ArgsSummary)
                    ? string.Empty
                    : $"({call.ArgsSummary})";
                sb.AppendLine($"  Turn {msg.TurnIndex + 1} [{msg.AgentName}]: {icon} {call.Name}{argPart}");
                any = true;
            }
        }

        if (!any) return null;

        return "[TOOL CALL TRACE — what agents actually did]\n" + sb.ToString().TrimEnd();
    }
}
