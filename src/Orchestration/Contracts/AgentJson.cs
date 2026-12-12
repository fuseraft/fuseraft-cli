using System.Text;

namespace fuseraft.Orchestration.Contracts;

/// <summary>Normalizes JSON an agent wrote before a gate parses it.</summary>
public static class AgentJson
{
    /// <summary>
    /// Escapes raw control characters inside string literals. Valid JSON has none, so it passes through
    /// unchanged; agents that paste a multi-line command into a string get it parsed instead of rejected.
    /// </summary>
    public static string Repair(string json)
    {
        StringBuilder? sb = null;
        bool inString = false, escaped = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            string? replacement = null;
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                else if (c < ' ')
                    replacement = c switch { '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", _ => $"\\u{(int)c:x4}" };
            }
            else if (c == '"') inString = true;

            if (replacement is not null)
            {
                sb ??= new StringBuilder(json, 0, i, json.Length + 16);
                sb.Append(replacement);
            }
            else sb?.Append(c);
        }
        return sb?.ToString() ?? json;
    }
}
