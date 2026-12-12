namespace fuseraft.Core.Models.Orchestration;

/// <summary>Which runtime drives a compiled team: the state machine for Steps flows, or a pattern.</summary>
public record SelectionStrategyConfig
{
    /// <summary><c>statemachine</c> or <c>mapreduce</c>.</summary>
    public string Type { get; init; } = "statemachine";

    /// <summary>The compiled Steps flow; set when <see cref="Type"/> is <c>statemachine</c>.</summary>
    public StateMachineConfig? StateMachine { get; init; }

    /// <summary>Splitter, mapper and reducer for the <c>mapreduce</c> pattern.</summary>
    public MapReduceConfig? MapReduce { get; init; }
}
