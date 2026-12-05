namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Tool-use rules every agent gets, whether it runs in the REPL or in a team, so the two never drift
/// apart and no template has to repeat them.
/// </summary>
public static class AgentGuidance
{
    // Told "get_file_summary first, then startLine/maxLines; never cold-read", grok-4.7 read files that fit
    // in one call in 8–80 line slices, one 275-line doc nine times.
    /// <summary>Read a file whole when it fits; range only one that doesn't. Names search_symbol only for agents that have it.</summary>
    public static string ReadingFiles(bool hasSymbolSearch) =>
        "Reading files: read_file with no range returns a file whole when it fits in one call (about 20,000 chars, a few hundred lines), and most files do. Read those in one call, not in pieces. " +
        $"Only a file too big for that needs a range: find the part you need with {(hasSymbolSearch ? "grep_file or search_symbol" : "grep_file")}, " +
        "then read one range wide enough to cover it (a few hundred lines), not a series of 20–50 line windows.";

    /// <summary>Don't re-read a file to edit it when its content is still in context.</summary>
    public const string ReuseReads =
        "A file you read this session and haven't changed since is still verified while its content is in your context: " +
        "take patch_file's oldText from that read instead of reading the lines again. Re-read when the file changed, or when its result was elided.";
}
