using System.Text.RegularExpressions;
using fuseraft.Core.Models;

namespace fuseraft.Cli.Team;

/// <summary>Problems a team file can load with but will trip over at run time; reported as warnings.</summary>
internal static partial class TeamLint
{
    [GeneratedRegex("route_keyword: \"([^\"]+)\"")]
    private static partial Regex RouteKeyword();

    /// <summary>
    /// Routes an agent's instructions tell it to take that it doesn't have. Each one fails at run time
    /// and costs a correction loop.
    /// </summary>
    public static IEnumerable<string> MissingRoutes(OrchestrationConfig config)
    {
        foreach (var agent in config.Agents)
        {
            var routes = agent.HandoffRoutes.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var name in RouteKeyword().Matches(agent.Instructions).Select(m => m.Groups[1].Value).Distinct())
                if (!routes.Contains(name))
                    yield return $"Agent '{agent.Name}' is told to hand off with route_keyword \"{name}\", " +
                                 (routes.Count == 0 ? "but it has no routes." : $"but its routes are: {string.Join(", ", routes)}.");
        }
    }
}
