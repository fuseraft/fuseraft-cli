using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace fuseraft.Infrastructure.Tools;

/// <summary>A short outline of an offloaded tool result, so the agent can read the part it needs rather than all of it.</summary>
public static partial class ToolResultOutline
{
    internal const int MaxChars = 1_500;
    private const int MaxLineChars = 160;
    private const int EdgeLines = 5;
    private const int MaxIssueLines = 10;
    private const int MaxFiles = 15;

    /// <summary>The outline, ending in a newline; empty when there's nothing useful to say.</summary>
    public static string Build(string content)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        var lines = content.Split('\n');
        var sb = new StringBuilder();
        sb.Append($"Outline: {lines.Length:N0} lines\n");
        var isSearch = false;

        if (JsonShape(content) is { } json)
            sb.Append(json).Append('\n');
        else if (MatchesByFile(lines) is { Count: > 0 } files)
        {
            isSearch = true;
            sb.Append($"Matches by file ({files.Count:N0} file{(files.Count == 1 ? "" : "s")}):\n");
            foreach (var (file, count) in files.OrderByDescending(f => f.Value).ThenBy(f => f.Key, StringComparer.Ordinal).Take(MaxFiles))
                sb.Append($"  {Clip(file)} — {count:N0}\n");
            if (files.Count > MaxFiles) sb.Append($"  … {files.Count - MaxFiles:N0} more files\n");
        }
        else
        {
            sb.Append("First lines:\n");
            for (var i = 0; i < Math.Min(EdgeLines, lines.Length); i++)
                sb.Append($"  {i + 1}: {Clip(lines[i])}\n");
            if (lines.Length > EdgeLines * 2)
            {
                sb.Append("Last lines:\n");
                for (var i = lines.Length - EdgeLines; i < lines.Length; i++)
                    sb.Append($"  {i + 1}: {Clip(lines[i])}\n");
            }
        }

        // In search output every line is a match for whatever was searched, error or not.
        var issues = new List<int>();
        for (var i = 0; i < lines.Length && !isSearch; i++)
            if (Issue().IsMatch(lines[i])) issues.Add(i);
        if (issues.Count > 0)
        {
            sb.Append($"Errors and warnings ({issues.Count:N0} line{(issues.Count == 1 ? "" : "s")}" +
                      (issues.Count > MaxIssueLines ? $", first {MaxIssueLines}" : "") + "):\n");
            foreach (var i in issues.Take(MaxIssueLines))
                sb.Append($"  {i + 1}: {Clip(lines[i])}\n");
        }

        if (sb.Length <= MaxChars) return sb.ToString();
        var cut = sb.ToString(0, MaxChars);
        return cut[..(cut.LastIndexOf('\n') + 1)] + "  …\n";
    }

    private static string Clip(string line)
    {
        line = line.TrimEnd('\r').Trim();
        return line.Length <= MaxLineChars ? line : line[..MaxLineChars] + "…";
    }

    private static string? JsonShape(string content)
    {
        var trimmed = content.TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '[')) return null;
        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                return $"JSON: an array of {root.GetArrayLength():N0} items" +
                       (root.GetArrayLength() > 0 && root[0].ValueKind == JsonValueKind.Object
                           ? $", each with keys like {string.Join(", ", root[0].EnumerateObject().Take(12).Select(p => p.Name))}" : "");
            if (root.ValueKind == JsonValueKind.Object)
            {
                var parts = root.EnumerateObject().Take(20).Select(p => p.Value.ValueKind switch
                {
                    JsonValueKind.Array  => $"{p.Name} [{p.Value.GetArrayLength():N0}]",
                    JsonValueKind.Object => $"{p.Name} {{…}}",
                    _                    => p.Name,
                });
                var count = root.EnumerateObject().Count();
                return $"JSON: an object with {count:N0} key{(count == 1 ? "" : "s")}: {string.Join(", ", parts)}{(count > 20 ? ", …" : "")}";
            }
        }
        catch (JsonException) { }
        return null;
    }

    // Search output in either of the two shapes the search tools use: a file line followed by "  L12: …" lines, or
    // "path:L12  …" lines. Null unless most lines are matches.
    private static Dictionary<string, int>? MatchesByFile(string[] lines)
    {
        var files = new Dictionary<string, int>(StringComparer.Ordinal);
        string? current = null;
        int matchLines = 0, nonBlank = 0;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("[RESULTS]", StringComparison.Ordinal)) continue;
            nonBlank++;
            if (GroupedMatch().IsMatch(line) && current is not null)
            {
                files[current] = files.GetValueOrDefault(current) + 1;
                matchLines++;
            }
            else if (InlineMatch().Match(line) is { Success: true } m)
            {
                var file = m.Groups["file"].Value;
                files[file] = files.GetValueOrDefault(file) + 1;
                matchLines++;
            }
            else if (!char.IsWhiteSpace(line[0]))
            {
                current = line.Trim();
                matchLines++;
            }
        }
        return nonBlank > 0 && matchLines * 10 >= nonBlank * 9 && files.Count > 0 ? files : null;
    }

    [GeneratedRegex(@"^\s+L\d+:")]
    private static partial Regex GroupedMatch();

    [GeneratedRegex(@"^(?<file>(?:[A-Za-z]:)?[^\s:][^:]*):L\d+\s")]
    private static partial Regex InlineMatch();

    [GeneratedRegex(@"\b(error|errors|failed|failure|exception|warning|panic|fatal)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Issue();
}
