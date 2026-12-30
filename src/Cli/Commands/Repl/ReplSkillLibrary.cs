using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using fuseraft.Core;
using fuseraft.Core.Models.Config;
using fuseraft.Core.Skills;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>What changed in the skills since someone was last told.</summary>
internal sealed record SkillChanges(IReadOnlyList<AgentSkill> Added, IReadOnlyList<AgentSkill> Updated, IReadOnlyList<string> Removed)
{
    public bool Any => Added.Count > 0 || Updated.Count > 0 || Removed.Count > 0;
}

/// <summary>
/// A chat's skills, found again whenever a skill folder changes, so a skill installed, edited or removed mid-chat is
/// used at once. The skill tools keep their schemas for the whole chat (the request prefix stays cached) and hand
/// each call to the tools built from the latest scan; the model hears about a change in a note at the end of the
/// conversation, never by a rewritten system prompt.
/// </summary>
internal sealed class ReplSkillLibrary
{
    private const int MaxNoticeEntries = 20;
    private const int MaxFingerprintEntries = 20_000;

    private readonly IChatClient _client;
    private readonly ILoggerFactory _loggerFactory;
    private readonly string[] _dirs;
    private readonly SkillsConfig? _config;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _cursorLock = new();

    private Snapshot _current = new([], null, new Dictionary<string, AIFunction>());
    private string _fingerprint = string.Empty;
    private IReadOnlyList<AIFunction>? _tools;
    private Dictionary<string, string> _toldModel = [];
    private Dictionary<string, string> _toldUser = [];

    private sealed record Snapshot(IReadOnlyList<AgentSkill> Skills, string? Catalog, IReadOnlyDictionary<string, AIFunction> Tools);

    private ReplSkillLibrary(IChatClient client, ILoggerFactory loggerFactory, IEnumerable<string> dirs, SkillsConfig? config)
    {
        _client = client;
        _loggerFactory = loggerFactory;
        _dirs = [.. dirs];
        _config = config;
    }

    /// <summary>Every skill found by the latest scan.</summary>
    public IReadOnlyList<AgentSkill> Skills => _current.Skills;

    /// <summary>The catalog text for a system prompt, from the latest scan; null with no skills.</summary>
    public string? Catalog => _current.Catalog;

    /// <summary>The skill tools; empty until a scan has found a skill.</summary>
    public IReadOnlyList<AIFunction> Tools => _tools ?? [];

    /// <summary>Scans <paramref name="dirs"/> and starts with what it finds as already known to the model and the user.</summary>
    public static async Task<ReplSkillLibrary> CreateAsync(
        IChatClient client, ILoggerFactory loggerFactory, IEnumerable<string> dirs, SkillsConfig? config, CancellationToken cancellationToken)
    {
        var library = new ReplSkillLibrary(client, loggerFactory, dirs, config);
        library._fingerprint = Fingerprint(library._dirs);
        await library.LoadAsync(cancellationToken);
        library._toldModel = Stamps(library.Skills);
        library._toldUser  = Stamps(library.Skills);
        return library;
    }

    /// <summary>Scans again when a skill folder changed since the last scan, or always with <paramref name="force"/>. True when it scanned.</summary>
    public async Task<bool> RefreshAsync(CancellationToken cancellationToken, bool force = false)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var fingerprint = Fingerprint(_dirs);
            if (!force && fingerprint == _fingerprint) return false;
            await LoadAsync(cancellationToken);
            _fingerprint = fingerprint;
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The note telling the model what changed since it was last told, or null; it counts as told.</summary>
    public string? TakeModelNotice()
    {
        lock (_cursorLock)
        {
            var changes = Diff(_toldModel, Skills);
            _toldModel = Stamps(Skills);
            return changes.Any ? ModelNotice(changes) : null;
        }
    }

    /// <summary>What changed since the user was last told; they count as told.</summary>
    public SkillChanges TakeUserChanges()
    {
        lock (_cursorLock)
        {
            var changes = Diff(_toldUser, Skills);
            _toldUser = Stamps(Skills);
            return changes;
        }
    }

    /// <summary>Records that the model knows the current skills: a new system prompt lists them.</summary>
    public void MarkModelTold()
    {
        lock (_cursorLock) _toldModel = Stamps(Skills);
    }

