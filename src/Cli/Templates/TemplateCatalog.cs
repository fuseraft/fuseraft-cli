using fuseraft.Core;

namespace fuseraft.Cli.Templates;

/// <summary>
/// Every template <c>fuseraft init</c> can use: the project's (<c>.fuseraft/templates/</c>), the user's
/// (<c>~/.fuseraft/templates/</c>) and the built-ins, in that order of precedence. A broken template
/// never hides the rest: it's reported in <see cref="Problems"/> and skipped.
/// </summary>
public sealed class TemplateCatalog
{
    /// <summary>The built-ins in the order the picker shows them: the simplest first.</summary>
    public static readonly IReadOnlyList<string> BuiltinOrder = ["solo", "swe", "brownfield", "research", "debate", "manager", "governed-agent"];

    /// <summary>The template used when none is named and nobody is asked.</summary>
    public const string DefaultTemplate = "swe";

    // Retired built-ins; asking for one says where to go instead.
    private static readonly Dictionary<string, string> Removed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pipeline"]   = "use 'swe', the same team with evidence gates",
        ["greenfield"] = "use 'swe'; it works on new projects too",
        ["data"]       = "start from config/examples/etl-pipeline.yaml with --template <path>",
        ["devops"]     = "start from config/examples/devops-team.yaml with --template <path>",
        ["audit"]      = "use 'swe' with an audit task, or write your own template (see docs/templates.md)",
        ["magentic"]   = "use 'manager', the same team as a steps flow",
    };

    private readonly Dictionary<string, TeamTemplate> _byName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The winning template for each name: built-ins in <see cref="BuiltinOrder"/>, then the rest by name.</summary>
    public IReadOnlyList<TeamTemplate> Templates { get; }

    /// <summary>Templates hidden by one of the same name from a higher-precedence source.</summary>
    public IReadOnlyList<(TeamTemplate Hidden, TeamTemplate By)> Shadowed { get; }

    /// <summary>Templates that couldn't be loaded, and why.</summary>
    public IReadOnlyList<string> Problems { get; }

    private TemplateCatalog(List<TeamTemplate> winners, List<(TeamTemplate, TeamTemplate)> shadowed, List<string> problems)
    {
        foreach (var t in winners) _byName[t.Name] = t;
        Templates = [.. winners.OrderBy(t => BuiltinRank(t)).ThenBy(t => t.Name, StringComparer.Ordinal)];
        Shadowed  = shadowed;
        Problems  = problems;
    }

    /// <summary>Discovers templates for a run from <paramref name="cwd"/>.</summary>
    public static TemplateCatalog Discover(string cwd) =>
        Discover(Path.Combine(cwd, FuseraftPaths.LocalTemplates), FuseraftPaths.GlobalTemplates, TemplateLoader.Builtins());

    /// <summary>Discovers templates from explicit locations; for tests and tools that need their own.</summary>
    public static TemplateCatalog Discover(string? projectDir, string? userDir, IReadOnlyList<TeamTemplate> builtins)
    {
        var problems = new List<string>();
        var winners  = new Dictionary<string, TeamTemplate>(StringComparer.OrdinalIgnoreCase);
        // Run from the home folder, the project's templates folder is the user one: read it once, as yours.
        if (projectDir is not null && userDir is not null && SameDirectory(projectDir, userDir)) projectDir = null;
        var shadowed = new List<(TeamTemplate, TeamTemplate)>();

        void Add(TeamTemplate t)
        {
            if (winners.TryGetValue(t.Name, out var winner)) shadowed.Add((t, winner));
            else winners[t.Name] = t;
        }

        foreach (var (dir, source) in new[] { (projectDir, TemplateSource.Project), (userDir, TemplateSource.User) })
        {
            if (dir is null || !Directory.Exists(dir)) continue;
            var seenHere = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sub in Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal))
            {
                if (Path.GetFileName(sub).StartsWith('.')) continue;
                try
                {
                    var t = TemplateLoader.FromDirectory(sub, source);
                    if (seenHere.TryGetValue(t.Name, out var first))
                    {
                        problems.Add($"{sub}: named '{t.Name}', like {first}; skipped. Give one of them another name.");
                        continue;
                    }
                    seenHere[t.Name] = sub;
                    Add(t);
                }
                catch (TemplateException ex) { problems.Add(ex.Message); }
            }
        }
        foreach (var t in builtins) Add(t);

        return new TemplateCatalog([.. winners.Values], shadowed, problems);
    }

    private static bool SameDirectory(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The template called <paramref name="name"/>, or null.</summary>
    public TeamTemplate? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>
    /// Resolves a <c>--template</c> value: a path (it has a path separator, starts with <c>~</c>, or ends
    /// in .yaml, .yml or .json) is loaded from disk; anything else is looked up by name.
    /// </summary>
    public TeamTemplate Resolve(string value)
    {
        value = value.Trim();
        if (LooksLikePath(value))
        {
            var path = FuseraftPaths.ExpandPath(value);
            if (Directory.Exists(path)) return TemplateLoader.FromDirectory(path, TemplateSource.Path);
            if (File.Exists(path))
                return Path.GetFileName(path).Equals(TemplateLoader.ManifestFile, StringComparison.OrdinalIgnoreCase)
                    ? TemplateLoader.FromDirectory(Path.GetDirectoryName(path)!, TemplateSource.Path)
                    : TemplateLoader.FromFile(path);
            throw new TemplateException($"Template path not found: {value}");
        }

        if (Find(value) is { } found) return found;

        var known = string.Join(", ", Templates.Select(t => t.Name));
        if (Removed.TryGetValue(value, out var instead))
            throw new TemplateException($"The '{value}' template was retired: {instead}. Templates: {known}.");
        throw new TemplateException(
            $"Unknown template '{value}'. Templates: {known}. " +
            "To use a template folder or team file, pass its path (e.g. ./my-template).");
    }

    internal static bool LooksLikePath(string value) =>
        value.Contains('/') || value.Contains('\\') || value.StartsWith('~') || value.StartsWith('.')
        || value.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
        || value.EndsWith(".yml",  StringComparison.OrdinalIgnoreCase)
        || value.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private static int BuiltinRank(TeamTemplate t)
    {
        var i = BuiltinOrder.ToList().IndexOf(t.Name);
        return i >= 0 ? i : BuiltinOrder.Count;
    }
}
