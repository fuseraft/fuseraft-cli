using System.Text.RegularExpressions;
using fuseraft.Cli.Team;

namespace fuseraft.Cli.Templates;

/// <summary>Reads a template from a folder, a lone team file, or the built-ins embedded in the binary.</summary>
public static partial class TemplateLoader
{
    public const string ManifestFile = "template.yaml";
    public const string ResourcePrefix = "templates/";

    /// <summary>Names reserved for the variables every template gets.</summary>
    public static readonly IReadOnlyList<string> BuiltinVariables = ["model", "endpoint", "project"];

    private static readonly string[] DefaultTeamFiles = ["team.yaml", "team.yml", "team.json"];
    private const long MaxFileBytes  = 1024 * 1024;
    private const int  MaxFiles      = 200;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex NameRule();

    /// <summary>True when <paramref name="name"/> can name a template: lowercase letters, digits, '-' and '_'.</summary>
    public static bool IsValidName(string name) => NameRule().IsMatch(name);

    /// <summary>Loads the template in <paramref name="dir"/>; its name defaults to the folder's.</summary>
    public static TeamTemplate FromDirectory(string dir, TemplateSource source)
    {
        dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (!Directory.Exists(dir))
            throw new TemplateException($"Template folder not found: {dir}");

        var files = new List<TemplateFile>();
        string? manifestText = null;
        foreach (var path in EnumerateFiles(dir))
        {
            var rel = Path.GetRelativePath(dir, path).Replace('\\', '/');
            if (rel == ManifestFile) { manifestText = ReadText(path); continue; }
            if (IsDocumentation(rel)) continue;
            if (files.Count == MaxFiles)
                throw new TemplateException($"{dir}: a template holds at most {MaxFiles} files.");
            files.Add(new TemplateFile(rel, ReadText(path)));
        }

        return Build(files, manifestText, Path.GetFileName(dir).ToLowerInvariant(), source, dir);
    }

    /// <summary>
    /// Loads a lone team file as a template that writes that file and the markdown agent files it names
    /// from its own folder, so an example such as <c>Reviewer: agents/reviewer.md</c> travels whole.
    /// </summary>
    public static TeamTemplate FromFile(string file)
    {
        file = Path.GetFullPath(file);
        if (!File.Exists(file))
            throw new TemplateException($"Template file not found: {file}");
        var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
        var rel  = Path.GetFileName(file);
        var dir  = Path.GetDirectoryName(file)!;

        var text = ReadText(file);
        List<TemplateFile> files = [new(rel, text)];
        // Unquoted, {{model}} reads as a YAML flow map; fill every variable so the file parses.
        foreach (var agentFile in TeamConfigLoader.AgentFilePaths(file, TemplateRenderer.FillAll(text, "x")).Where(File.Exists))
        {
            var agentRel = Path.GetRelativePath(dir, agentFile);
            if (!agentRel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(agentRel))
                files.Add(new(agentRel.Replace('\\', '/'), ReadText(agentFile)));
        }
        return Build(files, manifestText: null, name, TemplateSource.Path, file, teamFileOverride: rel);
    }

    /// <summary>The templates embedded in the binary, keyed by folder name.</summary>
    public static IReadOnlyList<TeamTemplate> Builtins()
    {
        var asm = typeof(TemplateLoader).Assembly;
        var byFolder = new SortedDictionary<string, (List<TemplateFile> Files, string? Manifest)>(StringComparer.Ordinal);
        foreach (var resource in asm.GetManifestResourceNames())
        {
            var name = resource.Replace('\\', '/');
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            var rest  = name[ResourcePrefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash <= 0) continue;
            var folder = rest[..slash];
            var rel    = rest[(slash + 1)..];

            using var stream = asm.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            var content = reader.ReadToEnd();

            if (!byFolder.TryGetValue(folder, out var entry))
                byFolder[folder] = entry = ([], null);
            if (rel == ManifestFile) byFolder[folder] = entry with { Manifest = content };
            else if (!IsDocumentation(rel)) entry.Files.Add(new TemplateFile(rel, content));
        }

        return [.. byFolder.Select(kv =>
            Build([.. kv.Value.Files.OrderBy(f => f.RelativePath, StringComparer.Ordinal)], kv.Value.Manifest, kv.Key, TemplateSource.Builtin, $"built-in:{kv.Key}"))];
    }

