namespace fuseraft.Core.Models.Agents;

/// <summary>
/// A single tool call made by an agent during one turn.
/// </summary>
public record ToolCallRecord(
    /// <summary>Function name (e.g. <c>write_file</c>, <c>shell_run</c>).</summary>
    string Name,
    /// <summary>Compact summary of the most informative argument (e.g. <c>path=src/main.rs</c>).</summary>
    string? ArgsSummary,
    /// <summary>True when the function did not return an error prefix.</summary>
    bool Succeeded,
    /// <summary>Character length of the full serialized args JSON, used to estimate output token cost.</summary>
    int ArgsCharCount = 0,
    /// <summary>For a shell call, its whole command (or script), which gates match patterns against.</summary>
    string? Command = null);

/// <summary>
/// A turn's handoff as the run acts on it: the route it named, the directive its <c>goal</c>, <c>background</c> and
/// <c>constraints</c> gave the next agent, and the <c>report</c> its checks read. Saved with the turn so a replay
/// routes and checks it as the live call was, without reading the call's one-line summary.
/// </summary>
public record HandoffRecord(string? Route, AgentDirective? Directive = null, string? Report = null);

/// <summary>
/// A parallel branch's place in its batch (both 1-based), or with <paramref name="Branch"/> 0 and a
/// <paramref name="History"/>, the batch's saved merge: the messages it added to the shared history (its marker and
/// merged results), which a replay puts back in place of the replies. <paramref name="Batch"/> is the
/// <see cref="ParallelBatchSnapshot.Id"/> of the batch it belongs to.
/// </summary>
public record ParallelBranchRecord(int Branch, int Branches, IReadOnlyList<string>? History = null, string? Batch = null);

/// <summary>
/// The inputs a parallel batch runs with, saved before any branch starts so that a batch resumed part way runs what is
/// left with the same branches, items, merge and handoff goal, without selecting it again.
/// </summary>
public record ParallelBatchSnapshot(
    string Id,
    string? Marker,
    string JoinState,
    IReadOnlyList<ParallelBranchPlan> Branches,
    fuseraft.Core.Models.Orchestration.MergeConfig Merge,
    int MaxConcurrency = 0,
    string? Each = null,
    AgentDirective? Directive = null);

/// <summary>One branch of a <see cref="ParallelBatchSnapshot"/>, in declaration order.</summary>
public record ParallelBranchPlan(string Agent, string State, string? Item = null);

/// <summary>A correction injected for <paramref name="Agent"/> that it hasn't had a turn to act on yet.</summary>
public record PendingCorrection(string Agent, string Text);

public class MessageRole
{
    public const string Assistant = "assistant";
    public const string User = "user";
}

/// <summary>
/// A single message emitted during an orchestration session.
/// Role is "assistant" for agent turns and "user" for human-in-the-loop injections.
/// </summary>
public record AgentMessage
{
    /// <summary>
    /// Name of the agent, or "Human" for HITL injections.
    /// </summary>
    public required string AgentName { get; init; }

    /// <summary>
    /// Text content of the response.
    /// </summary>
    public required string Content { get; init; }

    /// <summary>
    /// UTC timestamp when the message was received.
    /// </summary>
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// Zero-based turn index within the session.
    /// </summary>
    public int TurnIndex { get; init; }

    /// <summary>
    /// "assistant" for agent turns, "user" for HITL injections.
    /// </summary>
    public string Role { get; init; } = MessageRole.Assistant;

    /// <summary>
    /// Token usage for this turn. Null for HITL messages.
    /// </summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>
    /// True when this message is an LLM-generated summary that replaces earlier turns.
    /// </summary>
    public bool IsCompactionSummary { get; init; }

    /// <summary>
    /// Tool calls made during this turn, in invocation order.
    /// Null when no tools were called or the orchestrator does not capture tool calls.
    /// </summary>
    public IReadOnlyList<ToolCallRecord>? ToolCalls { get; init; }

    /// <summary>On a turn that called <c>handoff</c>, the route and arguments the run acts on; null otherwise, and on turns saved before it existed.</summary>
    public HandoffRecord? Handoff { get; init; }

    /// <summary>On a fan-out branch's reply, its item's 1-based position; null otherwise.</summary>
    public int? FanOutItem { get; init; }

    /// <summary>On the message that starts a parallel batch, the batch's frozen inputs; null otherwise.</summary>
    public ParallelBatchSnapshot? Batch { get; init; }

    /// <summary>On a parallel branch's reply, its place in the batch; on a batch's merge, its results; null otherwise.</summary>
    public ParallelBranchRecord? Parallel { get; init; }

    /// <summary>Corrections still waiting for their agent when this message was emitted; a restart from it injects them again.</summary>
    public IReadOnlyList<PendingCorrection>? PendingCorrections { get; init; }

    /// <summary>Whether this message counts toward <c>limits.maxTurns</c>: an agent turn, with a whole fan-out counting once.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CountsAsTurn => Role == MessageRole.Assistant && FanOutItem is null or 1;
}
