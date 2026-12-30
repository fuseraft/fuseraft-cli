using System.Text.RegularExpressions;
using fuseraft.Core.Commands;

namespace fuseraft.Core.Skills;

/// <summary>
/// The words typed after <c>$name</c>, put into a skill's text: <c>$ARGUMENTS</c> becomes all of them, and, in a skill that
/// declares an <c>argument-hint</c>, <c>$1</c>…<c>$9</c> each one (quotes group words). Without the hint, "$5" in a skill
/// written before placeholders existed is a price or a shell variable, so it's left alone.
/// </summary>
public static class SkillArguments
{
    private static readonly Regex All = new(@"\$ARGUMENTS\b", RegexOptions.Compiled);
    private static readonly Regex Positional = new(@"\$([1-9])(?![0-9])", RegexOptions.Compiled);
    private static readonly Regex Frontmatter = new(@"\A---[ \t]*\r?\n(.*?)^---[ \t]*$", RegexOptions.Singleline | RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex IndentedHint = new(@"^[ \t]+argument-hint[ \t]*:[ \t]*\S", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>Whether <paramref name="text"/> has a placeholder this fills.</summary>
    public static bool UsesPlaceholders(string text, bool positional) =>
        All.IsMatch(text) || (positional && Positional.IsMatch(text));

    /// <summary><paramref name="text"/> with its placeholders filled from <paramref name="arguments"/>.</summary>
    public static string Fill(string text, string arguments, bool positional)
    {
        var args = arguments.Trim();
        var words = CustomCommand.SplitArguments(args);
        var filled = !positional ? text : Positional.Replace(text, m =>
        {
            var index = m.Groups[1].Value[0] - '1';
            return index < words.Count ? words[index] : string.Empty;
        });
        return All.Replace(filled, _ => args);
    }

    /// <summary><paramref name="text"/> with its placeholders emptied, for a skill nobody typed arguments for.</summary>
    public static string Clear(string text, bool positional) =>
        UsesPlaceholders(text, positional) ? Fill(text, string.Empty, positional) : text;

    /// <summary><see cref="Clear(string, bool)"/> for a skill's whole SKILL.md text, reading its hint from the frontmatter.</summary>
    public static string Clear(string skillMarkdown) =>
        Clear(skillMarkdown, positional: Hint(skillMarkdown, null) is not null || HasMetadataHint(skillMarkdown));

    /// <summary>The hint a skill gives for its arguments: top-level <c>argument-hint</c>, else under <c>metadata</c>.</summary>
    public static string? Hint(string? skillMarkdown, IDictionary<string, string>? metadata) =>
        FrontmatterFieldReader.ExtractField(skillMarkdown, "argument-hint")
        ?? (metadata is not null && metadata.TryGetValue("argument-hint", out var hint) && !string.IsNullOrWhiteSpace(hint) ? hint.Trim() : null);

    // load_skill's result is the SKILL.md text, so a hint under metadata is read from its indented line.
    private static bool HasMetadataHint(string text) =>
        Frontmatter.Match(text) is { Success: true } block && IndentedHint.IsMatch(block.Groups[1].Value);
}
