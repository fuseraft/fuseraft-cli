using Microsoft.Extensions.FileSystemGlobbing;
using fuseraft.Core.Models.Session;

namespace fuseraft.Orchestration.Validation;

/// <summary>One recorded file change: the file, its place in the session's order of runs and changes, and its content hash before and after (<see cref="FileStateRecord.Absent"/> for no file, null when unknown).</summary>
internal sealed record FileChangeEvent(string Path, long Seq, string? Before, string? After);

/// <summary>The files a verification depends on: the ones its <c>dependsOn</c> globs name, or every file but the team's own records.</summary>
// fuseraft can't see what a command reads, so with no dependsOn any change to the work counts. Artifacts (the brief, the
// test report) and fuseraft's own state are how agents talk, not the work, so writing the report never voids the tests.
internal sealed class VerificationScope
{
    private readonly HashSet<string> _excluded;
    private readonly string[] _excludedDirs;
    private readonly List<(string Base, Matcher Matcher)>? _globs;

    /// <summary>The globs it was built from, for messages; empty when it covers the whole work folder.</summary>
    public IReadOnlyList<string> DependsOn { get; }

    /// <summary>The work folder its relative globs are read against.</summary>
    public string Root { get; }

    private VerificationScope(HashSet<string> excluded, string[] excludedDirs, List<(string, Matcher)>? globs, IReadOnlyList<string> dependsOn, string root) =>
        (_excluded, _excludedDirs, _globs, DependsOn, Root) = (excluded, excludedDirs, globs, dependsOn, root);

    /// <summary>True for a file no verification depends on: a team artifact, the change log, or fuseraft's or git's own folder.</summary>
    public bool IsExcluded(string fullPath) =>
        _excluded.Contains(fullPath) || _excludedDirs.Any(d => fullPath.StartsWith(d, StringComparison.Ordinal))
        || (fullPath.Replace('\\', '/') + "/").Contains("/.git/", StringComparison.Ordinal);

    /// <summary>What the files <paramref name="glob"/> matches hold now, every file hashed.</summary>
    public DependencyStateRecord Snapshot(string glob) => DependencySnapshot.Take(glob, Root, IsExcluded);

    /// <summary>The files no verification depends on, as a run and a gate must both name them: every artifact, the brief, the test report, and the change log with the state files kept beside it.</summary>
    public static IReadOnlyList<string> ExcludedFiles(fuseraft.Core.Models.Config.ValidationConfig? validation, Func<string, string> expand)
    {
        if (validation is null) return [];
        var log = validation.ChangeLogPath is { Length: > 0 } l ? expand(l) : null;
        var beside = log is null ? [] : StateFilesBesideTheLog.Select(f => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(log))!, f));
        return [.. validation.ArtifactPaths.Append(validation.BriefPath).Append(validation.TestReportPath)
            .OfType<string>().Where(p => p.Length > 0).Select(expand).Append(log).OfType<string>().Concat(beside).Distinct(StringComparer.Ordinal)];
    }

    // The tracker keeps these next to the change log; they change on every turn.
    private static readonly string[] StateFilesBesideTheLog = ["evidence.json", "execution-state.json", "investigation-log.json", "intents.json"];

    /// <summary>Every dependency glob declared for session <paramref name="sessionId"/>: the checks' dependsOn, and the brief's depends_on inside the work folder; null when there are none.</summary>
    public static VerificationScope? Declared(IEnumerable<fuseraft.Core.Models.Config.ContractConfig>? contracts,
        fuseraft.Core.Models.Config.ValidationConfig? validation, string? sessionId)
    {
        string Expand(string p) => sessionId is null ? p : fuseraft.Core.FuseraftPaths.ExpandSessionId(p, sessionId);
        var root = validation?.WorkRoot ?? Directory.GetCurrentDirectory();
        var team = (contracts ?? []).SelectMany(c => c.Requires).SelectMany(p => p.DependsOn ?? []).Select(Expand);
        var inRoot = For(null, [], root);
        var brief = validation?.BriefPath is { } b
            ? RequireAcceptanceCriteriaPassedValidator.DeclaredDependsOn(Expand(b)).Where(g => !inRoot.IsOutsideRoot(g))
            : [];
        var globs = team.Concat(brief).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.Ordinal).ToList();
        return globs.Count == 0 ? null : For(globs, ExcludedFiles(validation, Expand), root);
    }

    /// <summary>True when <paramref name="glob"/> reads from outside the work folder.</summary>
    public bool IsOutsideRoot(string glob)
    {
        var baseDir = DependencySnapshot.Split(glob, Root).Base.TrimEnd(Path.DirectorySeparatorChar);
        return baseDir != Root.TrimEnd(Path.DirectorySeparatorChar) && !baseDir.StartsWith(Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>A scope of <paramref name="dependsOn"/> (relative to <paramref name="root"/> unless rooted), or every file, less <paramref name="excludedFiles"/> and fuseraft's state folder.</summary>
    public static VerificationScope For(IEnumerable<string>? dependsOn, IEnumerable<string?> excludedFiles, string root)
    {
        root = Path.GetFullPath(root);
        var excluded = excludedFiles.OfType<string>().Where(p => p.Length > 0).Select(p => Path.GetFullPath(p, root)).ToHashSet(StringComparer.Ordinal);
        var dirs = new[] { Path.Combine(root, ".fuseraft") + Path.DirectorySeparatorChar };
        var globs = dependsOn?.Where(g => !string.IsNullOrWhiteSpace(g)).ToList();
        if (globs is not { Count: > 0 }) return new(excluded, dirs, null, [], root);
        var matchers = globs.Select(g =>
        {
            var baseDir = Path.IsPathRooted(g) ? Path.GetPathRoot(g)! : Path.GetFullPath(root);
            var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
            matcher.AddInclude(Path.IsPathRooted(g) ? Path.GetRelativePath(baseDir, g) : g);
            return (baseDir, matcher);
        }).ToList();
        return new(excluded, dirs, matchers, globs, root);
    }

    /// <summary>Whether a change to <paramref name="fullPath"/> can change what the verification saw.</summary>
    public bool Covers(string fullPath)
    {
        if (IsExcluded(fullPath)) return false;
        if (_globs is null) return true;
        foreach (var (baseDir, matcher) in _globs)
        {
            var relative = Path.GetRelativePath(baseDir, fullPath);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) continue;
            if (matcher.Match(relative.Replace('\\', '/')).HasMatches) return true;
        }
        return false;
    }
}

