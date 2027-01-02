using fuseraft.Core.Models.Session;

namespace fuseraft.Orchestration.Validation;

/// <summary>One command this session ran, as saved: its text, exit code (null when it never finished with one), output excerpt, whether it was only started in the background, and its place in the session's order (null for older records).</summary>
internal sealed record CommandExecution(string Command, int? ExitCode, string? Output, bool Started, long? Seq = null,
    IReadOnlyList<DependencyStateRecord>? Inputs = null);

/// <summary>What the gates that read runs (commandSucceeded, testReport, acceptanceCriteriaPassed) know about each command, keyed by <see cref="CommandIdentity"/>.</summary>
// A command's last run decides: one that passed and then failed after more changes isn't passing now.
internal sealed class CommandEvidence
{
    /// <summary>Commands whose last run exited 0 with a status that shows a failure.</summary>
    public readonly HashSet<string> Passed = new(StringComparer.Ordinal);
    /// <summary>Commands whose last run exited 0 with a status that can't show a failure, and why.</summary>
    public readonly Dictionary<string, ShellVerdict> NotEvidence = new(StringComparer.Ordinal);
    /// <summary>Commands that ran at all.</summary>
    public readonly HashSet<string> Ran = new(StringComparer.Ordinal);
    /// <summary>Commands only started in the background.</summary>
    public readonly HashSet<string> Started = new(StringComparer.Ordinal);
    /// <summary>Lines of scripts and multi-line commands that ran, which have no exit status of their own.</summary>
    public readonly HashSet<string> Lines = new(StringComparer.Ordinal);
    /// <summary>Every finished or unfinished run, in the order saved.</summary>
    public readonly List<CommandExecution> Runs = [];

    private readonly Dictionary<string, CommandExecution> _last = new(StringComparer.Ordinal);

    private readonly EvidenceFreshness? _freshness;

    public CommandEvidence(IEnumerable<CommandExecution> executions, EvidenceFreshness? freshness = null)
    {
        _freshness = freshness;
        foreach (var e in executions)
        {
            var key = CommandIdentity.Key(e.Command);
            if (e.Started) { Started.Add(key); continue; }
            Runs.Add(e);
            Ran.Add(key);
            // Branches save their runs when they finish, so the saved order isn't always the order they ran in.
            if (!_last.TryGetValue(key, out var prior) || e.Seq is null || prior.Seq is null || e.Seq >= prior.Seq) _last[key] = e;
            if (e.Command.Contains('\n'))
                foreach (var line in e.Command.Split('\n')) Lines.Add(CommandIdentity.Key(line));
        }
        foreach (var (key, last) in _last)
        {
            if (last.ExitCode != 0) continue;
            // The status is read from the command as it ran: normalizing would join a script's lines.
            var verdict = ShellExitStatus.Classify(last.Command);
            if (verdict.Kind == ShellVerdictKind.Safe) Passed.Add(key);
            else NotEvidence[key] = verdict;
        }
    }

    /// <summary>The last run of <paramref name="key"/>, or null when it never ran.</summary>
    public CommandExecution? Last(string key) => _last.GetValueOrDefault(key);

    /// <summary>Whether an earlier run of <paramref name="key"/> passed though its last one didn't.</summary>
    public bool PassedBefore(string key) =>
        !Passed.Contains(key) && Runs.Any(r => r.ExitCode == 0 && CommandIdentity.Key(r.Command) == key);

