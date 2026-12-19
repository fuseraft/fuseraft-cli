using System.Text;
using System.Text.RegularExpressions;

namespace fuseraft.Cli.Templates;

/// <summary>
/// Fills <c>{{name}}</c> placeholders in template text. A line that uses a variable with no value is
/// left out, <c>\{{</c> is a literal <c>{{</c>, and an unknown name is an error. Nothing else is
/// special: templates stay declarative, like team files.
/// </summary>
public static partial class TemplateRenderer
{
    [GeneratedRegex(@"\\\{\{|\{\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex Token();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex NameRule();

    /// <summary>True when <paramref name="name"/> can be used as <c>{{name}}</c>.</summary>
    public static bool IsValidName(string name) => NameRule().IsMatch(name);

    /// <summary>The variable names <paramref name="text"/> uses, in order of first use.</summary>
    public static IReadOnlyList<string> NamesUsed(string text) =>
        [.. Token().Matches(text).Where(m => m.Groups[1].Success).Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Replaces every variable in <paramref name="text"/> with <paramref name="value"/>, for reading a template's structure.</summary>
    public static string FillAll(string text, string value) =>
        Token().Replace(text, m => m.Groups[1].Success ? value : "{{");

    /// <summary>
    /// Renders <paramref name="text"/>. <paramref name="values"/> holds every known variable, matched
    /// without regard to case; a null or empty value removes each line that uses it.
    /// <paramref name="file"/> names the file in error messages.
    /// </summary>
    public static string Render(string text, IReadOnlyDictionary<string, string?> values, string file)
    {
        var lookup  = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
        var errors  = new List<string>();
        var output  = new StringBuilder(text.Length);
        var lineNo  = 0;

        foreach (var line in SplitKeepingNewlines(text))
        {
            lineNo++;
            var drop = false;
            var rendered = Token().Replace(line, m =>
            {
                if (!m.Groups[1].Success) return "{{";
                var name = m.Groups[1].Value;
                if (!lookup.TryGetValue(name, out var value))
                {
                    errors.Add($"{file}:{lineNo}: unknown variable {{{{{name}}}}}");
                    return m.Value;
                }
                if (string.IsNullOrEmpty(value)) drop = true;
                return value ?? string.Empty;
            });
            if (!drop) output.Append(rendered);
        }

        if (errors.Count > 0)
            throw new TemplateException(
                string.Join('\n', errors) +
                $"\nKnown variables: {string.Join(", ", lookup.Keys.Order(StringComparer.OrdinalIgnoreCase))}. " +
                "Declare a new one under 'variables:' in template.yaml, or write \\{{ for a literal {{.");
        return output.ToString();
    }

    private static IEnumerable<string> SplitKeepingNewlines(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            if (nl < 0) { yield return text[start..]; yield break; }
            yield return text[start..(nl + 1)];
            start = nl + 1;
        }
    }
}
