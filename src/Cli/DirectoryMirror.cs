namespace fuseraft.Cli;

/// <summary>Installs a folder by mirroring it: used by <c>fuseraft skills add</c> and <c>fuseraft templates add</c>.</summary>
internal static class DirectoryMirror
{
    /// <summary>
    /// Mirrors every file under <paramref name="sourceDir"/> into <paramref name="destDir"/>,
    /// preserving relative subdirectory structure and creating <paramref name="destDir"/> if
    /// needed. Existing files at the destination are overwritten, and — critically for
    /// <c>fuseraft skills add</c> or <c>templates add</c> re-installing one already installed — any file present
    /// in <paramref name="destDir"/> that no longer exists in <paramref name="sourceDir"/> is
    /// deleted. Without this, updating a skill whose author removed or renamed a bundled file
    /// (a <c>references/</c> doc, a <c>scripts/</c> file) leaves the stale copy behind forever:
    /// <c>read_skill_resource</c> would keep returning its old content indefinitely, since it
    /// reads straight from the installed directory with no knowledge the source ever changed.
    /// Directories left empty by that pruning are removed too (never <paramref name="destDir"/> itself).
    /// Git metadata (a <c>.git</c> directory, or the <c>.git</c> pointer file of a worktree or
    /// submodule) is never copied, so a stale one from an earlier install is pruned too.
    /// </summary>
    /// <param name="skipLinks">Leave out symbolic links, files and folders alike: a downloaded folder could otherwise link to a file elsewhere on this machine and have it copied in.</param>
    internal static void Mirror(string sourceDir, string destDir, bool skipLinks = false)
    {
        Directory.CreateDirectory(destDir);

        var sourceRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var filePath in EnumerateFiles(sourceDir, skipLinks))
        {
            var relative = Path.GetRelativePath(sourceDir, filePath);
            sourceRelativePaths.Add(relative);
            var destFile = Path.Combine(destDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
            File.Copy(filePath, destFile, overwrite: true);
        }

        foreach (var existingFile in Directory.EnumerateFiles(destDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(destDir, existingFile);
            if (!sourceRelativePaths.Contains(relative))
            {
                File.Delete(existingFile);
            }
        }

        // Longest paths first so a child directory is removed before the parent that only held it.
        var subDirs = Directory.EnumerateDirectories(destDir, "*", SearchOption.AllDirectories)
            .OrderByDescending(d => d.Length)
            .ToList();
        foreach (var dir in subDirs)
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
    }

    // Walks manually rather than using SearchOption.AllDirectories so a large .git tree is never descended into.
    private static IEnumerable<string> EnumerateFiles(string dir, bool skipLinks)
    {
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            if (!IsGitMetadata(file) && !(skipLinks && IsLink(file)))
                yield return file;
        }

        foreach (var subDir in Directory.EnumerateDirectories(dir))
        {
            if (IsGitMetadata(subDir) || (skipLinks && IsLink(subDir)))
                continue;
            foreach (var file in EnumerateFiles(subDir, skipLinks))
                yield return file;
        }
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    private static bool IsGitMetadata(string path) =>
        Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase);
}
