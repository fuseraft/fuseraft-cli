namespace fuseraft.Core.Models.Orchestration;

/// <summary>The runtime that drives a compiled team: the state machine for its steps.</summary>
public record SelectionStrategyConfig
{
    /// <summary>Always <c>statemachine</c>.</summary>
    public string Type { get; init; } = "statemachine";

    /// <summary>The compiled steps flow.</summary>
    public StateMachineConfig? StateMachine { get; init; }
}
