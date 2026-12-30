using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>
/// Persisted REPL startup defaults. Each corresponds to a CLI flag on <c>fuseraft repl</c>
/// (<c>--no-banner</c>, <c>--verbose</c>, <c>--plugins</c>) or a runtime-only toggle
/// (<c>/safe-mode</c>) that previously had to be re-specified on every invocation. A flag
/// passed on the command line always takes effect in addition to (never instead of) the
/// configured default — see <c>ReplCommand.ExecuteAsync</c>.
/// </summary>
public sealed class ReplDefaultsConfig
{
    /// <summary>
    /// Overrides the REPL's heuristic working-context-token budget
    /// (<see cref="fuseraft.Cli.Commands.Repl.ModelContextWindow"/>). Null falls back to the
    /// built-in per-model-family heuristic.
    /// </summary>
    [JsonPropertyName("contextBudget")]
    public int? ContextBudget { get; set; }

    /// <summary>The full-screen REPL's color theme: a built-in one, or a file in ~/.fuseraft/themes. Null is the default.</summary>
    [JsonPropertyName("theme")]
    public string? Theme { get; set; }

    /// <summary>Colors for single theme roles on top of the theme, in color words: <c>"accent": "bold magenta"</c>.</summary>
    [JsonPropertyName("colors")]
    public Dictionary<string, string>? Colors { get; set; }

    /// <summary>Where the full-screen REPL puts the prompt: <c>bottom</c> (the default) or <c>top</c>.</summary>
    [JsonPropertyName("dock")]
    public string? Dock { get; set; }

    /// <summary>Blank columns the full-screen REPL leaves at each side of the conversation and prompt; 2 unless set.</summary>
    [JsonPropertyName("margin")]
    public int? Margin { get; set; }

    /// <summary>Whether the full-screen REPL rings the terminal bell when a turn ends or a question waits; on unless false.</summary>
    [JsonPropertyName("bell")]
    public bool? Bell { get; set; }

    /// <summary>Whether a chat is named from its first exchange (with the memory.model override, if set); on unless false.</summary>
    [JsonPropertyName("autoTitle")]
    public bool? AutoTitle { get; set; }

    /// <summary>Whether the full-screen REPL and the VS Code panel show the model's reasoning as it streams; on unless false.</summary>
    [JsonPropertyName("showReasoning")]
    public bool? ShowReasoning { get; set; }

    /// <summary>Whether the REPL shows a one-line tip the first time a feature would have helped, each once; on unless false.</summary>
    [JsonPropertyName("tips")]
    public bool? Tips { get; set; }

    /// <summary>Whether a saved chat keeps the model's reasoning text, so /save and exports show it after the REPL exits; on unless false.</summary>
    [JsonPropertyName("persistReasoning")]
    public bool? PersistReasoning { get; set; }

    /// <summary>Whether chats are saved for resuming and the chat list; false deletes each chat's files when it ends.</summary>
    [JsonPropertyName("saveChats")]
    public bool? SaveChats { get; set; }

    /// <summary>Saved chats last used more than this many days ago are deleted when the REPL starts; null keeps them.</summary>
    [JsonPropertyName("keepChatsDays")]
    public int? KeepChatsDays { get; set; }

    /// <summary>
    /// With approvals on, a rule in plain words a small model judges each call against before asking
    /// ("read-only is fine, and writes under ./out"), or <c>smart</c> for a built-in one. Null or <c>off</c>: every call asks.
    /// </summary>
    [JsonPropertyName("approvalPolicy")]
    public string? ApprovalPolicy { get; set; }