    /// <summary>Why the last run of <paramref name="key"/> no longer shows the files <paramref name="scope"/> covers, worded to follow "passed, but"; null while it does.</summary>
    // With dependsOn, the run's record of what each glob's files held is compared with what they hold now, so a file no
    // tool opened still counts. A glob the run didn't record, or whose state couldn't be read then or now, isn't fresh.
    public string? FreshnessProblem(string key, VerificationScope scope)
    {
        if (Last(key) is not { } last) return null;
        var changed = _freshness?.ChangedSince(last.Seq ?? 0, scope) ?? [];
        if (scope.DependsOn.Count == 0)
            return changed.Count > 0 ? $"{EvidenceFreshness.Describe(changed)}, so it no longer shows the files as they are" : null;
        foreach (var glob in scope.DependsOn)
        {
            var then = last.Inputs?.FirstOrDefault(i => i.Glob == glob);
            if (then is null)
                return $"its run didn't record what `{glob}` held (it ran before fuseraft knew the check depends on it), so it may not show the files as they are";
            if (then.Digest is null)
                return then.Problem?.StartsWith("changed while it ran", StringComparison.Ordinal) == true
                    ? $"a file matching `{glob}` {then.Problem}, so the pass may not show it"
                    : $"`{glob}` couldn't be checked when it ran ({then.Problem}), so fuseraft can't tell what it saw";
            var now = scope.Snapshot(glob);
            if (now.Digest is null)
                return $"`{glob}` can't be checked now ({now.Problem}), so fuseraft can't tell whether it still passes";
            if (now.Digest != then.Digest)
                return (changed.Count > 0 ? EvidenceFreshness.Describe(changed) : $"a file matching `{glob}` changed after it ran") +
                       ", so it no longer shows the files as they are";
        }
        return null;
    }

    /// <summary>The files in <paramref name="scope"/> that changed after the last run of <paramref name="key"/> began and no longer hold what they held then; empty when none did or nothing recorded the order.</summary>
    public IReadOnlyList<string> ChangedSince(string key, VerificationScope scope) =>
        _freshness is null || Last(key) is not { } last ? [] : _freshness.ChangedSince(last.Seq ?? 0, scope);

    /// <summary>A command that ran and differs from <paramref name="key"/> only in case, or holds it as a part: what a looser match used to accept.</summary>
    public string? NearMiss(string key) =>
        Runs.Select(r => CommandIdentity.Key(r.Command)).FirstOrDefault(k =>
            k != key && k.Contains(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why a run that exited 0 isn't evidence, after its quoted text.</summary>
    public static string Why(ShellVerdict verdict) => verdict.Kind == ShellVerdictKind.Unsafe
        ? $"exits 0 even when it fails: {verdict.Reason}"
        : $"can't be checked: {verdict.Reason}, so its exit 0 doesn't show the work passed";

    /// <summary>Why the last run of a command didn't pass, after its quoted text, or null when it did or never ran.</summary>
    public string? LastRunProblem(string key) =>
        Last(key) is not { } last || Passed.Contains(key) ? null
        : NotEvidence.TryGetValue(key, out var verdict) ? Why(verdict)
        : last.ExitCode is { } code
            ? PassedBefore(key) ? $"passed earlier, but its last run didn't exit 0 (it exited {code})" : $"ran but didn't exit 0 (it exited {code})"
        : PassedBefore(key) ? "passed earlier, but its last run didn't exit 0 (it never finished: denied or timed out)" : "ran but didn't exit 0 (it never finished: denied or timed out)";

    /// <summary>Session <paramref name="sessionId"/>'s runs in a change log, in the order saved. The caller names its own session: the file's last-stamped one may be another run's.</summary>
    public static IEnumerable<CommandExecution> FromChangeLog(ChangeLog log, string? sessionId) =>
        log.Entries
            .Where(e => OfSession(log, e, sessionId))
            .SelectMany(e => e.CommandsRun
                .Where(c => !string.IsNullOrWhiteSpace(c.Command))
                .Select(c => new CommandExecution(c.Command, c.ExitCode ?? (c.Succeeded ? 0 : null), c.Output, Started: false, c.Seq, c.Inputs))
                .Concat((e.CommandsStarted ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => new CommandExecution(c, null, null, Started: true))));

    /// <summary>True for an entry of <paramref name="sessionId"/>; with no session named, of the session the file was last stamped with (tests and old callers).</summary>
    internal static bool OfSession(ChangeLog log, ChangeEntry entry, string? sessionId) =>
        (sessionId ?? log.ActiveSessionId) is not { Length: > 0 } sid || string.Equals(entry.SessionId, sid, StringComparison.Ordinal);
}