    private static TeamTemplate Build(
        List<TemplateFile> files, string? manifestText, string fallbackName, TemplateSource source, string location,
        string? teamFileOverride = null)
    {
        var manifest = manifestText is null ? new TemplateManifest() : ParseManifest(manifestText, location);

        var name = manifest.Name ?? fallbackName;
        if (!IsValidName(name))
            throw new TemplateException(
                $"{location}: '{name}' can't name a template. Use lowercase letters, digits, '-' and '_'" +
                (manifest.Name is null ? ", or set 'name:' in template.yaml." : "."));

        var teamFile = teamFileOverride ?? manifest.TeamFile
            ?? DefaultTeamFiles.FirstOrDefault(f => files.Any(x => x.RelativePath == f))
            ?? throw new TemplateException($"{location}: no team file. Add team.yaml, or name the file with 'teamFile:' in template.yaml.");
        if (teamFile.Contains('/') || teamFile.Contains('\\'))
            throw new TemplateException($"{location}: teamFile '{teamFile}' must sit next to template.yaml, not in a subfolder.");
        if (!files.Any(f => f.RelativePath == teamFile))
            throw new TemplateException($"{location}: teamFile '{teamFile}' doesn't exist.");

        var variables = new List<TemplateVariable>();
        foreach (var (varName, spec) in manifest.Variables)
        {
            if (!TemplateRenderer.IsValidName(varName))
                throw new TemplateException($"{location}: variables.{varName}: a variable name is letters, digits and '_', and doesn't start with a digit.");
            if (BuiltinVariables.Contains(varName, StringComparer.OrdinalIgnoreCase))
                throw new TemplateException($"{location}: variables.{varName}: '{varName}' is built in; every template already has it.");
            variables.Add(new TemplateVariable(varName, spec?.Description, spec?.Default));
        }

        return new TeamTemplate(
            name,
            manifest.Title ?? name,
            manifest.Description ?? string.Empty,
            source,
            location,
            teamFile,
            variables,
            files);
    }

    private static TemplateManifest ParseManifest(string text, string location)
    {
        var at = $"{location}/{ManifestFile}";
        try
        {
            var root = TeamConfigLoader.ParseObject(text, ManifestFile);
            TeamConfigLoader.RejectCaseDuplicates(root, "");
            return TeamConfigLoader.Deserialize<TemplateManifest>(root, at);
        }
        catch (TeamConfigException ex)
        {
            throw new TemplateException(ex.Message.Replace($"'{ManifestFile}'", at), ex);
        }
    }

    // A template folder's README and LICENSE describe the template; they aren't part of its output.
    internal static bool IsDocumentation(string relativePath)
    {
        if (relativePath.Contains('/')) return false;
        var name = Path.GetFileNameWithoutExtension(relativePath);
        return name.Equals("README", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase);
    }

    // Dot-files and dot-folders (.git, .github, .DS_Store) are repo plumbing, never template output.
    private static IEnumerable<string> EnumerateFiles(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal))
            if (!Path.GetFileName(file).StartsWith('.') && !IsLink(file))
                yield return file;
        foreach (var sub in Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal))
            if (!Path.GetFileName(sub).StartsWith('.') && !IsLink(sub))
                foreach (var file in EnumerateFiles(sub))
                    yield return file;
    }

    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private static string ReadText(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes)
            throw new TemplateException($"{path}: larger than {MaxFileBytes / 1024} KB; a template holds text files.");
        try { return File.ReadAllText(path); }
        catch (Exception ex) { throw new TemplateException($"Cannot read '{path}': {ex.Message}", ex); }
    }
}
