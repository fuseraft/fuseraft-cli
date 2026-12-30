using System.Text.RegularExpressions;
using fuseraft.Core.Commands;

namespace fuseraft.Core.Skills;

/// <summary>
/// The words typed after <c>$name</c>, put into a skill's text the way Claude Code does it, so a skill behaves the same in
/// both: <c>$ARGUMENTS</c> is everything as typed, <c>$ARGUMENTS[N]</c> and <c>$N</c> are one word counted from 0 (quotes
/// group words), and <c>$issue</c> is the word at that name's place in the skill's <c>arguments</c> list. A <c>$N</c> with no
/// word stays as written, so "$5" in prose survives; a named one becomes empty. When nothing took the words, they're added
/// after the skill as <c>ARGUMENTS: …</c>.
/// </summary>
public static class SkillArguments
{
    /// <summary>What a skill says about its arguments: the hint shown beside its name, and the names its placeholders use.</summary>
    public sealed record Spec(string? Hint, IReadOnlyList<string> Names)
    {
        public static readonly Spec None = new(null, []);
    }

    // \$ is left exactly as written: Claude Code neither fills nor unescapes it.
    private static readonly Regex Placeholder = new(
        @"\\\$|\$ARGUMENTS\[(\d+)\]|\$ARGUMENTS(?![A-Za-z0-9_])|\$(\d+)|\$([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);
    private static readonly Regex Frontmatter = new(@"\A---[ \t]*\r?\n.*?^---[ \t]*$", RegexOptions.Singleline | RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex FrontmatterBody = new(@"\A---[ \t]*\r?\n(.*?)^---[ \t]*$", RegexOptions.Singleline | RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex ArgumentsKey = new(@"^([ \t]*)arguments[ \t]*:[ \t]*(.*?)[ \t]*$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex IndentedHint = new(@"^[ \t]+argument-hint[ \t]*:[ \t]*(?:""([^""]*)""|'([^']*)'|(\S.*?))[ \t]*$", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>A <c>$name args</c> turn's text: the skill with its placeholders filled, or with the words added after it when none took them.</summary>
    public static string Expand(string skillText, string arguments, Spec spec)
    {
        var args = arguments.Trim();
        var (text, received) = Fill(skillText, args, spec.Names);
        return args.Length == 0 || received ? text : $"{text.TrimEnd()}\n\nARGUMENTS: {args}";
    }

    /// <summary>A skill the model loaded itself, given no words: <c>$ARGUMENTS</c> and named placeholders empty, <c>$N</c> as written.</summary>
    public static string Clear(string skillText, Spec spec) => Fill(skillText, string.Empty, spec.Names).Text;

    /// <summary><see cref="Clear(string, Spec)"/> for a whole SKILL.md text, reading its argument names from its frontmatter.</summary>
    public static string Clear(string skillMarkdown) => Clear(skillMarkdown, Read(skillMarkdown, null));

    /// <summary>A skill's <c>argument-hint</c> and <c>arguments</c>, at the top of its frontmatter or under <c>metadata</c>.</summary>
    public static Spec Read(string? skillMarkdown, IDictionary<string, string>? metadata)
    {
        var block = skillMarkdown is null ? null : FrontmatterBody.Match(skillMarkdown) is { Success: true } m ? m.Groups[1].Value : null;
        var hint = FrontmatterFieldReader.ExtractField(skillMarkdown, "argument-hint")
            ?? (block is not null && IndentedHint.Match(block) is { Success: true } h ? FirstGroup(h) : null)
            ?? Meta(metadata, "argument-hint");
        var names = block is not null ? Names(block) : [];
        if (names.Count == 0 && Meta(metadata, "arguments") is { } listed) names = SplitNames(listed);
        return hint is null && names.Count == 0 ? Spec.None : new Spec(hint, names);
    }

    private static (string Text, bool Received) Fill(string skillText, string args, IReadOnlyList<string> names)
    {
        // The frontmatter is the skill's metadata, not its instructions: a "$5" in its description stays.
        var head = Frontmatter.Match(skillText) is { Success: true } fm ? fm.Length : 0;
        var words = args.Length == 0 ? [] : CustomCommand.SplitArguments(args);
        var received = false;
        var body = Placeholder.Replace(skillText[head..], m =>
        {
            if (m.Value == "\\$") return m.Value;
            if (m.Groups[1].Success || m.Groups[2].Success)
            {
                var digits = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                if (!int.TryParse(digits, out var index) || index >= words.Count) return m.Value;
                received = true;
                return words[index];
            }
            if (m.Groups[3].Success)
            {
                var at = IndexOf(names, m.Groups[3].Value);
                if (at < 0) return m.Value;
                received = true;
                return at < words.Count ? words[at] : string.Empty;
            }
            if (args.Length > 0) received = true;
            return args;
        });
        return (skillText[..head] + body, received);
    }

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (var i = 0; i < names.Count; i++)
            if (names[i] == name) return i;
        return -1;
    }

    // arguments: issue branch | arguments: [issue, branch] | arguments: then "- issue" lines; top level or under metadata.
    private static IReadOnlyList<string> Names(string block)
    {
        foreach (Match key in ArgumentsKey.Matches(block))
        {
            var inline = key.Groups[2].Value;
            if (inline.Length > 0) return SplitNames(inline);
            var indent = key.Groups[1].Value.Length;
            var items = new List<string>();
            foreach (var line in block[(key.Index + key.Length)..].Split('\n').Skip(1))
            {
                var trimmed = line.TrimStart();
                if (trimmed.Length == 0) continue;
                if (line.Length - trimmed.Length < indent || !trimmed.StartsWith('-')) break;
                if (Unquote(trimmed[1..].Trim()) is { Length: > 0 } item) items.Add(item);
            }
            if (items.Count > 0) return items;
        }
        return [];
    }

    private static IReadOnlyList<string> SplitNames(string value) =>
        [.. value.Trim().TrimStart('[').TrimEnd(']')
            .Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Unquote).Where(n => n.Length > 0)];

    private static string Unquote(string value) => value.Trim().Trim('"', '\'');

    private static string? FirstGroup(Match m) =>
        (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value) is { Length: > 0 } v ? v.Trim() : null;

    private static string? Meta(IDictionary<string, string>? metadata, string key) =>
        metadata is not null && metadata.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
}
