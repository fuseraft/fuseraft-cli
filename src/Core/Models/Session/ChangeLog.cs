using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Session;

/// <summary>
/// On-disk change log. A single JSON file accumulates one <see cref="ChangeEntry"/> per
/// agent turn, recording what was actually done (files written, commands run, commits made)
/// rather than what an agent claimed to do in prose.
/// </summary>
public record ChangeLog
{
    /// <summary>All persisted per-turn change entries in chronological order.</summary>
    public List<ChangeEntry> Entries { get; init; } = [];

    /// <summary>
    /// The session ID that is currently active. Set by <c>ChangeTracker.SetSessionIdAsync</c>
    /// at the start of each session so <c>TestReportValid</c> check 8 can filter to
    /// only the commands recorded in the current session, preventing prior-session
    /// commands from satisfying the cross-reference check.
    /// </summary>
    public string? ActiveSessionId { get; init; }

    /// <summary>True once this session's entries in the pre-v1.65.0 project-wide log were read and brought across.</summary>
    public bool LegacyImported { get; init; }
}

/// <summary>
/// Per-turn record of tool calls that completed during one agent response.
/// </summary>
public record ChangeEntry
{
    /// <summary>Name of the agent that produced the recorded tool activity.</summary>
    public string Agent { get; init; } = string.Empty;
    /// <summary>Zero-based turn index for the agent response that produced this entry.</summary>
    public int TurnIndex { get; init; }
    /// <summary>For a parallel branch's calls, the batch it ran in; null for a turn of the main flow.</summary>
    public string? Batch { get; init; }
    /// <summary>For a parallel branch's calls, its number in the batch, from 1; null for a turn of the main flow.</summary>
    public int? Branch { get; init; }
    /// <summary>UTC timestamp when the entry was recorded.</summary>
    public DateTime Timestamp { get; init; }

    /// <summary>Session that produced this entry. Null for entries written before session-ID stamping was introduced.</summary>
    public string? SessionId { get; init; }

    /// <summary>Files successfully written this turn (paths from write_file calls).</summary>
    public List<string> FilesWritten { get; init; } = [];

    /// <summary>Files successfully deleted this turn.</summary>
    public List<string> FilesDeleted { get; init; } = [];

    /// <summary>Shell commands and scripts executed this turn, with their success status.</summary>
    public List<CommandRecord> CommandsRun { get; init; } = [];

    /// <summary>Commands started in the background this turn: their result is never recorded, so no gate counts them as run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? CommandsStarted { get; init; }

    /// <summary>Git commit messages from successful git_commit calls.</summary>
    public List<string> GitCommits { get; init; } = [];

    /// <summary>Each file change this turn in the order it happened, with the file's content before and after; gates read it to tell whether a passing run still shows the files as they are.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<FileStateRecord>? FileStates { get; init; }
}

/// <summary>The files one dependency glob matched, as a run left them: a digest of each file's path and content, or why there is none.</summary>
public record DependencyStateRecord
{
    public string Glob { get; init; } = "";

    /// <summary>SHA-256 over every matched file's path and content hash; null when their state couldn't be established.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Digest { get; init; }

    /// <summary>Why there is no digest, worded to follow the glob: "can't be read: `x`".</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Problem { get; init; }
}

/// <summary>One file change: the file, when it happened in the session, and its content hash before and after (<see cref="Absent"/> when there was no file, null when unknown).</summary>
public record FileStateRecord
{
    /// <summary>The hash of a file that doesn't exist.</summary>
    public const string Absent = "absent";

    /// <summary>The file or directory changed, as the tool named it or the ledger found it.</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>Its place in the session's order of runs and changes.</summary>
    public long Seq { get; init; }

    /// <summary>The content hash before the change, <see cref="Absent"/> when there was no file, null when unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Before { get; init; }

    /// <summary>The content hash after the change, <see cref="Absent"/> when it was deleted, null when unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? After { get; init; }
}

public record CommandRecord
{
    /// <summary>Exact shell command that was executed.</summary>
    public string Command { get; init; } = string.Empty;

    [JsonPropertyName("succeeded")]
    public bool Succeeded { get; init; }

    /// <summary>The exit code: 0 when it succeeded, null when it never finished with one (denied, timed out) or for older entries.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExitCode { get; init; }

    /// <summary>Its place in the session's order of runs and file changes, taken when it started; null for older entries.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Seq { get; init; }

    /// <summary>What the files each declared dependency glob matched held when it finished; null when none were declared.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DependencyStateRecord>? Inputs { get; init; }

    /// <summary>"script" when <see cref="Command"/> is the body of a script run with shell_run_script; null for a command.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Via { get; init; }

    /// <summary>
    /// Combined stdout/stderr returned by the shell plugin, its first and last 2 048 characters when longer than 4 096.
    /// Null for entries written before output capture was introduced.
    /// Used by the <c>testReport</c> gate to verify test-report results are grounded
    /// in real command output rather than cross-referencing fragile command strings.
    /// </summary>
    public string? Output { get; init; }
}
