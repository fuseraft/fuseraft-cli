namespace fuseraft.Core.Models.Orchestration;

/// <summary>
/// A handoff the flow checked: <paramref name="From"/> to <paramref name="To"/> (<c>end</c> for the end of the flow),
/// with its gates. <paramref name="FailedGate"/> is null when the handoff went through.
/// </summary>
/// <param name="Gates">The edge's gates, as the team file names them; empty for an edge with none.</param>
/// <param name="Error">Why the failed gate failed.</param>
/// <param name="Attempt">How many times in a row this handoff has now failed.</param>
/// <param name="Threshold">The failures in a row after which the run stops as stuck.</param>
public sealed record RouteNotice(
    string From,
    string To,
    IReadOnlyList<string> Gates,
    string? FailedGate = null,
    string? Error = null,
    int Attempt = 0,
    int Threshold = 0)
{
    public bool Passed => FailedGate is null;
}
