namespace fuseraft.Orchestration.Tracking;

/// <summary>
/// In-memory snapshot of one completed function invocation. <see cref="Agent"/> and
/// <see cref="TurnIndex"/> are captured at the moment the call actually happened — not
/// inferred later from whichever turn's flush happens to drain it off the queue — so a
/// record left pending across a skipped flush keeps its true attribution.
/// </summary>
public sealed record InvocationRecord(
    string Name,
    IReadOnlyDictionary<string, object?>? Args,
    bool Succeeded,
    string? Output = null,
    string Agent = "",
    int TurnIndex = -1,
    BranchKey? Branch = null,
    long? Seq = null,
    IReadOnlyList<fuseraft.Core.Models.Session.FileStateRecord>? States = null,
    List<fuseraft.Core.Models.Session.DependencyStateRecord>? Inputs = null);

/// <summary>
/// The parallel branch a call ran in: its batch and its number in it, from 1. With the session, turn and agent, it
/// names the unit of work evidence is recorded, flushed and recovered as; null for a turn of the main flow.
/// </summary>
public sealed record BranchKey(string Batch, int Number);

/// <summary>
/// The work a checkpoint holds: every turn before <see cref="NextTurn"/>, except, in a batch it stopped part way
/// (<see cref="OpenBatch"/>), the branches whose reply it never saved. Evidence outside it came from work a resumed run
/// does again, and no decision may read it.
/// </summary>
public sealed record DurableFrontier(int NextTurn, string? OpenBatch = null, IReadOnlySet<int>? SavedBranches = null)
{
    /// <summary>Whether evidence recorded for this turn and branch came from work the checkpoint holds.</summary>
    public bool Holds(int turn, string? batch, int? branch) =>
        turn < NextTurn
        && (batch is null || !string.Equals(batch, OpenBatch, StringComparison.Ordinal)
            || (branch is { } number && SavedBranches?.Contains(number) == true));
}

/// <summary>In-memory snapshot of one search_symbol result, pending evidence-graph emission.</summary>
internal sealed record SymbolSearchRecord(string Symbol, string Output, BranchKey? Branch = null);

/// <summary>In-memory snapshot of one search_callers result, pending evidence-graph emission.</summary>
internal sealed record CallerSearchRecord(string Symbol, string Output, BranchKey? Branch = null);
