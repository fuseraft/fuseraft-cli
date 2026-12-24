using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>One program a hook runs: what it matches, the command, and how long it may take.</summary>
public record HookCommand
{
    /// <summary>Tool names it runs for, as a case-insensitive glob such as <c>shell_*</c> or <c>write_file|patch_file</c>; null runs for every tool.</summary>
    [JsonPropertyName("match")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Match { get; init; }

    /// <summary>The program, then its arguments. Run directly, not through a shell.</summary>
    [JsonPropertyName("command")]
    public List<string> Command { get; init; } = [];

    /// <summary>Seconds it may run before it's stopped; null uses <see cref="HooksConfig.DefaultTimeoutSeconds"/>.</summary>
    [JsonPropertyName("timeoutSeconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TimeoutSeconds { get; init; }
}

/// <summary>Programs the REPL runs around tool calls and turns. Set only by editing <c>~/.fuseraft/settings.json</c>.</summary>
public record HooksConfig
{
    public const int DefaultTimeoutSeconds = 10;
    public const int MaxTimeoutSeconds = 600;

    /// <summary>Before a tool runs; exit code 2 blocks it, and stderr tells the model why.</summary>
    [JsonPropertyName("preToolUse")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HookCommand>? PreToolUse { get; init; }

    /// <summary>After a tool runs; exit code 2 adds stderr to what the model sees.</summary>
    [JsonPropertyName("postToolUse")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HookCommand>? PostToolUse { get; init; }

    /// <summary>When a turn ends, in the background; gets Codex's notify payload.</summary>
    [JsonPropertyName("turnEnd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HookCommand>? TurnEnd { get; init; }

    /// <summary>When the REPL asks for an approval, in the background.</summary>
    [JsonPropertyName("approvalRequested")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HookCommand>? ApprovalRequested { get; init; }

    /// <summary>Before a message you send becomes a turn; exit code 2 blocks it, stdout on exit 0 is added to it.</summary>
    [JsonPropertyName("userPromptSubmit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HookCommand>? UserPromptSubmit { get; init; }

    /// <summary>When a chat starts, is resumed or is cleared; stdout on exit 0 is added before its first message.</summary>
    [JsonPropertyName("sessionStart")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HookCommand>? SessionStart { get; init; }

    /// <summary>When the REPL exits, waited for (up to each hook's timeout).</summary>
    [JsonPropertyName("sessionEnd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HookCommand>? SessionEnd { get; init; }

    /// <summary>Before the history is compacted; stdout on exit 0 is added to what the summary must keep.</summary>
    [JsonPropertyName("preCompact")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HookCommand>? PreCompact { get; init; }

    /// <summary>When a subagent finishes, in the background.</summary>
    [JsonPropertyName("subagentStop")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HookCommand>? SubagentStop { get; init; }

    [JsonIgnore]
    public bool IsEmpty =>
        new[] { PreToolUse, PostToolUse, TurnEnd, ApprovalRequested, UserPromptSubmit, SessionStart, SessionEnd, PreCompact, SubagentStop }
            .Sum(h => h?.Count ?? 0) == 0;
}
