using System.Text.RegularExpressions;
using fuseraft.Core;
using fuseraft.Core.Subagents;
using YamlDotNet.Serialization;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// How the model writes its replies: a built-in style or your own markdown file in <c>.fuseraft/styles/</c> (the project's)
/// or <c>~/.fuseraft/styles/</c> (yours). A style is a block at the end of the system prompt.
/// </summary>
internal static partial class ReplOutputStyles
{
    internal sealed record Style(string Name, string Description, string Text, string Source);

    public const string Default = "default";

    private static readonly Style[] BuiltIn =
    [
        new(Default, "fuseraft's usual replies", "", "built-in"),
        new("concise", "Short answers: the result, no preamble or recap", """
            Keep replies short. Lead with the answer or the result; skip preamble, restating the question, and closing recaps.
            Use a sentence where you'd use a paragraph and a list only for genuinely parallel items. Show code or commands
            only when they're the answer. After making changes, report what changed in a line or two.
            """, "built-in"),
        new("explanatory", "Explains the why behind its choices as it works", """
            As you work, explain the reasoning a thoughtful senior engineer would share: why you chose this approach over the
            obvious alternatives, what the code you read told you about the project's design, and any trade-off or risk in the
            change. Keep each explanation brief and tied to this codebase, not generic advice. Put the explanations in a short
            "Why:" note after the relevant step rather than interrupting code.
            """, "built-in"),
        new("learning", "Teaches: leaves small, meaningful pieces for you to write", """
            The user wants to learn by doing. Do the scaffolding and the routine parts yourself, but for one or two small,
            meaningful pieces of logic per task (a condition, a loop body, an error case), leave a clearly marked
            TODO(human) in the code and stop: explain what the piece must do, the hints that matter, and how to check it.
            When the user says they've written it, read it and give specific, encouraging feedback. Explain concepts as they
            come up, briefly.
            """, "built-in"),
    ];

    public static IEnumerable<string> SearchDirs(string cwd) =>
        [Path.Combine(cwd, ".fuseraft", "styles"), Path.Combine(FuseraftPaths.GlobalRoot, "styles"), .. fuseraft.Core.Extensions.ExtensionStore.StyleDirs()];

    /// <summary>Every style, built-ins first, then files; a project's file wins over yours of the same name.</summary>
    public static List<Style> All(string cwd, IEnumerable<string>? dirs = null)
    {
        var styles = BuiltIn.ToList();
        var seen = new HashSet<string>(styles.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs ?? SearchDirs(cwd))
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.md").Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                if (!NamePattern().IsMatch(name) || !seen.Add(name)) continue;
                if (Read(file, name) is { } style) styles.Add(style);
            }
        }
        return styles;
    }

    public static Style? Find(string cwd, string? name, IEnumerable<string>? dirs = null) =>
        string.IsNullOrWhiteSpace(name) ? null
        : All(cwd, dirs).FirstOrDefault(s => s.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static Style? Read(string path, string name)
    {
        string content;
        try { content = File.ReadAllText(path); } catch { return null; }
        var body = content.TrimStart('\uFEFF').Replace("\r\n", "\n");
        string? description = null;
        if (SubagentDefinitionLoader.TrySplitFrontmatter(content, out var yaml, out var rest))
        {
            try
            {
                var fm = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(yaml) ?? [];
                description = fm.FirstOrDefault(kv => kv.Key.Equals("description", StringComparison.OrdinalIgnoreCase)).Value?.ToString()?.Trim();
            }
            catch { }
            body = rest;
        }
        body = body.Trim();
        if (body.Length == 0) return null;
        return new(name, description ?? body.Split('\n')[0].Trim(), body, path);
    }

    private const string Open = "<!-- output-style -->";
    private const string Close = "<!-- /output-style -->";

    /// <summary>The block a style adds to the system prompt; empty for the default style.</summary>
    public static string Block(Style? style) =>
        style is null || style.Text.Length == 0 ? ""
        : $"\n\n{Open}\n# Output style: {style.Name}\n\nThe user picked this style for your replies. Follow it in every reply, over any default habit of yours:\n\n{style.Text.Trim()}\n{Close}";

    /// <summary><paramref name="systemPrompt"/> with its style block replaced by <paramref name="style"/>'s (or removed).</summary>
    public static string Apply(string systemPrompt, Style? style)
    {
        var without = BlockPattern().Replace(systemPrompt, "");
        return without + Block(style);
    }

    /// <summary>The style named in <paramref name="systemPrompt"/>, or <see cref="Default"/>.</summary>
    public static string Current(string systemPrompt) =>
        CurrentPattern().Match(systemPrompt) is { Success: true } m ? m.Groups[1].Value : Default;

    [GeneratedRegex(@"\n\n<!-- output-style -->.*?<!-- /output-style -->", RegexOptions.Singleline)]
    private static partial Regex BlockPattern();

    [GeneratedRegex(@"<!-- output-style -->\n# Output style: (\S+)")]
    private static partial Regex CurrentPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex NamePattern();
}
