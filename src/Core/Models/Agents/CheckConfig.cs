namespace fuseraft.Core.Models.Agents;

/// <summary>
/// A step that runs a command instead of a model: its edges are taken by the exit code (<c>when: passed</c> on 0,
/// <c>when: failed</c> otherwise), the run is recorded like any shell command, and its output goes to the next agent.
/// </summary>
public record CheckConfig
{
    /// <summary>The shell command to run, from the workspace.</summary>
    public string Run { get; init; } = string.Empty;

    /// <summary>The longest the command may take before it is stopped and counts as failed.</summary>
    public int TimeoutSeconds { get; init; } = 600;
}

/// <summary>A compiled check step: the command and the route taken on each outcome.</summary>
public sealed record CheckRun(CheckConfig Config, string PassRoute, string FailRoute);