    /// <summary>How the full-screen prompt edits: <c>emacs</c> (the default keys) or <c>vim</c> (normal and insert modes).</summary>
    [JsonPropertyName("editorMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EditorMode { get; set; }

    /// <summary>The output style new chats start with (<c>/style</c> lists them). Empty: <c>default</c>.</summary>
    [JsonPropertyName("outputStyle")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputStyle { get; set; }

    /// <summary>
    /// MCP tools past this many are deferred: their schemas aren't sent until the model loads them with
    /// <c>find_tools</c>. Null uses the default (20); 0 never defers.
    /// </summary>
    [JsonPropertyName("deferTools")]
    public int? DeferTools { get; set; }

    [JsonPropertyName("noBanner")]
    public bool NoBanner { get; set; }

    [JsonPropertyName("verbose")]
    public bool Verbose { get; set; }

    /// <summary>Engages <c>/safe-mode on</c> (blocks Shell/Git/Http tools) at session startup.</summary>
    [JsonPropertyName("safeMode")]
    public bool SafeModeDefault { get; set; }

    /// <summary>Start every session as if <c>--yolo</c> were passed: HITL off and no filesystem/shell/git sandbox.</summary>
    [JsonPropertyName("yolo")]
    public bool Yolo { get; set; }

    /// <summary>A command that prints your own status line; it reads the status as JSON on stdin. Empty: the built-in line.</summary>
    [JsonPropertyName("statusLine")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? StatusLine { get; set; }

    /// <summary>Where shell commands run: <c>path</c> (here, confined to the launch folder) or <c>container</c>. Like <c>--sandbox</c>.</summary>
    [JsonPropertyName("sandbox")]
    public string? Sandbox { get; set; }

    /// <summary>Image for the shell container. Empty picks one from the project's files.</summary>
    [JsonPropertyName("sandboxImage")]
    public string? SandboxImage { get; set; }

    /// <summary>Give the shell container a network. Like <c>--sandbox-network</c>.</summary>
    [JsonPropertyName("sandboxNetwork")]
    public bool? SandboxNetwork { get; set; }

    /// <summary><c>podman</c> or <c>docker</c> for the shell container. Empty uses podman when it's installed, else docker.</summary>
    [JsonPropertyName("sandboxRuntime")]
    public string? SandboxRuntime { get; set; }

    /// <summary>Optional plugins enabled by default, e.g. <c>["Scratchpad", "Http"]</c>. Merged with <c>--plugins</c>.</summary>
    [JsonPropertyName("plugins")]
    public List<string> Plugins { get; set; } = [];

    /// <summary>Tool categories (e.g. <c>Shell</c>, <c>mcp:github</c>) or single tools (e.g. <c>git_push</c>) every chat starts with off.</summary>
    [JsonPropertyName("disabledTools")]
    public List<string> DisabledTools { get; set; } = [];

    /// <summary>
    /// Auto-compact history when context crosses 75% of budget, instead of only warning.
    /// Default on; set false to restore the old warn-only behavior.
    /// </summary>
    [JsonPropertyName("autoCompact")]
    public bool AutoCompact { get; set; } = true;

    /// <summary>
    /// How many of a resumed session's most recent turns to re-display when it is restored
    /// (<c>--resume</c> or <c>/switch</c>). 0 disables the replay; <c>/replay</c> still works on demand.
    /// </summary>
    [JsonPropertyName("resumeReplayTurns")]
    public int ResumeReplayTurns { get; set; } = 3;

    /// <summary>
    /// Start every session in <c>/hitl auto</c>: with HITL on, shell commands that are provably
    /// read-only (<c>ls</c>, <c>git status</c>, <c>grep</c>, …) run without a y/N prompt, and
    /// everything that can change something still asks. Default off — every shell command asks.
    /// </summary>
    [JsonPropertyName("hitlAutoApproveReadOnly")]
    public bool HitlAutoApproveReadOnly { get; set; }

    /// <summary>
    /// Fraction of the context budget at which the REPL warns and (when <see cref="AutoCompact"/> is on)
    /// auto-compacts. Null uses 0.75.
    /// </summary>
    [JsonPropertyName("autoCompactThreshold")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? AutoCompactThreshold { get; set; }

    /// <summary>Fraction of the context budget kept verbatim as recent turns when compacting. Null uses 0.20.</summary>
    [JsonPropertyName("compactPreserveTailRatio")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CompactPreserveTailRatio { get; set; }

    /// <summary>Consecutive failing tool calls that end a turn. Null uses 3.</summary>
    [JsonPropertyName("maxConsecutiveToolFailures")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxConsecutiveToolFailures { get; set; }

    /// <summary>Consecutive identical tool calls (same name and arguments) that end a turn. Null uses 5.</summary>
    [JsonPropertyName("maxIdenticalToolCalls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxIdenticalToolCalls { get; set; }

    /// <summary>Consecutive identical tool calls at which the model is nudged to change course; kept below <see cref="MaxIdenticalToolCalls"/>. Null uses 3.</summary>
    [JsonPropertyName("warnIdenticalToolCalls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WarnIdenticalToolCalls { get; set; }

    /// <summary>
    /// Uncached input tokens one REPL turn may spend, summed over all of its model calls, before
    /// it stops and keeps its progress. Prompt-cache reads don't count: every call resends the
    /// whole conversation, so counting them would cap a turn at a call count that shrinks as the
    /// context grows. Null uses 1,000,000.
    /// </summary>
    [JsonPropertyName("maxTurnInputTokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTurnInputTokens { get; set; }

    /// <summary>
    /// Automatic "your todo list still has open items" follow-up turns after the model stops with
    /// items it wrote during the current request still open. 0 turns them off. Null uses 2.
    /// </summary>
    [JsonPropertyName("maxTodoNudges")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTodoNudges { get; set; }

    /// <summary>Automatic retries of a stream that dropped mid-response. Null uses 2.</summary>
    [JsonPropertyName("maxStreamRetries")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxStreamRetries { get; set; }
}
