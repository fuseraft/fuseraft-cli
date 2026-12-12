using Microsoft.Agents.AI;

namespace fuseraft.Core.Models.Orchestration;

/// <summary>
/// Describes a parallel fan-out: the agents to run concurrently, how to merge
/// their outputs, and the join state to enter after the merge completes.
/// </summary>
public sealed record ParallelAgentBatch(
    IReadOnlyList<ParallelBranch> Branches,
    MergeConfig Merge,
    string JoinState,
    int MaxConcurrency = 0,
    string? Each = null);

/// <summary>One branch of a <see cref="ParallelAgentBatch"/>; <see cref="Item"/> is set when the edge fans out over a list.</summary>
public sealed record ParallelBranch(AIAgent Agent, string StateName, string? Item = null);
