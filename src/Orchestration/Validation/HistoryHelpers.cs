using Microsoft.Extensions.AI;

namespace fuseraft.Orchestration.Validation;

internal static class HistoryHelpers
{
    internal static bool MatchesPattern(string command, string pattern) =>
        pattern.Split('|').Any(alt =>
            command.Contains(alt.Trim(), StringComparison.OrdinalIgnoreCase));

    internal static string? FindFunctionName(
        IList<ChatMessage> history,
        string? callId,
        int fromIndex)
    {
        if (callId is null) return null;

        for (int i = fromIndex - 1; i >= 0; i--)
        {
            var msg = history[i];
            if (OrchestratorHelpers.IsTransitionMarker(msg)) break;
            if (msg.Role != ChatRole.Assistant) continue;

            foreach (var item in msg.Contents)
            {
                if (item is FunctionCallContent fcc &&
                    string.Equals(fcc.CallId, callId, StringComparison.Ordinal))
                    return fcc.Name;
            }
        }

        return null;
    }

    internal static string? FindCommand(
        IList<ChatMessage> history,
        string? callId,
        int fromIndex)
    {
        if (callId is null) return null;

        for (int i = fromIndex - 1; i >= 0; i--)
        {
            var msg = history[i];
            if (OrchestratorHelpers.IsTransitionMarker(msg)) break;
            if (msg.Role != ChatRole.Assistant) continue;

            foreach (var item in msg.Contents)
            {
                if (item is not FunctionCallContent fcc) continue;
                if (!string.Equals(fcc.CallId, callId, StringComparison.Ordinal)) continue;

                return CommandOf(fcc.Arguments);
            }
        }

        return null;
    }

    /// <summary>A shell call's command: its <c>command</c> argument, or else its first text argument (a script).</summary>
    /// <summary>Whether <paramref name="toolName"/> runs a command to its end: shell_run or shell_run_script, not a background start.</summary>
    public static bool IsFinishedShellRun(string toolName) =>
        toolName.Contains("shell_run", StringComparison.OrdinalIgnoreCase)
        && !toolName.Contains("background", StringComparison.OrdinalIgnoreCase);

    internal static string? CommandOf(IDictionary<string, object?>? args)
    {
        if (args is null) return null;
        if (args.TryGetValue("command", out var cmdObj) && ArgText(cmdObj) is { } cmd)
            return cmd;
        foreach (var kv in args)
            if (ArgText(kv.Value) is { } s) return s;
        return null;
    }

    // A provider's parsed arguments are JSON values, not strings.
    private static string? ArgText(object? value) => value switch
    {
        string s => s,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } e => e.GetString(),
        _ => null,
    };
}