/// <summary>Which files changed after a run, by the recorded order of runs and file changes: a file counts when it no longer holds what it held when the run started.</summary>
internal sealed class EvidenceFreshness
{
    private readonly Dictionary<string, List<FileChangeEvent>> _byFile = new(StringComparer.Ordinal);
    private readonly string _root;

    public EvidenceFreshness(IEnumerable<FileChangeEvent> events, string root)
    {
        _root = Path.GetFullPath(root);
        foreach (var e in events.Where(e => !string.IsNullOrWhiteSpace(e.Path)))
        {
            var full = Path.GetFullPath(e.Path, _root);
            if (!_byFile.TryGetValue(full, out var list)) _byFile[full] = list = [];
            list.Add(e);
        }
        foreach (var list in _byFile.Values) list.Sort((a, b) => a.Seq.CompareTo(b.Seq));
    }

    /// <summary>The files in <paramref name="scope"/> that changed after a run that started at <paramref name="runSeq"/> and don't hold what they held then, as the run would name them.</summary>
    // A file put back as it was is the state the run saw. A change whose before or after is unknown counts as a change.
    public IReadOnlyList<string> ChangedSince(long runSeq, VerificationScope scope)
    {
        var changed = new List<string>();
        foreach (var (full, events) in _byFile)
        {
            var later = events.FindIndex(e => e.Seq > runSeq);
            if (later < 0 || !scope.Covers(full)) continue;
            var atRun = later > 0 ? events[later - 1].After : events[later].Before;
            var now = events[^1].After;
            if (atRun is null || now is null || atRun != now)
                changed.Add(full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? Path.GetRelativePath(_root, full) : full);
        }
        changed.Sort(StringComparer.Ordinal);
        return changed;
    }

    /// <summary>This session's file changes in a change log.</summary>
    public static IEnumerable<FileChangeEvent> FromChangeLog(ChangeLog log) =>
        log.Entries
            .Where(e => log.ActiveSessionId is null || string.Equals(e.SessionId, log.ActiveSessionId, StringComparison.Ordinal))
            .SelectMany(e => e.FileStates ?? [])
            .Select(f => new FileChangeEvent(f.Path, f.Seq, f.Before, f.After));

    /// <summary>The message part naming what changed after a run: "`a.py` and 2 more changed after it ran".</summary>
    public static string Describe(IReadOnlyList<string> changed) =>
        (changed.Count <= 3 ? string.Join(", ", changed.Select(c => $"`{c}`")) : string.Join(", ", changed.Take(3).Select(c => $"`{c}`")) + $" and {changed.Count - 3} more")
        + " changed after it ran";
}
