using System.Text.RegularExpressions;

namespace fuseraft.Core.Bots;

/// <summary>
/// Adds a rule to a bot file's <c>approvals.allow</c> with the smallest edit to the text, so the file keeps its layout and
/// comments and the change reads as one line in a diff. The result is parsed again and kept only when the one thing that
/// changed is that rule; anything the editor doesn't recognise is left alone (null).
/// </summary>
public static partial class BotFileEditor
{
    public static string? AddAllowRule(BotDefinition bot, string content, string rule)
    {
        if (bot.Allow.Contains(rule, StringComparer.OrdinalIgnoreCase)) return null;
        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines   = content.Replace("\r\n", "\n").Split('\n').ToList();

        var start = lines.FindIndex(l => l.Trim().Length > 0);
        if (start < 0 || lines[start].TrimEnd() != "---") return null;
        var end = lines.FindIndex(start + 1, l => l.TrimEnd() == "---");
        if (end < 0) return null;

        if (!Edit(lines, start + 1, end, Quote(rule))) return null;

        var edited = string.Join(newline, lines);
        var problems = new List<string>();
        if (!BotDefinitionLoader.TryParse(bot.SourcePath, edited, out var after, problems) || after is null) return null;
        var expected = bot with { Allow = [.. bot.Allow, rule] };
        return after.Fingerprint() == expected.Fingerprint()
            && after.Allow.Count == expected.Allow.Count
            && after.Instructions == bot.Instructions && after.Description == bot.Description && after.Goal == bot.Goal
            ? edited : null;
    }

    private static bool Edit(List<string> lines, int from, int to, string quoted)
    {
        var approvals = -1;
        for (var i = from; i < to; i++)
            if (ApprovalsKey().Match(lines[i]) is { Success: true }) { approvals = i; break; }

        if (approvals < 0)
        {
            lines.Insert(to, $"approvals:");
            lines.Insert(to + 1, $"  allow: [{quoted}]");
            return true;
        }

        var rest = ApprovalsKey().Match(lines[approvals]).Groups["rest"].Value.Trim();
        if (rest.StartsWith('{'))
        {
            // approvals: { allow: [a, b], deny: [...] } on one line.
            if (!rest.EndsWith('}')) return false;
            var line = lines[approvals];
            var allow = FlowAllow().Match(line);
            if (allow.Success)
            {
                var close = line.IndexOf(']', allow.Index + allow.Length);
                if (close < 0) return false;
                var inside = line[(allow.Index + allow.Length)..close];
                lines[approvals] = line[..close] + (inside.Trim().Length == 0 ? quoted : ", " + quoted) + line[close..];
            }
            else
            {
                var open = line.IndexOf('{');
                lines[approvals] = line[..(open + 1)] + $" allow: [{quoted}]," + line[(open + 1)..];
            }
            return true;
        }
        if (rest.Length > 0 && !rest.StartsWith('#')) return false;

        // A block mapping: its children are the indented lines after it.
        var childEnd = approvals + 1;
        while (childEnd < to && (lines[childEnd].Trim().Length == 0 || lines[childEnd].StartsWith(' ') || lines[childEnd].TrimStart().StartsWith('#')))
            childEnd++;
        string? indent = null;
        for (var i = approvals + 1; i < childEnd; i++)
        {
            if (lines[i].Trim().Length == 0 || lines[i].TrimStart().StartsWith('#')) continue;
            indent ??= lines[i][..(lines[i].Length - lines[i].TrimStart().Length)];
            var m = BlockAllow().Match(lines[i]);
            if (!m.Success || m.Groups["indent"].Value != indent) continue;

            var value = m.Groups["rest"].Value.Trim();
            if (value.StartsWith('['))
            {
                var close = lines[i].LastIndexOf(']');
                if (close < 0) return false;
                var inside = lines[i][(lines[i].IndexOf('[') + 1)..close];
                lines[i] = lines[i][..close] + (inside.Trim().Length == 0 ? quoted : ", " + quoted) + lines[i][close..];
                return true;
            }
            if (value.Length > 0 && !value.StartsWith('#')) return false;

            // allow: followed by "- item" lines.
            var last = i;
            string? itemIndent = null;
            for (var j = i + 1; j < childEnd; j++)
            {
                var t = lines[j].TrimStart();
                if (t.Length == 0 || t.StartsWith('#')) continue;
                var ind = lines[j][..(lines[j].Length - t.Length)];
                if (!t.StartsWith('-') || ind.Length < indent.Length) break;
                if (itemIndent is not null && ind != itemIndent) break;
                itemIndent = ind;
                last = j;
            }
            lines.Insert(last + 1, $"{itemIndent ?? indent + "  "}- {quoted}");
            return true;
        }
        lines.Insert(approvals + 1, $"{indent ?? "  "}allow: [{quoted}]");
        return true;
    }

    private static string Quote(string rule) => "\"" + rule.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    [GeneratedRegex(@"^approvals\s*:(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex ApprovalsKey();

    [GeneratedRegex(@"\ballow\s*:\s*\[", RegexOptions.IgnoreCase)]
    private static partial Regex FlowAllow();

    [GeneratedRegex(@"^(?<indent>\s+)allow\s*:(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex BlockAllow();
}
