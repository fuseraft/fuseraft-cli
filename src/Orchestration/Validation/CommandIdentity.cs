namespace fuseraft.Orchestration.Validation;

/// <summary>When two command texts name the same command: equal after whitespace is collapsed, case kept, nothing partial.</summary>
public static class CommandIdentity
{
    /// <summary>The text compared: every run of whitespace (newlines and tabs too) as one space, trimmed.</summary>
    public static string Key(string command) =>
        string.Join(' ', command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> are the same command.</summary>
    public static bool Same(string a, string b) => string.Equals(Key(a), Key(b), StringComparison.Ordinal);
}
