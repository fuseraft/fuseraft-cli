using System.Diagnostics;
using fuseraft.Infrastructure.Context;
using Microsoft.Extensions.Logging;

namespace fuseraft.Infrastructure.Agents.Acp;

/// <summary>
/// The size and write time of each file in a workspace, so that what an outside agent changed with its own tools can be
/// found by comparing a snapshot taken before its turn with one taken after.
/// </summary>
public sealed class WorkspaceSnapshot
{
    /// <summary>A workspace with more files than this isn't snapshotted: the scan would cost more than the turn.</summary>
    public const int MaxFiles = 200_000;

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "node_modules", "bin", "obj", ".venv", "venv", "__pycache__", ".next", "dist", "target", ".gradle", ".idea", ".vs" };

    private readonly Dictionary<string, (long Size, long WriteTicks)> _files;

    private WorkspaceSnapshot(string root, Dictionary<string, (long, long)> files)
    {
        Root   = root;
        _files = files;
    }

    public string Root { get; }
    public int Count => _files.Count;

    /// <summary>Snapshots <paramref name="root"/>: git's tracked and unignored files in a repository, else a walk that skips build and dependency folders. Null when it can't be taken.</summary>
    public static async Task<WorkspaceSnapshot?> TakeAsync(string root, ILogger? logger = null, CancellationToken ct = default)
    {
        try
        {
            root = Path.GetFullPath(root);
            var paths = await GitFilesAsync(root, ct) ?? WalkFiles(root);
            if (paths is null)
            {
                logger?.LogWarning("Workspace '{Root}' has more than {Max} files; an outside agent's file changes there aren't recorded.", root, MaxFiles);
                return null;
            }
            var files = new Dictionary<string, (long, long)>(paths.Count, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var path in paths)
            {
                var info = new FileInfo(path);
                if (info.Exists) files[info.FullName] = (info.Length, info.LastWriteTimeUtc.Ticks);
            }
            return new WorkspaceSnapshot(root, files);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Couldn't snapshot workspace '{Root}'; an outside agent's file changes there aren't recorded.", root);
            return null;
        }
    }

    /// <summary>The files written or created since <paramref name="before"/>, and those removed.</summary>
    public IReadOnlyList<FileChange> ChangesSince(WorkspaceSnapshot before)
    {
        var changes = new List<FileChange>();
        foreach (var (path, stamp) in _files)
            if (!before._files.TryGetValue(path, out var old) || old != stamp)
                changes.Add(new FileChange(path, Deleted: false));
        foreach (var path in before._files.Keys)
            if (!_files.ContainsKey(path) && !File.Exists(path))
                changes.Add(new FileChange(path, Deleted: true));
        changes.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return changes;
    }

    // In a repository, the files git tracks or would track (ignored ones aren't the agent's work), listed relative to root.
    private static async Task<List<string>?> GitFilesAsync(string root, CancellationToken ct)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "ls-files", "-z", "--cached", "--others", "--exclude-standard" }) start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            _ = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) return null;
            var files = new List<string>();
            foreach (var name in (await output).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                files.Add(Path.GetFullPath(Path.Combine(root, name)));
                if (files.Count > MaxFiles) return null;
            }
            return files;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static List<string>? WalkFiles(string root)
    {
        var files = new List<string>();
        var folders = new Stack<string>([root]);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        while (folders.Count > 0)
        {
            var folder = folders.Pop();
            foreach (var file in Directory.EnumerateFiles(folder, "*", options))
            {
                files.Add(file);
                if (files.Count > MaxFiles) return null;
            }
            foreach (var sub in Directory.EnumerateDirectories(folder, "*", options))
                if (!SkippedFolders.Contains(Path.GetFileName(sub))) folders.Push(sub);
        }
        return files;
    }
}
