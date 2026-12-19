namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// What a chat is for (<c>repl --profile</c>): <c>coding</c>, the default, or <c>work</c>, for documents, spreadsheets,
/// research and files, for people who may not write code. A profile picks the system prompt and the tools a chat starts with.
/// </summary>
internal static class ReplProfile
{
    internal const string Coding = "coding";
    internal const string Work = "work";

    internal static readonly IReadOnlyList<string> Names = [Coding, Work];

    /// <summary>The profile as a chat stores it: null for coding, so a coding chat's snapshot is unchanged.</summary>
    internal static bool TryParse(string? name, out string? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(name)) return true;
        var trimmed = name.Trim().ToLowerInvariant();
        if (trimmed == Coding) return true;
        if (trimmed != Work) return false;
        profile = Work;
        return true;
    }

    internal static bool IsWork(string? profile) => profile == Work;

    /// <summary>Optional tool groups the profile turns on, like <c>--plugins</c>.</summary>
    internal static IReadOnlyList<string> Plugins(string? profile) => IsWork(profile) ? ["Documents", "Http"] : [];

    /// <summary>Tool groups the profile starts with off; the tools menu can still turn them on.</summary>
    internal static IReadOnlyList<string> Disabled(string? profile) => IsWork(profile) ? ["Git"] : [];
}
