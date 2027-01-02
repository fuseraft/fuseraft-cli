using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using fuseraft.Core;
using fuseraft.Core.Models;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Read-only plugin that exposes the change log to agents.
///
/// The change log is written automatically by the orchestrator's <c>ChangeTracker</c>
/// after each agent turn. It records the tool calls that actually completed — files
/// written, commands run, git commits made — so downstream agents can observe what
/// happened without inferring it from the chat history.
///
/// In a team run it answers for the run's own session only. <see cref="ForProject"/> is the REPL's deliberate view
/// of every team run in the project. See docs/concurrency.md.
/// </summary>
public sealed class ChangesPlugin : IHasArtifact
{
    internal const string Label = "tool-call change log";

    private readonly string _template;
    private readonly Func<string?>? _session;
    private readonly string? _projectSessions;

    /// <param name="logPath">The change log, or its template naming <c>{session_id}</c>.</param>
    /// <param name="session">The session the plugin answers for; its entries only, from its own file.</param>
    public ChangesPlugin(string logPath, Func<string?>? session = null)
    {
        _template = logPath;
        _session  = session;
    }

    private ChangesPlugin(string template, string projectSessions) : this(template) => _projectSessions = projectSessions;

    /// <summary>Every team run's change log in the project, newest last: what the person working on it reviews.</summary>
    public static ChangesPlugin ForProject(string projectSlug) =>
        new(FuseraftPaths.LocalChanges, FuseraftPaths.GlobalProjectSessions(projectSlug));

    public string ArtifactPath  => _projectSessions ?? SessionPath.Resolve(_template, _session?.Invoke()) ?? _template;
    public string ArtifactLabel => Label;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private string Nothing => _projectSessions is null
        ? "No changes have been recorded yet this session."
        : "No team run in this project has recorded changes yet.";

    [Description("Get the full change log.")]
    public async Task<string> ReadAsync()
    {
        var entries = await LoadAsync(CancellationToken.None);
        if (entries.Count == 0)
            return PluginResult.Info(Nothing);

        return FormatLog(entries);
    }

    [Description("Get the most recent change log entries.")]
    public async Task<string> ReadLatestAsync(
        [Description("Number of recent entries.")] int count = 1)
    {
        var entries = await LoadAsync(CancellationToken.None);
        if (entries.Count == 0)
            return PluginResult.Info(Nothing);

        return FormatLog([.. entries.TakeLast(Math.Max(1, count))]);
    }

    // Helpers

    private async Task<IReadOnlyList<ChangeEntry>> LoadAsync(CancellationToken ct)
    {
        if (_projectSessions is not null)
        {
            if (!Directory.Exists(_projectSessions)) return [];
            var all = new List<ChangeEntry>();
            foreach (var dir in Directory.GetDirectories(_projectSessions))
                all.AddRange((await ReadLogAsync(Path.Combine(dir, "changes.json"), ct))?.Entries ?? []);
            return [.. all.OrderBy(e => e.Timestamp)];
        }

        var session = _session?.Invoke();
        if (SessionPath.Resolve(_template, session) is not { } path) return [];
        var log = await ReadLogAsync(path, ct);
        if (log is null) return [];
        return session is null ? log.Entries : [.. log.Entries.Where(e => string.Equals(e.SessionId, session, StringComparison.Ordinal))];
    }

    private static async Task<ChangeLog?> ReadLogAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var json = await File.ReadAllTextAsync(path, ct);
            return JsonSerializer.Deserialize<ChangeLog>(json, JsonOpts);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string FormatLog(IReadOnlyList<ChangeEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Changes Log ===");

        foreach (var e in entries)
        {
            sb.AppendLine();
            sb.AppendLine($"[Turn {e.TurnIndex}] {e.Agent}  ({e.Timestamp:yyyy-MM-dd HH:mm:ss} UTC)");

            if (e.FilesWritten.Count > 0)
            {
                sb.AppendLine("  Files written:");
                foreach (var f in e.FilesWritten) sb.AppendLine($"    - {f}");
            }

            if (e.FilesDeleted.Count > 0)
            {
                sb.AppendLine("  Files deleted:");
                foreach (var f in e.FilesDeleted) sb.AppendLine($"    - {f}");
            }

            // Files changed outside the agent's tools (between calls, or by a stopped try) are recorded without counting as written.
            var outside = (e.FileStates ?? []).Select(f => f.Path).Except(e.FilesWritten).Except(e.FilesDeleted).Distinct().ToList();
            if (outside.Count > 0)
            {
                sb.AppendLine("  Changed outside the agent's tools:");
                foreach (var f in outside) sb.AppendLine($"    - {f}");
            }

            if (e.CommandsRun.Count > 0)
            {
                sb.AppendLine("  Commands run:");
                foreach (var c in e.CommandsRun)
                    sb.AppendLine($"    - {c.Command}  [{(c.Succeeded ? "OK" : "FAILED")}]");
            }

            if (e.GitCommits.Count > 0)
            {
                sb.AppendLine("  Git commits:");
                foreach (var m in e.GitCommits) sb.AppendLine($"    - {m}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}
