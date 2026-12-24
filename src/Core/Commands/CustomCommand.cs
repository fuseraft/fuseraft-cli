using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;
using fuseraft.Core.Subagents;

namespace fuseraft.Core.Commands;

/// <summary>A user's own slash command: a markdown file whose body is the prompt <c>/name args</c> sends.</summary>
public sealed record CustomCommand(
    string  Name,
    string? Description,
    string? ArgumentHint,
    string  Body,
    string  Scope,
    string  SourcePath)
{
    /// <summary>
    /// The prompt for <paramref name="arguments"/>: <c>$ARGUMENTS</c> becomes all of them and <c>$1</c>…<c>$9</c> each
    /// one (quotes group words). A body with neither gets the arguments appended, so they're never lost.
    /// </summary>
    public string Expand(string arguments)
    {
        var args = arguments.Trim();
        var positional = SplitArguments(args);
        var usesPlaceholders = Body.Contains("$ARGUMENTS", StringComparison.Ordinal) || PositionalPattern.IsMatch(Body);

        var text = Body.Replace("$ARGUMENTS", args, StringComparison.Ordinal);
        text = PositionalPattern.Replace(text, m =>
        {
            var index = m.Groups[1].Value[0] - '1';
            return index < positional.Count ? positional[index] : string.Empty;
        });
        text = text.Trim();

        if (!usesPlaceholders && args.Length > 0)
            text += $"\n\nARGUMENTS: {args}";
        return text;
    }

    private static readonly Regex PositionalPattern = new(@"\$([1-9])(?![0-9])", RegexOptions.Compiled);

    /// <summary>Splits on whitespace, keeping "double" or 'single' quoted text together.</summary>
    public static IReadOnlyList<string> SplitArguments(string text)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        var inToken = false;
        foreach (var c in text)
        {
            if (quote is not null)
            {
                if (c == quote) quote = null;
                else current.Append(c);
                continue;
            }
            if (c is '"' or '\'') { quote = c; inToken = true; continue; }
            if (char.IsWhiteSpace(c))
            {
                if (inToken) { parts.Add(current.ToString()); current.Clear(); inToken = false; }
                continue;
            }
            current.Append(c);
            inToken = true;
        }
        if (inToken) parts.Add(current.ToString());
        return parts;
    }
}

public sealed record CustomCommandLoadResult(IReadOnlyList<CustomCommand> Commands, IReadOnlyList<string> Problems);

/// <summary>
/// Finds custom commands in <c>.fuseraft/commands</c> and <c>.agents/commands</c> (project), then the same under the
/// user's folders. A project command wins over a user one of the same name; a built-in command always wins over both.
/// </summary>
public static class CustomCommandLoader
{
    public const int MaxFileBytes = 64 * 1024;

    private static readonly Regex NamePattern = new(@"^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.Compiled);

    private static readonly HashSet<string> KnownFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "description", "argument-hint",
    };

    public static IReadOnlyList<(string Directory, string Scope)> DefaultSearchDirs(string cwd)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        (string, string)[] dirs =
        [
            (Path.Combine(cwd,  ".fuseraft", "commands"), "project"),
            (Path.Combine(cwd,  ".agents",   "commands"), "project"),
            (Path.Combine(FuseraftPaths.GlobalRoot, "commands"), "user"),
            (Path.Combine(home, ".agents",   "commands"), "user"),
            .. fuseraft.Core.Extensions.ExtensionStore.CommandDirs(),
        ];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. dirs.Select(d => (Path.GetFullPath(d.Item1), d.Item2)).Where(d => seen.Add(d.Item1))];
    }

    /// <summary>Loads every command; <paramref name="builtIns"/> are names (without the slash) a command may not take.</summary>
    public static CustomCommandLoadResult Load(IEnumerable<(string Directory, string Scope)> dirs, IReadOnlySet<string> builtIns)
    {
        var commands = new List<CustomCommand>();
        var problems = new List<string>();
        var byName   = new Dictionary<string, CustomCommand>(StringComparer.OrdinalIgnoreCase);

        foreach (var (dir, scope) in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            List<string> files;
            try
            {
                files = [.. Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly)
                    .Where(f => !Path.GetFileName(f).Equals("README.md", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f, StringComparer.Ordinal)];
            }
            catch (Exception ex)
            {
                problems.Add($"{dir}: could not list command files ({ex.Message})");
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    if (new FileInfo(file).Length > MaxFileBytes)
                    {
                        problems.Add($"{file}: skipped — larger than {MaxFileBytes / 1024} KB");
                        continue;
                    }
                    if (TryParse(file, scope, File.ReadAllText(file), problems) is not { } command) continue;
                    if (builtIns.Contains(command.Name))
                    {
                        problems.Add($"{file}: /{command.Name} is a built-in command, so this file is ignored");
                        continue;
                    }
                    if (byName.TryGetValue(command.Name, out var winner))
                    {
                        problems.Add($"{file}: /{command.Name} is shadowed by {winner.SourcePath} and was ignored");
                        continue;
                    }
                    byName[command.Name] = command;
                    commands.Add(command);
                }
                catch (Exception ex)
                {
                    problems.Add($"{file}: could not be read ({ex.Message})");
                }
            }
        }
        return new CustomCommandLoadResult(commands, problems);
    }

    /// <summary>Parses one command file; null (with the reason in <paramref name="problems"/>) when it can't be used.</summary>
    public static CustomCommand? TryParse(string path, string scope, string content, List<string> problems)
    {
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (!NamePattern.IsMatch(name))
        {
            problems.Add($"{path}: '{name}' isn't a valid command name (lowercase letters, digits, - and _)");
            return null;
        }

        string? description = null, hint = null;
        var body = content.TrimStart('\uFEFF').Replace("\r\n", "\n");
        if (SubagentDefinitionLoader.TrySplitFrontmatter(content, out var yaml, out var rest))
        {
            Dictionary<string, object?> fm;
            try
            {
                fm = new Dictionary<string, object?>(
                    new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(yaml) ?? [],
                    StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                problems.Add($"{path}: invalid frontmatter ({ex.Message.Split('\n')[0]})");
                return null;
            }
            description = fm.TryGetValue("description", out var d) ? d?.ToString()?.Trim() : null;
            hint        = fm.TryGetValue("argument-hint", out var h) ? h?.ToString()?.Trim() : null;
            var unknown = fm.Keys.Where(k => !KnownFields.Contains(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            if (unknown.Count > 0)
                problems.Add($"{path}: ignored field{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown)} (a command is only a prompt)");
            body = rest;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            problems.Add($"{path}: the file has no prompt");
            return null;
        }
        description ??= FirstLine(body);
        return new CustomCommand(name, description, hint, body.Trim(), scope, path);
    }

    private static string FirstLine(string body)
    {
        var line = body.Trim().Split('\n', 2)[0].Trim().TrimStart('#').Trim();
        return line.Length > 80 ? line[..80] + "…" : line;
    }
}
