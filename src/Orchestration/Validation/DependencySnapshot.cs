using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.FileSystemGlobbing;
using fuseraft.Core.Models.Session;

namespace fuseraft.Orchestration.Validation;

/// <summary>Reads what the files a dependency glob matches hold, whether or not any tool ever opened them: one digest over each file's path and SHA-256.</summary>
// A glob is read from the folder before its first wildcard, so `src/**` walks src/ only; a symlinked folder isn't followed.
// Every file is hashed on every read. A hash remembered by size and timestamp would be cheaper, but a file swapped with both
// kept (`touch -d`, `rsync -t`, `cp -p`) would then record the content it replaced, which a swap back would match.
internal static class DependencySnapshot
{
    /// <summary>The most files one glob's walk may visit before it gives up.</summary>
    public const int MaxVisited = 100_000;

    /// <summary>The largest file hashed; a bigger one leaves the glob without a state.</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024;

    /// <summary>The most bytes one glob's files may hold together; more leaves the glob without a state.</summary>
    public const long MaxTotalBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Why fuseraft can't read <paramref name="glob"/> as written, or null when it can: a glob has only `*` and `**`.</summary>
    public static string? Unsupported(string? glob)
    {
        if (string.IsNullOrWhiteSpace(glob)) return "is empty";
        var text = glob.Replace("{session_id}", "", StringComparison.Ordinal);
        if (text.StartsWith('!')) return "starts with `!`, but a glob can't leave files out";
        return text.IndexOfAny(['?', '[', ']', '{', '}']) is var at and >= 0
            ? $"uses `{text[at]}`, but a glob has only `*` (any name) and `**` (any folders)"
            : null;
    }

    /// <summary>The folder a glob is read from, and the pattern below it; a glob with no wildcard names one file.</summary>
    public static (string Base, string Pattern) Split(string glob, string root)
    {
        glob = glob.Replace('\\', '/');
        if (glob == "~" || glob.StartsWith("~/", StringComparison.Ordinal))
            glob = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + glob[1..];
        var full = Path.GetFullPath(glob, root).Replace('\\', '/');
        var parts = full.Split('/');
        var first = Array.FindIndex(parts, p => p.Contains('*'));
        if (first < 0) first = parts.Length - 1;
        var baseDir = string.Join('/', parts[..first]);
        if (baseDir.Length == 0) baseDir = "/";
        return (Path.GetFullPath(baseDir), string.Join('/', parts[first..]));
    }

    /// <summary>The state of the files <paramref name="glob"/> matches under <paramref name="root"/>, less those <paramref name="excluded"/> names.</summary>
    public static DependencyStateRecord Take(string glob, string root, Func<string, bool> excluded, long maxTotalBytes = MaxTotalBytes)
    {
        if (Unsupported(glob) is { } unsupported)
            return new() { Glob = glob, Problem = unsupported };
        var (baseDir, pattern) = Split(glob, root);
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddInclude(pattern);
        var matched = new List<string>();
        var visited = 0;
        var listed = 0L;
        try
        {
            // fuseraft's and git's own folders are never walked: no verification depends on them.
            var pending = new Stack<string>();
            if (Directory.Exists(baseDir)) pending.Push(baseDir);
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                foreach (var sub in Directory.EnumerateDirectories(dir, "*", options))
                    if (!excluded(sub + Path.DirectorySeparatorChar) && (File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(sub);
                foreach (var path in Directory.EnumerateFiles(dir, "*", options))
                {
                    if (++visited > MaxVisited)
                        return new() { Glob = glob, Problem = $"matches more files than fuseraft checks ({MaxVisited} under {baseDir}): name a narrower folder" };
                    var relative = Path.GetRelativePath(baseDir, path).Replace('\\', '/');
                    if (!matcher.Match(relative).HasMatches || excluded(path)) continue;
                    matched.Add(path);
                    listed += new FileInfo(path).Length;
                    if (listed > maxTotalBytes) return TooMuch(glob, baseDir, maxTotalBytes);
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new() { Glob = glob, Problem = $"can't be listed under {baseDir} ({ex.GetType().Name})" };
        }

        if (matched.Count == 0)
            return new() { Glob = glob, Problem = $"matches no file (under {baseDir}), so nothing shows what the check depends on: fix the glob" };
        matched.Sort(StringComparer.Ordinal);
        // Hashed in parallel; what was read, not what was listed, decides the limits, so a file that grows is caught.
        var hashes = new (string? Hash, long Size)[matched.Count];
        System.Threading.Tasks.Parallel.For(0, matched.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            i => hashes[i] = HashOf(matched[i], MaxFileBytes));
        var total = 0L;
        var text = new StringBuilder();
        for (var i = 0; i < matched.Count; i++)
        {
            var (hash, size) = hashes[i];
            if (hash is null)
                return new() { Glob = glob, Problem = $"can't be read: `{matched[i]}`" };
            if (size > MaxFileBytes)
                return new() { Glob = glob, Problem = $"has a file over {MaxFileBytes / (1024 * 1024)} MB, too large to hash: `{matched[i]}`" };
            if ((total += size) > maxTotalBytes)
                return TooMuch(glob, baseDir, maxTotalBytes);
            text.Append(matched[i]).Append('\0').Append(hash).Append('\n');
        }
        return new() { Glob = glob, Digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))) };
    }

    private static DependencyStateRecord TooMuch(string glob, string baseDir, long maxTotalBytes) =>
        new() { Glob = glob, Problem = $"matches more than {maxTotalBytes / (1024 * 1024)} MB of files under {baseDir}: name a narrower folder" };

    // A file's SHA-256 and the bytes read, reading at most one byte past `limit` (a file that grows while it is read is
    // measured by what was read); a null hash when it can't be read.
    private static (string? Hash, long Size) HashOf(string path, long limit)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            var size = 0L;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                size += read;
                if (size > limit) return ("", size);
                sha.AppendData(buffer, 0, read);
            }
            return (Convert.ToHexStringLower(sha.GetHashAndReset()), size);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return (null, 0); }
    }
}
