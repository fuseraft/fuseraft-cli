namespace fuseraft.Core.Models.Context;

/// <summary>
/// The result of evaluating a single evidence contract at snapshot time.
/// </summary>
public sealed record ContractCheckResult(string Name, bool Passed, string? Error);

/// <summary>
/// A point-in-time snapshot of the orchestration state used for lossless context
/// reconstruction. All fields are derived from durable disk artifacts so the snapshot
/// carries no hallucination risk, unlike an LLM-generated summary.
/// </summary>
public sealed record ContextSnapshot
{
    /// <summary>
    /// Name of the state the machine is currently in.
    /// Null when no state machine strategy is active.
    /// </summary>
    public string? CurrentStateName { get; init; }

    /// <summary>
    /// Evaluation result for every contract known to the engine at snapshot time.
    /// An empty list means no contracts were declared.
    /// </summary>
    public IReadOnlyList<ContractCheckResult> ContractResults { get; init; } = [];

    /// <summary>
    /// Most recent evidence nodes from the evidence store, ordered newest first.
    /// Empty when no evidence store is configured.
    /// </summary>
    public IReadOnlyList<EvidenceNode> RecentEvidence { get; init; } = [];

    /// <summary>Session ID active when the snapshot was taken.</summary>
    public string? SessionId { get; init; }

    /// <summary>UTC time the snapshot was taken.</summary>
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    // ── State machine failure-tracking fields ────────────────────────────────

    /// <summary>
    /// Active transition failure counter: key = "State::TransitionTo", count = consecutive
    /// failures, error = last validator message. Null when no failure is active.
    /// Populated by <see cref="fuseraft.Orchestration.Strategies.StateMachineSelectionStrategy.SnapshotAsync"/>.
    /// </summary>
    public (string Key, int Count, string LastError)? TransitionFailure { get; init; }

    /// <summary>
    /// Active no-signal counter: state = current state name, count = consecutive turns
    /// without a routing signal. Null when no failure is active.
    /// </summary>
    public (string State, int Count)? NoSignalFailure { get; init; }

    /// <summary>
    /// States entered at least once during the session. Used to detect back-edge signals.
    /// </summary>
    public IReadOnlySet<string> VisitedStates { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per-back-edge revisit counts. Key format: "FromState::ToState".
    /// </summary>
    public IReadOnlyDictionary<string, int> BackEdgeVisits { get; init; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Transition keys ("State::TransitionTo") for which one-shot recovery logic already fired.
    /// </summary>
    public IReadOnlySet<string> RecoveryActivated { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}
