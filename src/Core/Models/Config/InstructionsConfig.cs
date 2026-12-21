using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>Which instruction files a chat reads, how much of them, and the user's own standing instructions.</summary>
public record InstructionsConfig
{
    /// <summary>Default instruction file name looked for in each folder.</summary>
    public const string DefaultFileName = "AGENTS.md";

    /// <summary>Names to look for in each folder, first found wins, e.g. AGENTS.md then CLAUDE.md. Null looks for AGENTS.md.</summary>
    [JsonPropertyName("fileNames")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? FileNames { get; init; }

    /// <summary>Most bytes of project instruction files read in all; the rest is cut. Null reads them whole.</summary>
    [JsonPropertyName("maxBytes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxBytes { get; init; }

    /// <summary>The user's own instructions, added to every chat.</summary>
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    [JsonIgnore]
    public bool IsEmpty => FileNames is null && MaxBytes is null && string.IsNullOrWhiteSpace(Text);

    /// <summary>Why <paramref name="name"/> can't be an instruction file name, or null: a relative .md path that stays in its folder.</summary>
    public static string? FileNameProblem(string name) =>
        !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? $"'{name}' isn't a markdown file; instruction files end in .md."
        : Path.IsPathRooted(name) || name.StartsWith('~') || name.Replace('\\', '/').Split('/').Any(p => p is ".." or "")
            ? $"'{name}' must be a path inside each folder, such as CLAUDE.md or .github/copilot-instructions.md."
        : null;
}