    private AIFunction? Tool(string name) => _current.Tools.GetValueOrDefault(name);

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        var result = await ReplSkillsLoader.BuildAsync(_client, _loggerFactory, _dirs, _config, cancellationToken);
        _current = new Snapshot(result.Skills, result.CatalogInstructions, result.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal));
        if (_tools is null && result.Tools.Count > 0)
            _tools = [.. result.Tools.Select(t => (AIFunction)new ReloadingSkillTool(t, this))];
    }

    // Each skill as the model knows it: its description and its SKILL.md's size and time, so an edited body counts.
    private static Dictionary<string, string> Stamps(IEnumerable<AgentSkill> skills)
    {
        var stamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in skills)
        {
            var stamp = skill.Frontmatter.Description ?? string.Empty;
            if (skill is AgentFileSkill file && new FileInfo(Path.Combine(file.Path, "SKILL.md")) is { Exists: true } md)
                stamp += $"|{md.Length}|{md.LastWriteTimeUtc.Ticks}";
            stamps[skill.Frontmatter.Name] = stamp;
        }
        return stamps;
    }

    internal static SkillChanges Diff(IReadOnlyDictionary<string, string> known, IReadOnlyList<AgentSkill> now)
    {
        var current = Stamps(now);
        var added   = now.Where(s => !known.ContainsKey(s.Frontmatter.Name)).ToList();
        var updated = now.Where(s => known.TryGetValue(s.Frontmatter.Name, out var was) && was != current[s.Frontmatter.Name]).ToList();
        var removed = known.Keys.Where(name => !current.ContainsKey(name)).Order(StringComparer.Ordinal).ToList();
        return new SkillChanges(added, updated, removed);
    }

    internal static string ModelNotice(SkillChanges changes)
    {
        var sb = new StringBuilder("[fuseraft: your skills changed]\n");
        Section(sb, "New:", changes.Added.Select(s => $"`{s.Frontmatter.Name}`: {s.Frontmatter.Description}").ToList());
        Section(sb, "Updated (load it again before following it):", changes.Updated.Select(s => $"`{s.Frontmatter.Name}`: {s.Frontmatter.Description}").ToList());
        Section(sb, "Removed:", changes.Removed.Select(n => $"`{n}`").ToList());
        if (changes.Added.Count > 0 || changes.Updated.Count > 0)
            sb.Append("Load a skill with load_skill when a task fits it.\n");
        return sb.ToString().TrimEnd();
    }

    /// <summary>One line for the user: "new a, b · updated c · removed d".</summary>
    internal static string UserLine(SkillChanges changes)
    {
        var parts = new List<string>();
        if (changes.Added.Count > 0)   parts.Add("new " + string.Join(", ", changes.Added.Select(s => s.Frontmatter.Name)));
        if (changes.Updated.Count > 0) parts.Add("updated " + string.Join(", ", changes.Updated.Select(s => s.Frontmatter.Name)));
        if (changes.Removed.Count > 0) parts.Add("removed " + string.Join(", ", changes.Removed));
        return "Skills: " + string.Join(" · ", parts);
    }

    private static void Section(StringBuilder sb, string heading, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return;
        sb.Append(heading).Append('\n');
        foreach (var line in lines.Take(MaxNoticeEntries)) sb.Append("- ").Append(line).Append('\n');
        if (lines.Count > MaxNoticeEntries) sb.Append($"- …and {lines.Count - MaxNoticeEntries} more\n");
    }

    /// <summary>
    /// What a scan depends on: every folder under the skill roots (a folder's time changes when a file is added to or
    /// removed from it) and every SKILL.md's size and time. A script's or reference's own content is read when it's
    /// used, so editing one needs no scan.
    /// </summary>
    internal static string Fingerprint(IEnumerable<string> dirs)
    {
        var sb = new StringBuilder();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth     = 2 + SkillsConfig.MaxSearchDepth,
            IgnoreInaccessible    = true,
        };
        var entries = 0;
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) { sb.Append("-|").Append(dir).Append('\n'); continue; }
            foreach (var folder in Directory.EnumerateDirectories(dir, "*", options).Prepend(dir))
            {
                if (++entries > MaxFingerprintEntries) return sb.ToString();
                try
                {
                    sb.Append(folder).Append('|').Append(Directory.GetLastWriteTimeUtc(folder).Ticks);
                    var md = new FileInfo(Path.Combine(folder, "SKILL.md"));
                    if (md.Exists) sb.Append('|').Append(md.Length).Append('|').Append(md.LastWriteTimeUtc.Ticks);
                    sb.Append('\n');
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return sb.ToString();
    }

    /// <summary>A skill tool whose schema stays fixed while each call goes to the tool built from the latest scan.</summary>
    private sealed class ReloadingSkillTool(AIFunction first, ReplSkillLibrary library) : DelegatingAIFunction(first)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var changed = await library.RefreshAsync(cancellationToken);
            var result = library.Tool(Name) is { } tool
                ? await tool.InvokeAsync(arguments, cancellationToken)
                : "Error: no skills are installed.";
            // Nobody typed arguments for a skill the model loads, so its $ARGUMENTS and $1… are empty, not literal.
            if (Name == "load_skill" && result is not null)
                result = fuseraft.Core.Skills.SkillArguments.Clear(ToolResultText.ToStringOrDefault(result));
            // A skill installed this turn: the call that finds it says what changed, so the model needn't wait a turn.
            return changed && library.TakeModelNotice() is { } notice
                ? ToolResultText.ToStringOrDefault(result) + "\n\n" + notice
                : result;
        }
    }
}
