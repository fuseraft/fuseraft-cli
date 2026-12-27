using System.Text;
using System.Text.Json;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Team;

namespace fuseraft.Cli.Team;

/// <summary>Builds the instructions an agent runs with: its own text plus a section generated from the team file.</summary>
internal static class TeamPrompt
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Appends the artifacts this agent touches and its allowed handoffs to its instructions.</summary>
    public static string Build(
        TeamAgentConfig agent,
        TeamConfig team,
        IReadOnlyList<(HandoffRoute Route, List<CompiledCheck> Gates)>? routes)
    {
        var artifacts = agent.Writes.Select(a => (Name: a, Writes: true))
            .Concat(agent.Reads.Where(a => !agent.Writes.Contains(a)).Select(a => (Name: a, Writes: false)))
            .ToList();

        var sandboxed = agent.AcpAgent is { Sandbox: "os" };
        if (artifacts.Count == 0 && routes is not { Count: > 0 } && !sandboxed)
            return agent.Instructions;

        var sb = new StringBuilder(agent.Instructions.TrimEnd());
        sb.Append("\n\n## Team protocol\n");

        if (artifacts.Count > 0)
        {
            sb.Append("\n### Artifacts\n");
            foreach (var (name, writes) in artifacts)
            {
                var art = team.Artifacts[name];
                sb.Append($"- `{name}` at `{art.Path}`: ");
                sb.Append(writes
                    ? agent.AcpAgent is null ? "you write this with write_file" : "you write this file"
                    : "you read this; it is included below when it exists");
                if (writes && art.Shape is { } shape)
                    sb.Append(" as JSON with this shape (`A|B` means one of those strings, `[T]` a list, `?` optional):\n")
                      .Append("```json\n").Append(JsonSerializer.Serialize(shape, Indented)).Append("\n```\n");
                else
                    sb.Append(".\n");
            }
        }

        if (routes is { Count: > 0 })
        {
            sb.Append("\n### Handing off\n")
              .Append((agent.RemoteAgent is null && agent.AcpAgent is null)
                  ? "When your work is done, make `handoff` your last tool call, with `route_keyword` set to one of:\n"
                  : "When your work is done, end your reply with one of these route names on its own line:\n");
            foreach (var (route, gates) in routes)
            {
                sb.Append($"- `{route.Name}`: {route.Description}");
                if (gates.Count > 0)
                    sb.Append(" fuseraft checks first that ").Append(string.Join("; ", gates.Select(g => g.Description))).Append('.');
                sb.Append('\n');
            }
            sb.Append("If a check fails, you'll get a message naming what's missing; fix it and hand off again.");
            sb.Append((agent.RemoteAgent is null && agent.AcpAgent is null)
                ? " Fill in `goal`, `background` and `constraints` so the next agent can work without this conversation.\n"
                : "\n");

            var guidance = routes.SelectMany(r => r.Gates).Select(g => g.Guidance).OfType<string>().Distinct().ToList();
            if (guidance.Count > 0)
            {
                sb.Append("\n### What the checks need\n");
                foreach (var g in guidance)
                    sb.Append("- ").Append(g).Append('\n');
            }
        }

        // An outside agent that meets the OS sandbox unwarned takes a read-only disk for a broken machine.
        if (sandboxed)
            sb.Append("\n### Sandbox\n")
              .Append("You run in fuseraft's OS sandbox. You can write inside the project")
              .Append(agent.Writes.Count > 0 ? " and to the artifacts above" : "")
              .Append("; the rest of the disk is read-only. Files a security rule protects, such as `.env`, can't be read. ")
              .Append("This is intended: don't try to work around it or ask for it to be changed.\n");

        return sb.ToString();
    }
}
