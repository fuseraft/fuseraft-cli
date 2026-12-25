namespace fuseraft.Cli.Display;

/// <summary>Shortens a path for display: relative to a root when it lies under it, unchanged otherwise.</summary>
public static class DisplayPath
{
    public static string Relative(string path, string root)
    {
        try
        {
            var abs = Path.GetFullPath(path, root);
            var rel = Path.GetRelativePath(root, abs);
            var outside = rel == "." || rel == ".." || Path.IsPathRooted(rel)
                || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            return outside ? path : rel;
        }
        catch { return path; }
    }

    /// <summary>The path with the home folder written as <c>~</c>.</summary>
    public static string Home(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && path.StartsWith(home, StringComparison.Ordinal) && (path.Length == home.Length || path[home.Length] is '/' or '\\')
            ? "~" + path[home.Length..] : path;
    }
}
