namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Directories that hold build output, dependencies, or VCS metadata rather than source —
/// walking into them wastes tool calls and, for content search, can blow up result size by
/// matching inside compiled binaries (.dll/.pdb) read as text. Shared by every plugin that
/// recursively enumerates files from a directory the model does not pin to a specific path.
/// </summary>
internal static class DirectoryFilters
{
    internal static readonly string[] DefaultExcludedDirs =
        [".git", "node_modules", "bin", "obj", ".vs", ".idea", ".nuget", "packages", ".venv", "__pycache__", "vendor"];

    // .fuseraft/ holds team files, skills and bots the model is asked to work on, so it is walked; its context/
    // folder is skipped because `fuseraft context add` copies whole documents there, which would duplicate every match.
    private static readonly string[] ExcludedSubtrees = [Path.Combine(".fuseraft", "context")];

    // Checks only path segments below `root`, not `root`'s own path. Without this, a caller
    // that explicitly points `root` at (or inside) an excluded tree — e.g. searching directly
    // in a package cache located under a ".nuget" or "vendor" directory — would have every
    // single result filtered out, because the excluded name is also a prefix segment of every
    // returned path. Exclusion is meant to stop an unscoped walk from wandering into these
    // trees, not to block a caller who asked to look there on purpose.
    internal static bool IsExcluded(string path, string root, string[]? excludedDirs = null)
    {
        var sep  = Path.DirectorySeparatorChar;
        var dirs = excludedDirs ?? DefaultExcludedDirs;

        string relative;
        try { relative = Path.GetRelativePath(root, path); }
        catch { relative = path; }

        // Case-insensitive on Windows/macOS's default filesystems, where a directory created
        // as "Bin" or "Node_Modules" is the same directory as "bin"/"node_modules" and must
        // still be excluded; case-sensitive on Linux, where they're genuinely different paths.
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return dirs.Any(d => ContainsSegments(relative, d, sep, comparison))
            || (excludedDirs is null && ExcludedSubtrees.Any(t => ContainsSegments(relative, t, sep, comparison)));
    }

    private static bool ContainsSegments(string relative, string segments, char sep, StringComparison comparison) =>
        relative.Contains($"{sep}{segments}{sep}", comparison) ||
        relative.StartsWith($"{segments}{sep}", comparison) ||
        relative.EndsWith($"{sep}{segments}", comparison) ||
        relative.Equals(segments, comparison);
}
