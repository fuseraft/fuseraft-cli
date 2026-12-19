using System.Diagnostics;

namespace fuseraft.Cli.Commands.Skills;

/// <summary>Fetches a skill from a git repository for <c>fuseraft skills add</c>: any host, through the git on PATH.</summary>
internal static class SkillGitSource
{
    private static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(2);

    // Deep enough for skills/<name>/SKILL.md and plugins/<plugin>/skills/<name>/SKILL.md.
    private const int SearchDepth = 4;

    /// <summary>
    /// True for a repository URL: https://, ssh://, file://, or scp-style git@host:path. Plain http:// and git:// are
    /// left out, since nothing checks what they bring back on the way.
    /// </summary>
    internal static bool IsGitUrl(string source) =>
        source.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || source.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
        || source.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
        || (source.StartsWith("git@", StringComparison.Ordinal) && source.IndexOf(':') > "git@".Length);

    /// <summary>True for a plain http:// or git:// URL, which <see cref="IsGitUrl"/> leaves out.</summary>
    internal static bool IsUnencryptedUrl(string source) =>
        source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || source.StartsWith("git://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Shallow-clones <paramref name="url"/> into <paramref name="dest"/>. Null on success, otherwise what went wrong.</summary>
    /// <remarks>
    /// Symlinks are checked out as plain files, so nothing in the clone points outside it. Git never asks for a
    /// password: a private repository needs credentials git already has (an SSH key, a credential helper).
    /// </remarks>
    internal static async Task<string?> CloneAsync(string url, string? gitRef, string dest, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
        };
        foreach (var arg in new[] { "-c", "core.symlinks=false", "clone", "--depth", "1", "--quiet", "--no-tags" })
            psi.ArgumentList.Add(arg);
        if (!string.IsNullOrWhiteSpace(gitRef))
        {
            psi.ArgumentList.Add("--branch");
            psi.ArgumentList.Add(gitRef.Trim());
        }
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(url);
        psi.ArgumentList.Add(dest);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";

        Process? process;
        try { process = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception) { return "git isn't installed, or isn't on PATH."; }
        if (process is null) return "git didn't start.";

        using (process)
        {
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            _ = process.StandardOutput.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CloneTimeout);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                cancellationToken.ThrowIfCancellationRequested();
                return $"git took longer than {CloneTimeout.TotalMinutes:0} minutes.";
            }
            if (process.ExitCode == 0) return null;
            var message = (await stderr).Trim();
            return message.Length > 0 ? message : $"git exited with code {process.ExitCode}.";
        }
    }

    /// <summary>
    /// The skill folder in a clone: <paramref name="subPath"/> when given; otherwise the root when it holds a SKILL.md,
    /// or the only folder below it that does. Returns an error instead when there's none, several, or the path leaves
    /// the clone.
    /// </summary>
    internal static (string? Dir, string? Error) FindSkill(string root, string? subPath)
    {
        root = Path.GetFullPath(root);
        if (!string.IsNullOrWhiteSpace(subPath))
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, subPath.Trim())));
            if (Path.GetFileName(full).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
                full = Path.GetDirectoryName(full)!;
            var inside = full.Equals(root, StringComparison.Ordinal)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            if (!inside) return (null, $"--path {subPath} is outside the repository.");
            return File.Exists(Path.Combine(full, "SKILL.md"))
                ? (full, null)
                : (null, $"The repository has no SKILL.md in {subPath}.");
        }

        if (File.Exists(Path.Combine(root, "SKILL.md"))) return (root, null);

        var found = Directory.EnumerateFiles(root, "SKILL.md", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth     = SearchDepth,
                IgnoreInaccessible    = true,
            })
            .Select(Path.GetDirectoryName)
            .OfType<string>()
            .Where(d => !Path.GetRelativePath(root, d).Split(Path.DirectorySeparatorChar).Contains(".git"))
            .Order(StringComparer.Ordinal)
            .ToList();

        return found.Count switch
        {
            0 => (null, "The repository has no SKILL.md."),
            1 => (found[0], null),
            _ => (null, $"The repository holds {found.Count} skills. Pick one with --path:\n"
                        + string.Join("\n", found.Take(30).Select(d => "  " + Path.GetRelativePath(root, d).Replace('\\', '/')))
                        + (found.Count > 30 ? $"\n  …and {found.Count - 30} more" : string.Empty)),
        };
    }

    /// <summary>Removes a clone, read-only git objects included.</summary>
    internal static void DeleteClone(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
