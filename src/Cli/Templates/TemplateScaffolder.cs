using fuseraft.Cli.Team;
using fuseraft.Core.Models;

namespace fuseraft.Cli.Templates;

/// <summary>A file a template renders, at its full output path.</summary>
public sealed record ScaffoldFile(string Path, string Content);

/// <summary>A rendered template, checked and ready to write: the team file first, then the rest.</summary>
public sealed record Scaffold(
    TeamTemplate Template, IReadOnlyDictionary<string, string?> Values, IReadOnlyList<ScaffoldFile> Files, OrchestrationConfig Config)
{
    public ScaffoldFile Team => Files[0];
    public IEnumerable<ScaffoldFile> OtherFiles => Files.Skip(1);
}

/// <summary>Turns a template plus variable values into files, and proves the team loads before anything is written.</summary>
public static class TemplateScaffolder
{
    /// <summary>
    /// Every variable's value for <paramref name="template"/>: the built-ins, then each declared default,
    /// then <paramref name="given"/>. A name the template doesn't know, a required variable left
    /// empty, or a value with a line break is an error.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> ResolveValues(
        TeamTemplate template, string? model, string? endpoint, string project, IReadOnlyDictionary<string, string> given)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["model"]    = model,
            ["endpoint"] = endpoint,
            ["project"]  = project,
        };
        foreach (var v in template.Variables)
            values[v.Name] = v.Default;

        foreach (var (name, value) in given)
        {
            if (!values.ContainsKey(name))
                throw new TemplateException(
                    $"The '{template.Name}' template has no variable '{name}'. Its variables: {string.Join(", ", values.Keys)}.");
            values[name] = value;
        }

        foreach (var (name, value) in values)
            if (value is not null && (value.Contains('\n') || value.Contains('\r')))
                throw new TemplateException($"The value of '{name}' has a line break; a template variable is one line.");

        var missing = template.Variables.Where(v => string.IsNullOrEmpty(values[v.Name]) && v.Required).ToList();
        if (missing.Count > 0)
            throw new TemplateException(
                $"The '{template.Name}' template needs: " +
                string.Join(", ", missing.Select(v => v.Description is { Length: > 0 } d ? $"{v.Name} ({d})" : v.Name)) +
                $". Pass {string.Join(" ", missing.Select(v => $"--var {v.Name}=<value>"))}");

        return values;
    }

    /// <summary>
    /// Renders every file of <paramref name="template"/> for a team written to <paramref name="outputPath"/>,
    /// with the other files placed relative to its folder, then loads and compiles the rendered team.
    /// </summary>
    public static Scaffold Render(TeamTemplate template, IReadOnlyDictionary<string, string?> values, string outputPath)
    {
        var teamPath = Path.GetFullPath(outputPath);
        var dir      = Path.GetDirectoryName(teamPath) ?? ".";

        var files = new List<ScaffoldFile>
        {
            new(teamPath, TemplateRenderer.Render(template.Team.Content, values, template.Team.RelativePath)),
        };
        foreach (var f in template.OtherFiles)
            files.Add(new(Path.GetFullPath(Path.Combine(dir, f.RelativePath)), TemplateRenderer.Render(f.Content, values, f.RelativePath)));

        var clash = files.Skip(1).FirstOrDefault(f => PathsEqual(f.Path, teamPath));
        if (clash is not null)
            throw new TemplateException($"The output path {outputPath} is also where the template writes {Path.GetFileName(clash.Path)}; choose another.");

        OrchestrationConfig config;
        try
        {
            var pending = files.Skip(1).ToDictionary(f => f.Path, f => f.Content);
            var root    = TeamConfigLoader.ParseObject(files[0].Content, teamPath);
            config      = TeamCompiler.Compile(TeamConfigLoader.Load(root, teamPath, pending));
        }
        catch (Exception ex) when (ex is TeamConfigException or FileNotFoundException)
        {
            throw new TemplateException($"The '{template.Name}' template doesn't produce a valid team file ({template.Location}):\n{ex.Message}", ex);
        }

        return new Scaffold(template, values, files, config);
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
