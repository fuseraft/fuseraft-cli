using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using fuseraft.Core;
using fuseraft.Core.Models;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Storage;

namespace fuseraft.Orchestration.Tracking;


/// <summary>
/// Automatically records every tool call made by any agent into a structured JSON log
/// on disk (<c>.fuseraft/state/changes.json</c> by default).
///
/// <para>
/// Call <see cref="WrapAgent"/> on each agent after construction to attach the capturing
/// middleware. Each invocation is captured after the plugin function returns — including the
/// arguments and whether it succeeded — so the log reflects what actually happened, not
/// what an agent claimed in prose.
/// </para>
///
/// <para>
/// Call <see cref="FlushTurnAsync"/> after each agent text response to drain the in-memory
/// queue and append a <see cref="ChangeEntry"/> to the log file.  Turns where no tracked
/// calls occurred produce no entry.
/// </para>
///
/// <para>Tracked functions: <c>write_file</c>, <c>patch_file</c>, <c>copy_file</c>,
/// <c>move_file</c>, <c>delete_file</c>, <c>delete_directory</c>, <c>shell_run</c>,
/// <c>shell_run_script</c>, <c>git_commit</c>.</para>
/// </summary>
public sealed class ChangeTracker
{
    private readonly string _logTemplate;
    private JsonFileStore<ChangeLog>? _store;
    private readonly EventEmitter? _eventEmitter;
    private readonly EvidenceStore? _evidenceStore;
    private readonly IntentLog? _intentLog;
    private readonly ILogger<ChangeTracker>? _logger;
    private readonly StateProjector? _stateProjector;
    private readonly Pending<InvocationRecord> _pending = new();
    private readonly FileLedger? _ledger;

    /// <summary>The ledger whose tool changes this tracker records: its build's own.</summary>
    internal FileLedger? Ledger => _ledger;
    private string? _sessionId;

    // Files a tool changed without naming them, e.g. one a shell command rewrote; see FileLedger.NoteToolChanges.
    internal const string ToolChangedFile = "tool_changed_file";

    // The session's order of runs and file changes, shared by branches that run at once; see FileStateRecord.
    private long _seq;

    /// <summary>The folder relative paths name files in, as the file tools read them: the sandbox root when there is one.</summary>
    public string? WorkRoot { get; init; }

    private long NextSeq() => Interlocked.Increment(ref _seq);

    // Where one tool call sits in the order: changes found before it take Before; a run takes Run when it starts; what it
    // changed takes Run, unless another mutating call or a background job ran alongside it (Ambiguous), when its changes
    // can't be told apart from theirs and take End, after it.
    private sealed class CallPlace(long before, long? run, BranchKey? branch)
    {
        public long Before { get; } = before;
        public long? Run { get; } = run;
        public BranchKey? Branch { get; } = branch;
        public long End { get; set; }
        public bool Ambiguous { get; set; }
    }

    private readonly ConcurrentDictionary<string, CallPlace> _calls = new(StringComparer.Ordinal);
    private readonly HashSet<CallPlace> _active = [];
    private bool _backgroundLaunched;

    private void Enter(CallPlace place)
    {
        lock (_active)
        {
            if (_active.Count > 0) place.Ambiguous = true;
            foreach (var other in _active) other.Ambiguous = true;
            _active.Add(place);
        }
    }

    private void Leave(CallPlace place) { lock (_active) _active.Remove(place); }

    // A background job may change files any time after it starts, so no later run can claim a change as its own.
    private void BackgroundLaunched()
    {
        lock (_active)
        {
            _backgroundLaunched = true;
            foreach (var other in _active) other.Ambiguous = true;
        }
    }

    /// <summary>The dependency globs the team's checks and the brief declare, and how they're read, for the session named; null when none are declared. Asked at each shell run.</summary>
    internal Func<string?, fuseraft.Orchestration.Validation.VerificationScope?>? DeclaredDependencies { get; init; }

    private string Resolve(string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(path, WorkRoot ?? Directory.GetCurrentDirectory());

    // A file's content hash now: Absent when there's no file, null for a directory or one too big or unreadable to hash.
    private string? StateOf(string path)
    {
        try
        {
            var full = Resolve(path);
            if (Directory.Exists(full)) return null;
            var info = new FileInfo(full);
            if (!info.Exists) return FileStateRecord.Absent;
            if (info.Length > 32L * 1024 * 1024) return null;
            using var stream = File.OpenRead(full);
            return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
        }
        catch { return null; }
    }

    // A written file's hash; unknown, not Absent, when it's gone by the time it's hashed, so a write never reads as a removal.
    private string? WrittenStateOf(string path) => StateOf(path) is var state && state == FileStateRecord.Absent ? null : state;

    // The files a file tool changes, and whether each is removed: what its record's states describe.
    private static IEnumerable<(string Path, bool Removed)> TargetsOf(string name, IReadOnlyDictionary<string, object?> args)
    {
        string? Arg(string key) => OrchestratorHelpers.GetArg(args, key);
        if (FunctionNameMatches(name, "write_file") || FunctionNameMatches(name, "patch_file") || FunctionNameMatches(name, "edit_notebook"))
            return Arg("path") is { } p ? [(p, false)] : [];
        if (FunctionNameMatches(name, "copy_file"))
            return Arg("destination") is { } d ? [(d, false)] : [];
        if (FunctionNameMatches(name, "move_file"))
            return new[] { (Arg("source"), true), (Arg("destination"), false) }.Where(t => t.Item1 is not null).Select(t => (t.Item1!, t.Item2));
        if (FunctionNameMatches(name, "delete_file") || FunctionNameMatches(name, "delete_directory"))
            return Arg("path") is { } x ? [(x, true)] : [];
        return [];
    }
    internal const string ToolDeletedFile = "tool_deleted_file";

    // A file found changed between tool calls (an editor, a background job, another branch): it counts for freshness, never
    // as a file the agent wrote.
    internal const string ChangedOutside = "changed_outside";

    /// <summary>The graph node type for a file found changed between tool calls; not a FileWrite, so no gate counts it as written.</summary>
    public const string ChangedOutsideNode = "FileChangedOutside";

    // Current turn index — set by BeginTurn before each agent.RunAsync call so that
    // CapturingMiddleware can stamp intents with the correct turn index even before
    // FlushTurnAsync is called. volatile: written from the orchestration thread and
    // read from middleware callbacks that may run on a different thread-pool thread.
    private volatile int _currentTurnIndex = -1;
    private volatile string _currentAgentName = string.Empty;

    private static readonly string[] TrackedSubstrings =
        ["write_file", "patch_file", "edit_notebook", "delete_file", "delete_directory",
         "copy_file", "move_file",
         "shell_run", "shell_run_script", "shell_run_background",
         "git_commit"];

    // Separate tracking for read-only symbol searches — results go to the evidence
    // graph as SymbolDefinition nodes but do NOT produce ChangeEntry records.
    private static readonly string[] SymbolTrackedSubstrings = ["search_symbol"];
    private readonly Pending<SymbolSearchRecord> _symbolPending = new();

    // Separate tracking for call-site searches — results go to the evidence graph as
    // SymbolReference nodes. Kept distinct from SymbolTrackedSubstrings so the two flows
    // emit different node types without a discriminator field.
    private static readonly string[] CallerTrackedSubstrings = ["search_callers"];
    private readonly Pending<CallerSearchRecord> _callerPending = new();

    // The branch whose calls this async flow makes, set by BeginBranch inside the branch's task; null on the main flow.
    private static readonly AsyncLocal<(BranchKey Key, int Turn)?> CurrentBranch = new();

    // Calls waiting for their unit's flush; each unit takes only its own, so one branch finishing can't write another's.
    private sealed class Pending<T>
    {
        private readonly List<(BranchKey? Branch, T Item)> _items = [];
        public void Add(BranchKey? branch, T item) { lock (_items) _items.Add((branch, item)); }
        public List<T> Take(BranchKey? branch)
        {
            lock (_items)
            {
                var taken = _items.Where(i => Equals(i.Branch, branch)).Select(i => i.Item).ToList();
                _items.RemoveAll(i => Equals(i.Branch, branch));
                return taken;
            }
        }
    }

    // AIFunctionFactory strips underscores and uses PascalCase (e.g. WriteFileAsync → WriteFile,
    // RunAsync → Run). Normalize both sides by removing underscores before comparing.
    // How a shell tool ran its command: "" for a command (shell_run, a check step, an ACP agent's terminal), "script" for
    // shell_run_script, "background" for shell_run_background; null for any other tool.
    private static string? ShellVia(string name) =>
        FunctionNameMatches(name, "shell_run_background") ? "background"
        : FunctionNameMatches(name, "shell_run_script") ? "script"
        : FunctionNameMatches(name, "shell_run") ? ""
        : null;

    // A script is identified by its body, as it ran: the file it ran from is a temporary one.
    private static string CommandOf(InvocationRecord r) =>
        OrchestratorHelpers.GetArg(r.Args, "command") ?? OrchestratorHelpers.GetArg(r.Args, "script") ?? "(script)";

    // 0 when it succeeded, the code a failure reports ("[EXIT 2]"), or null when it never finished with one (denied,
    // timed out, couldn't start).
    private static int? ExitCodeOf(InvocationRecord r)
    {
        if (r.Succeeded) return 0;
        if (r.Output is { } o && o.StartsWith("[EXIT ", StringComparison.Ordinal) && o.IndexOf(']') is var bracket and > 6
            && int.TryParse(o[6..bracket], out var code))
            return code;
        return null;
    }

    private static bool FunctionNameMatches(string name, string pattern) =>
        name.Replace("_", "").Contains(
            pattern.Replace("_", ""),
            StringComparison.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public ChangeTracker(string logPath, EventEmitter? eventEmitter = null, EvidenceStore? evidenceStore = null, IntentLog? intentLog = null, ILogger<ChangeTracker>? logger = null, StateProjector? stateProjector = null, FileLedger? ledger = null)
    {
        _logTemplate    = logPath;
        if (!SessionPath.NamesSession(logPath))
            _store = new JsonFileStore<ChangeLog>(logPath, JsonOpts, logger, nameof(ChangeTracker));
        _ledger         = ledger;
        if (ledger is not null)
        {
            ledger.CollectToolChanges = true;
            ledger.ToolChangeScope = () => CurrentBranch.Value?.Key;
        }
        _eventEmitter   = eventEmitter;
        _evidenceStore  = evidenceStore;
        _intentLog      = intentLog;
        _logger         = logger;
        _stateProjector = stateProjector;
    }

    /// <summary>
    /// Marks <paramref name="sessionId"/> as the active session and persists it to
    /// <c>ActiveSessionId</c> in the log file so <c>TestReportValid</c> check 8 can
    /// filter to only commands recorded in this session. Call once after the checkpoint
    /// is established, before the orchestration loop begins.
    /// </summary>
    public async Task SetSessionIdAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var changed = !string.Equals(_sessionId, sessionId, StringComparison.Ordinal);
        _sessionId = sessionId;

        // A session's records are its own file: a serve task or eval case that moves to another session moves to its file,
        // and nothing recorded in memory for the last session carries over.
        if (SessionPath.NamesSession(_logTemplate) && (changed || _store is null))
            _store = new JsonFileStore<ChangeLog>(SessionPath.Require(_logTemplate, sessionId, nameof(ChangeTracker)), JsonOpts, _logger, nameof(ChangeTracker));
        if (changed)
        {
            _calls.Clear();
            lock (_active) { _active.Clear(); _backgroundLaunched = false; }
            Interlocked.Exchange(ref _seq, 0);
        }

        // Stamp the flat change log, evidence graph, and intent log.
        if (_evidenceStore is not null)
            await _evidenceStore.SetSessionIdAsync(sessionId, cancellationToken);
        _intentLog?.SetSessionId(sessionId);
        _stateProjector?.SetSessionId(sessionId);

        var legacy = LegacyLogPath is { } template ? SessionPath.Resolve(template, sessionId) : null;
        await Store.WithLockAsync(log =>
        {
            // A session begun before v1.65.0 kept its records in the project-wide log: a resume brings its own across,
            // once the old log could be read. An unreadable one is tried again on the next resume.
            if (!log.LegacyImported && legacy is not null && !string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(Store.Path), StringComparison.Ordinal)
                && LegacyEntries(legacy, sessionId) is { } old)
            {
                var late = log.Entries.Count > 0;
                var known = log.Entries.Select(EntryKey).ToHashSet(StringComparer.Ordinal);
                var arriving = old.Where(e => !known.Contains(EntryKey(e))).Select(e => late ? BeforeEverything(e) : e);
                log = log with { Entries = [.. arriving, .. log.Entries], LegacyImported = true };
            }

            // A resumed session goes on from the last place it saved, so what it does next orders after all of that.
            var saved = log.Entries.Where(e => string.Equals(e.SessionId, sessionId, StringComparison.Ordinal))
                .SelectMany(e => e.CommandsRun.Select(c => c.Seq ?? 0).Concat((e.FileStates ?? []).Select(f => f.Seq)))
                .DefaultIfEmpty(0).Max();
            InterlockedMax(ref _seq, saved);
            return Task.FromResult((log with { ActiveSessionId = sessionId }, true));
        }, cancellationToken);
    }

    /// <summary>Where releases before v1.65.0 kept every session's change log; a session's own entries are copied from it once.</summary>
    public string? LegacyLogPath { get; init; }

    /// <summary>The session this tracker records for; null until one is bound.</summary>
    public string? SessionId => _sessionId;

    /// <summary>The file this session's change log is in; null until a session is bound when the path names one.</summary>
    public string? LogPath => _store?.Path;

    private JsonFileStore<ChangeLog> Store =>
        _store ?? throw new InvalidOperationException($"ChangeTracker: '{_logTemplate}' names a session, and none is bound yet.");

    // Entries brought across after the resumed run recorded its own predate all of them; their sequence numbers came
    // from the old process and would interleave with the new ones, so a gate could take an old test for a new one.
    internal const long LateImportShift = 1L << 40;

    private static ChangeEntry BeforeEverything(ChangeEntry e) => e with
    {
        CommandsRun = [.. e.CommandsRun.Select(c => c with { Seq = c.Seq - LateImportShift })],
        FileStates  = e.FileStates?.Select(f => f with { Seq = f.Seq - LateImportShift }).ToList(),
    };

    private static string EntryKey(ChangeEntry e) => $"{e.SessionId}|{e.Agent}|{e.TurnIndex}|{e.Timestamp:O}";

    // Null when the old log is there but can't be read.
    private List<ChangeEntry>? LegacyEntries(string legacyPath, string sessionId)
    {
        try
        {
            if (!File.Exists(legacyPath)) return [];
            var old = JsonSerializer.Deserialize<ChangeLog>(File.ReadAllText(legacyPath), JsonOpts);
            return [.. (old?.Entries ?? []).Where(e => string.Equals(e.SessionId, sessionId, StringComparison.Ordinal))];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "ChangeTracker: couldn't read the pre-v1.65.0 change log '{Path}' for session {SessionId}; its entries come across on a later resume.", legacyPath, sessionId);
            return null;
        }
    }

    private static void InterlockedMax(ref long target, long value)
    {
        for (var seen = Interlocked.Read(ref target); value > seen; seen = Interlocked.Read(ref target))
            if (Interlocked.CompareExchange(ref target, value, seen) == seen) return;
    }

    /// <summary>
    /// Notifies the tracker that a new agent turn is starting. Call immediately before
    /// <c>agent.RunAsync</c> so that intent log entries written during the turn carry
    /// the correct turn index and agent name.
    /// </summary>
    public void BeginTurn(string agentName, int turnIndex)
    {
        _currentAgentName  = agentName;
        _currentTurnIndex  = turnIndex;
    }

    /// <summary>
    /// Marks the calling async flow as branch <paramref name="number"/> of batch <paramref name="batch"/>, run at
    /// <paramref name="turnIndex"/>: call it inside the branch's own task, before its agent runs. Its calls are then
    /// recorded under it and flushed only by <see cref="FlushBranchAsync"/>.
    /// </summary>
    public void BeginBranch(string agentName, int turnIndex, string batch, int number) =>
        CurrentBranch.Value = (new BranchKey(batch, number), turnIndex);

    /// <summary>
    /// Wraps <paramref name="agent"/> with the capturing function middleware so every
    /// tool call is recorded. Returns the middleware-wrapped agent.
    /// </summary>
    public AIAgent WrapAgent(AIAgent agent, string agentName) =>
        agent.AsBuilder()
             .Use((a, ctx, next, ct) => CapturingMiddleware(a, ctx, next, ct, agentName))
             .Build();

    /// <summary>
    /// Records files an outside agent changed with its own tools, found by comparing the workspace before and after its turn;
    /// they count as written or deleted in the current turn, like files a shell command changed.
    /// </summary>
    public void RecordFileChanges(string agentName, IEnumerable<FileChange> changes)
    {
        foreach (var change in changes)
            _pending.Add(CurrentBranch.Value?.Key, ChangedWithoutNaming(change, agentName, CurrentBranch.Value?.Turn ?? _currentTurnIndex,
                CurrentBranch.Value?.Key, NextSeq()));
    }

    // Flush

    /// <summary>
    /// Drains the pending invocation queue, builds a <see cref="ChangeEntry"/> for the
    /// completed agent turn, and appends it to the log file on disk.
    /// No-ops when no tracked calls were recorded this turn.
    /// </summary>
    public Task FlushTurnAsync(
        string agentName,
        int turnIndex,
        CancellationToken cancellationToken = default) =>
        FlushAsync(agentName, turnIndex, null, cancellationToken);

    /// <summary>Records a finished branch's calls, and only its own, as <see cref="FlushTurnAsync"/> records a turn's.</summary>
    public Task FlushBranchAsync(
        string agentName,
        int turnIndex,
        string batch,
        int number,
        CancellationToken cancellationToken = default) =>
        FlushAsync(agentName, turnIndex, new BranchKey(batch, number), cancellationToken);

    private async Task FlushAsync(
        string agentName,
        int turnIndex,
        BranchKey? branch,
        CancellationToken cancellationToken)
    {
        var records = _pending.Take(branch);
        foreach (var change in _ledger?.TakeToolChanges(branch) ?? [])
            records.Add(ChangedWithoutNaming(change, agentName, turnIndex, branch, SeqFor(change, branch)));
        foreach (var (id, place) in _calls)
            if (Equals(place.Branch, branch) && place.End > 0) _calls.TryRemove(id, out _);

        // Symbol and caller nodes are read-only and flush independently of change records
        // so recon turns (which only call search_symbol / search_callers) still populate
        // the evidence graph.
        if (_evidenceStore is not null)
        {
            var symRecords = _symbolPending.Take(branch);
            if (symRecords.Count > 0)
                await EmitSymbolEvidenceNodesAsync(agentName, turnIndex, symRecords, branch, cancellationToken);

            var callerRecords = _callerPending.Take(branch);
            if (callerRecords.Count > 0)
                await EmitCallerEvidenceNodesAsync(agentName, turnIndex, callerRecords, branch, cancellationToken);
        }

        try
        {
            if (records.Count == 0) return;

            // Group by each record's own captured (Agent, TurnIndex) rather than trusting
            // the flush call's parameters for the whole batch. A record can still be
            // sitting in the queue from an earlier turn whose flush was skipped (e.g. an
            // exception mid-flush) — draining it here must not relabel it under whichever
            // turn happens to call FlushTurnAsync next. In the common case there is exactly
            // one group and it matches (agentName, turnIndex).
            var groups = records
                .GroupBy(r => (r.Agent, r.TurnIndex))
                .OrderBy(g => g.Key.TurnIndex);

            foreach (var group in groups)
            {
                var groupAgent   = string.IsNullOrEmpty(group.Key.Agent) ? agentName : group.Key.Agent;
                var groupTurn    = group.Key.TurnIndex >= 0 ? group.Key.TurnIndex : turnIndex;
                var groupRecords = group.ToList();

                var entry = BuildChangeEntry(groupAgent, groupTurn, groupRecords) with { Batch = branch?.Batch, Branch = branch?.Number };

                if (!entry.FilesWritten.Any() && !entry.FilesDeleted.Any() &&
                    !entry.CommandsRun.Any()  && !entry.GitCommits.Any() && entry.CommandsStarted is null)
                    continue;

                // Emit typed evidence nodes for the evidence graph (alongside flat changes.json).
                if (_evidenceStore is not null)
                    await EmitEvidenceNodesAsync(groupAgent, groupTurn, groupRecords, branch, cancellationToken);

                // Emit artifact_deleted for every file removed this turn.
                if (_eventEmitter is not null)
                {
                    foreach (var deleted in entry.FilesDeleted)
                        _ = _eventEmitter.EmitAsync(EventTypes.ArtifactDeleted, agent: groupAgent, turn: groupTurn,
                            payload: new { path = deleted });
                }

                await AppendEntryAsync(entry, cancellationToken);
            }
        }
        finally
        {
            if (_stateProjector is not null)
            {
                try   { await _stateProjector.ProjectAsync(records, agentName, turnIndex, cancellationToken); }
                catch (Exception ex) { _logger?.LogWarning(ex, "StateProjector.ProjectAsync failed (turn {Turn}).", turnIndex); }
            }
        }
    }

    // A file a tool changed without naming it: what it held before is unknown, so it never counts as put back.
    private InvocationRecord ChangedWithoutNaming(FileChange change, string agent, int turn, BranchKey? branch, long seq) =>
        new(change.Outside ? ChangedOutside : change.Deleted ? ToolDeletedFile : ToolChangedFile, new Dictionary<string, object?> { ["path"] = change.Path },
            Succeeded: true, Agent: agent, TurnIndex: turn, Branch: branch, Seq: seq,
            States: [change.Hashed
                ? new FileStateRecord { Path = change.Path, Seq = seq, Before = change.Before, After = change.After }
                : new FileStateRecord { Path = change.Path, Seq = seq, After = change.Deleted ? FileStateRecord.Absent : WrittenStateOf(change.Path) }]);

    // The ledger notes a call's changes after the call returns, tied to its id: they take the place the call reserved.
    // One with no known call orders after everything recorded so far.
    // A provider's call ids needn't be unique beyond one reply, so a call is known by its branch and its id.
    private static string CallKey(BranchKey? branch, string callId) => branch is null ? callId : $"{branch.Batch}#{branch.Number}/{callId}";

    private long SeqFor(FileChange change, BranchKey? branch) =>
        change.CallId is { } id && _calls.TryGetValue(CallKey(branch, id), out var place)
            ? change.Outside ? place.Before
              : place.Run is { } run && !place.Ambiguous ? run
              : place.End > 0 ? place.End : NextSeq()
            : NextSeq();

    // Builds the flat ChangeEntry for one (agent, turn) group of invocation records.
    private static ChangeEntry BuildChangeEntry(string agent, int turn, List<InvocationRecord> records) => new()
    {
        Agent     = agent,
        TurnIndex = turn,
        Timestamp = DateTime.UtcNow,
        SessionId = null, // stamped by caller via AppendEntryAsync's snapshot of _sessionId

        FilesWritten = [.. records
            .Where(r => (FunctionNameMatches(r.Name, "write_file") || FunctionNameMatches(r.Name, "patch_file") || FunctionNameMatches(r.Name, "edit_notebook")) && r.Succeeded)
            .Select(r => OrchestratorHelpers.GetArg(r.Args, "path"))
            .Concat(records
                .Where(r => FunctionNameMatches(r.Name, "copy_file") && r.Succeeded)
                .Select(r => OrchestratorHelpers.GetArg(r.Args, "destination")))
            .Concat(records
                .Where(r => FunctionNameMatches(r.Name, "move_file") && r.Succeeded)
                .Select(r => OrchestratorHelpers.GetArg(r.Args, "destination")))
            .Concat(records
                .Where(r => r.Name == ToolChangedFile)
                .Select(r => OrchestratorHelpers.GetArg(r.Args, "path")))
            .OfType<string>()],

        FilesDeleted = [.. records
            .Where(r => FunctionNameMatches(r.Name, "delete_file") && r.Succeeded)
            .Select(r => OrchestratorHelpers.GetArg(r.Args, "path"))
            .Concat(records
                .Where(r => FunctionNameMatches(r.Name, "delete_directory") && r.Succeeded)
                .Select(r => OrchestratorHelpers.GetArg(r.Args, "path")))
            .Concat(records
                .Where(r => FunctionNameMatches(r.Name, "move_file") && r.Succeeded)
                .Select(r => OrchestratorHelpers.GetArg(r.Args, "source")))
            .Concat(records
                .Where(r => r.Name == ToolDeletedFile)
                .Select(r => OrchestratorHelpers.GetArg(r.Args, "path")))
            .OfType<string>()],

        CommandsRun = [.. records
            .Where(r => ShellVia(r.Name) is "" or "script")
            .Select(r => new CommandRecord
            {
                Command   = CommandOf(r),
                Succeeded = r.Succeeded,
                ExitCode  = ExitCodeOf(r),
                Via       = ShellVia(r.Name) is "script" ? "script" : null,
                Output    = r.Output,
                Seq       = r.Seq,
                Inputs    = r.Inputs,
            })],

        FileStates = records.Where(r => r.Succeeded).SelectMany(r => r.States ?? []).ToList() is { Count: > 0 } states ? states : null,

        CommandsStarted = records.Where(r => ShellVia(r.Name) == "background" && r.Succeeded).Select(CommandOf).ToList() is { Count: > 0 } started
            ? started : null,

        GitCommits = [.. records
            .Where(r => FunctionNameMatches(r.Name, "git_commit") && r.Succeeded)
            .Select(r => OrchestratorHelpers.GetArg(r.Args, "message"))
            .OfType<string>()]
    };

    /// <summary>
    /// Drops this session's evidence, from the change log and the evidence graph alike, of work outside
    /// <paramref name="frontier"/>: a resume does that work again, and nothing it decides may read the first try's.
    /// </summary>
    // A unit is flushed before its message is saved; a stop between the two left evidence the checkpoint doesn't hold.
    public async Task ReconcileAsync(DurableFrontier frontier, CancellationToken cancellationToken = default)
    {
        if (_sessionId is not { } sessionId) return;
        var changed = new List<FileStateRecord>();
        await Store.WithLockAsync(log =>
        {
            var mine    = log.Entries.Where(e => string.Equals(e.SessionId, sessionId, StringComparison.Ordinal)).ToList();
            var dropped = mine.Where(e => !frontier.Holds(e.TurnIndex, e.Batch, e.Branch)).ToList();
            InterlockedMax(ref _seq, mine.SelectMany(e => e.CommandsRun.Select(c => c.Seq ?? 0).Concat((e.FileStates ?? []).Select(f => f.Seq)))
                .DefaultIfEmpty(0).Max());
            if (dropped.Count == 0) return Task.FromResult((log, false));
            log.Entries.RemoveAll(e => dropped.Contains(e));

            // What the lost try changed is still on disk. Each file it touched that no longer holds what the saved record
            // says is a change after everything saved, so no saved run passes for it; one it put back as it was isn't.
            var kept = mine.Except(dropped).SelectMany(e => e.FileStates ?? []).ToList();
            var lost = dropped.SelectMany(e => e.FileStates ?? []).OrderBy(f => f.Seq).ToList();
            var touched = lost.Select(f => f.Path)
                .Concat(dropped.SelectMany(e => e.FilesWritten.Concat(e.FilesDeleted)))
                .DistinctBy(Resolve, StringComparer.Ordinal);
            foreach (var path in touched)
            {
                var full  = Resolve(path);
                var saved = kept.LastOrDefault(f => Resolve(f.Path) == full)?.After
                         ?? lost.FirstOrDefault(f => Resolve(f.Path) == full)?.Before;
                var now   = StateOf(path);
                if (saved is null || now is null || saved != now)
                    changed.Add(new FileStateRecord { Path = path, Seq = NextSeq(), Before = saved, After = now });
            }
            if (changed.Count > 0)
                log.Entries.Add(new ChangeEntry
                {
                    Agent = StoppedTryAgent, TurnIndex = Math.Max(0, frontier.NextTurn - 1), Timestamp = DateTime.UtcNow,
                    SessionId = sessionId, FileStates = changed,
                });
            return Task.FromResult((log, true));
        }, cancellationToken);
        if (_evidenceStore is not null)
        {
            await _evidenceStore.ForgetAsync(sessionId, n => !frontier.Holds(n.Turn, n.Batch, n.Branch), cancellationToken);
            await _evidenceStore.RecordAsync([.. changed.Select(f => new EvidenceNode
            {
                NodeType = StoppedTryChange, Timestamp = DateTime.UtcNow, Agent = StoppedTryAgent,
                Turn = Math.Max(0, frontier.NextTurn - 1), SessionId = sessionId, Path = f.Path, Seq = f.Seq,
                ContentHash = f.After, PriorHash = f.Before,
            })], ct: cancellationToken);
        }
    }

    /// <summary>The agent name on the record of files a stopped try changed: they count for freshness, never as written.</summary>
    public const string StoppedTryAgent = "fuseraft (stopped try)";

    /// <summary>The graph node type for a file a stopped try left changed; not a FileWrite, so no gate counts it as written.</summary>
    public const string StoppedTryChange = "FileChangedByStoppedTry";

    private static List<EvidenceNode> Stamp(List<EvidenceNode> nodes, BranchKey? branch) =>
        branch is null ? nodes : [.. nodes.Select(n => n with { Batch = branch.Batch, Branch = branch.Number })];

    // Appends one ChangeEntry to the on-disk log under the store's lock.
    private Task AppendEntryAsync(ChangeEntry entry, CancellationToken cancellationToken)
    {
        entry = entry with { SessionId = _sessionId };

        return Store.WithLockAsync(log =>
        {
            log.Entries.Add(entry);
            return Task.FromResult((log, true));
        }, cancellationToken);
    }

    // Builds typed EvidenceNode objects from the raw invocation records and persists
    // them to the EvidenceStore. Called from FlushTurnAsync when a store is configured.
    private async Task EmitEvidenceNodesAsync(
        string agentName,
        int turnIndex,
        List<InvocationRecord> records,
        BranchKey? branch,
        CancellationToken ct)
    {
        var nodes = new List<EvidenceNode>();
        var edges = new List<EvidenceEdge>();
        var now   = DateTime.UtcNow;

        // One node per file change, in the order it happened, with its content before and after: a removal is a
        // FileDelete node, anything else a FileWrite. The hashes were taken as the call ran, not at the end of the turn.
        foreach (var (state, outside) in records.Where(r => r.Succeeded).SelectMany(r => (r.States ?? []).Select(s => (s, r.Name == ChangedOutside))))
        {
            if (string.IsNullOrWhiteSpace(state.Path)) continue;
            var removed = state.After == FileStateRecord.Absent;
            nodes.Add(new EvidenceNode
            {
                NodeType    = outside ? ChangedOutsideNode : removed ? "FileDelete" : "FileWrite",
                Timestamp   = now,
                Agent       = agentName,
                Turn        = turnIndex,
                SessionId   = _sessionId,
                Path        = state.Path,
                Seq         = state.Seq,
                ContentHash = removed && !outside ? null : state.After,
                PriorHash   = state.Before,
            });
        }

        // Shell commands and scripts — one CommandRun node per call that finished (or failed to start), with its exit
        // code; a background job's start is a CommandStarted node, since its result is never known.
        foreach (var r in records.Where(r => ShellVia(r.Name) is not null))
        {
            var via = ShellVia(r.Name);
            if (via == "background" && !r.Succeeded) continue;
            var output = r.Output;
            nodes.Add(new EvidenceNode
            {
                NodeType   = via == "background" ? "CommandStarted" : "CommandRun",
                Timestamp  = now,
                Agent      = agentName,
                Turn       = turnIndex,
                SessionId  = _sessionId,
                Command    = CommandOf(r),
                ExitCode   = via == "background" ? null : ExitCodeOf(r),
                Seq        = r.Seq,
                Inputs     = r.Inputs,
                Via        = via is "" ? null : via,
                Output     = output,
                OutputHash = EvidenceStore.HashContent(output),
            });
        }

        // Git commits.
        foreach (var r in records.Where(r => FunctionNameMatches(r.Name, "git_commit") && r.Succeeded))
        {
            var message = OrchestratorHelpers.GetArg(r.Args, "message");
            if (string.IsNullOrWhiteSpace(message)) continue;

            nodes.Add(new EvidenceNode
            {
                NodeType      = "GitCommit",
                Timestamp     = now,
                Agent         = agentName,
                Turn          = turnIndex,
                SessionId     = _sessionId,
                CommitMessage = message,
            });
        }

        // Edges: link FileWrite nodes to the CommandRun in the same turn that may have
        // produced them (produced_by). This is a heuristic — within one turn, a successful
        // build command "produced" the files written in that same turn.
        var commandNodes = nodes.Where(n => n.NodeType == "CommandRun" && n.ExitCode == 0).ToList();
        var fileNodes    = nodes.Where(n => n.NodeType == "FileWrite").ToList();

        if (commandNodes.Count > 0 && fileNodes.Count > 0)
        {
            foreach (var fileNode in fileNodes)
            foreach (var cmdNode in commandNodes)
                edges.Add(new EvidenceEdge
                {
                    From     = fileNode.Id,
                    To       = cmdNode.Id,
                    Relation = "produced_by",
                });
        }

        await _evidenceStore!.RecordAsync(Stamp(nodes, branch), edges, ct);
    }

    // Parses search_symbol output to extract SymbolDefinition nodes for the evidence graph.
    // Runs independently of FlushTurn's change-entry guard so recon-only turns still record.
    private async Task EmitSymbolEvidenceNodesAsync(
        string agentName,
        int turnIndex,
        List<SymbolSearchRecord> records,
        BranchKey? branch,
        CancellationToken ct)
    {
        var nodes = new List<EvidenceNode>();
        var now   = DateTime.UtcNow;

        foreach (var record in records)
        {
            foreach (var (filePath, kind) in ParseSymbolSearchOutput(record.Output))
            {
                nodes.Add(new EvidenceNode
                {
                    NodeType   = "SymbolDefinition",
                    Timestamp  = now,
                    Agent      = agentName,
                    Turn       = turnIndex,
                    SessionId  = _sessionId,
                    Path       = filePath,
                    SymbolName = record.Symbol,
                    SymbolKind = kind,
                });
            }
        }

        if (nodes.Count > 0)
            await _evidenceStore!.RecordAsync(Stamp(nodes, branch), null, ct);
    }

    // Parses search_callers output to extract SymbolReference nodes for the evidence graph.
    // TargetFile is resolved from any existing SymbolDefinition nodes in the store so the
    // reference graph can be traversed in both directions (definition → callers, caller → definition).
    private async Task EmitCallerEvidenceNodesAsync(
        string agentName,
        int turnIndex,
        List<CallerSearchRecord> records,
        BranchKey? branch,
        CancellationToken ct)
    {
        var nodes = new List<EvidenceNode>();
        var now   = DateTime.UtcNow;

        foreach (var record in records)
        {
            // Resolve definition file(s) for the symbol — best-effort; null when symbol
            // is external or recon hasn't run yet.
            var definitionFiles = await _evidenceStore!.FindDefinitionFilesAsync(record.Symbol, ct);
            var targetFile      = definitionFiles.Count > 0 ? definitionFiles[0] : null;

            // ParseSymbolSearchOutput is reused: search_callers emits the same :L format.
            // The "kind" yield value is the call-site content snippet (not a definition kind)
            // so it's discarded here.
            foreach (var (callerFile, _) in ParseSymbolSearchOutput(record.Output))
            {
                nodes.Add(new EvidenceNode
                {
                    NodeType   = "SymbolReference",
                    Timestamp  = now,
                    Agent      = agentName,
                    Turn       = turnIndex,
                    SessionId  = _sessionId,
                    Path       = callerFile,
                    SymbolName = record.Symbol,
                    TargetFile = targetFile,
                });
            }
        }

        if (nodes.Count > 0)
            await _evidenceStore!.RecordAsync(Stamp(nodes, branch), null, ct);
    }

    // Parses search_symbol output lines into (filePath, kind) pairs.
    // Output format per line: "path/to/file.ext:L42  <content>"
    private static IEnumerable<(string FilePath, string Kind)> ParseSymbolSearchOutput(string output)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('[')) continue;

            // Locate :L separator — present on every result line
            var colonL = trimmed.IndexOf(":L", StringComparison.Ordinal);
            if (colonL <= 0) continue;

            var filePath = trimmed[..colonL].Trim();
            if (string.IsNullOrEmpty(filePath) || !seen.Add(filePath)) continue;

            // Extract content after the line-number and whitespace
            var rest     = trimmed[(colonL + 1)..];
            var spaceIdx = rest.IndexOf("  ", StringComparison.Ordinal);
            var content  = spaceIdx >= 0 ? rest[(spaceIdx + 2)..] : rest;

            yield return (filePath, InferSymbolKind(content));
        }
    }

    // Returns a coarse symbol kind inferred from the definition line content.
    private static string InferSymbolKind(string content)
    {
        var c = content.ToLowerInvariant();
        if (c.Contains(" class ")    || c.StartsWith("class "))    return "class";
        if (c.Contains(" interface ") || c.StartsWith("interface ")) return "interface";
        if (c.Contains(" record ")   || c.StartsWith("record "))   return "record";
        if (c.Contains(" struct ")   || c.StartsWith("struct "))   return "struct";
        if (c.Contains(" enum ")     || c.StartsWith("enum "))     return "enum";
        if (c.Contains(" def ")      || c.StartsWith("def ")   ||
            c.Contains(" func ")     || c.StartsWith("func ")  ||
            c.Contains(" fn ")       || c.StartsWith("fn ")    ||
            c.Contains("function "))                               return "function";
        return "symbol";
    }

    // MAF function middleware — intercepts every tool call and records tracked ones.
    private ValueTask<object?> CapturingMiddleware(
        AIAgent agent,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken,
        string agentName) =>
        TrackCoreAsync(context.Function.Name, context.Arguments, ct => next(context, ct), agentName, cancellationToken, context.CallContent?.CallId);

    /// <summary>
    /// Runs a tool call made on another agent's behalf (an ACP agent's file write or command) and records it as if
    /// that agent had called the tool itself, so gates see it like any other call.
    /// </summary>
    public ValueTask<object?> TrackAsync(
        string functionName,
        IReadOnlyDictionary<string, object?> arguments,
        Func<CancellationToken, ValueTask<object?>> run,
        string agentName,
        CancellationToken cancellationToken = default) =>
        TrackCoreAsync(functionName, arguments, run, agentName, cancellationToken);

    /// <summary>Runs a tool call as the function middleware does, with the call id the ledger ties its changes to.</summary>
    internal ValueTask<object?> TrackAsync(
        string functionName,
        IReadOnlyDictionary<string, object?> arguments,
        Func<CancellationToken, ValueTask<object?>> run,
        string agentName,
        string callId,
        CancellationToken cancellationToken = default) =>
        TrackCoreAsync(functionName, arguments, run, agentName, cancellationToken, callId);

    private async ValueTask<object?> TrackCoreAsync(
        string name,
        IReadOnlyDictionary<string, object?> arguments,
        Func<CancellationToken, ValueTask<object?>> run,
        string agentName,
        CancellationToken cancellationToken,
        string? callId = null)
    {
        var isTracked = TrackedSubstrings.Any(s => FunctionNameMatches(name, s));

        // Record intent BEFORE execution so that interrupted sessions can replay
        // or skip in-flight operations on resume.
        string? intentId = null;
        if (isTracked && _intentLog is not null)
        {
            try
            {
                intentId = await _intentLog.RecordPendingAsync(
                    agent:        agentName,
                    turnIndex:    _currentTurnIndex,
                    functionName: name,
                    args:         arguments,
                    ct:           cancellationToken);
            }
            catch { /* intent log is best-effort; never block the tool call */ }
        }

        // A run takes its place when it starts, so a change that lands while it runs orders after it. A file tool's
        // targets are hashed first, so a change that puts a file back as it was can be told from one that doesn't.
        var via = ShellVia(name);
        var shell = via is not null;
        var place = new CallPlace(NextSeq(), shell ? NextSeq() : null, CurrentBranch.Value?.Key);
        long? runSeq = place.Run;
        if (callId is not null) _calls[CallKey(place.Branch, callId)] = place;
        var targets = isTracked && !shell ? TargetsOf(name, arguments).Select(t => (t.Path, t.Removed, Before: StateOf(t.Path))).ToList() : [];

        // A run's declared dependencies are read as it starts and as it ends, whether or not any tool opened their files.
        // What they hold at the end is what its pass shows, unless they changed while something else could have changed them.
        var watch = shell && via != "background" ? DeclaredDependencies?.Invoke(_sessionId) : null;
        object? result;
        List<DependencyStateRecord>? inputs = null;
        if (isTracked) Enter(place);
        try
        {
            if (shell && _backgroundLaunched) place.Ambiguous = true;
            var atStart = watch?.DependsOn.Select(g => watch.Snapshot(g)).ToList();
            result = await run(cancellationToken);
            if (watch is not null)
                inputs = [.. watch.DependsOn.Select((glob, i) => watch.Snapshot(glob) is var atEnd && place.Ambiguous && atEnd.Digest != atStart![i].Digest
                    ? new DependencyStateRecord { Glob = glob, Problem = "changed while it ran, alongside another tool call or a background job" }
                    : atEnd)];
        }
        finally
        {
            if (isTracked) Leave(place);
            place.End = NextSeq();
        }

        var resultText = result?.ToString() ?? string.Empty;
        var succeeded  = !resultText.StartsWith("[ERROR]",     StringComparison.Ordinal)
                      && !resultText.StartsWith("[DENIED]",    StringComparison.Ordinal)
                      && !resultText.StartsWith("[TIMEOUT]",   StringComparison.Ordinal)
                      && !resultText.StartsWith("[NOT FOUND]", StringComparison.Ordinal)
                      && !resultText.StartsWith("[EXIT ",      StringComparison.Ordinal);

        // Update intent status now that we know the outcome.
        if (intentId is not null && _intentLog is not null)
        {
            try
            {
                var status = succeeded ? IntentStatus.Applied : IntentStatus.Failed;
                var error  = succeeded ? null
                    : resultText.Length > 300 ? resultText[..300] + "…" : resultText;
                await _intentLog.UpdateStatusAsync(intentId, status, error, CancellationToken.None);
            }
            catch { /* best-effort */ }
        }

        // Emit a real-time tool_call event for every tool call so observers can see
        // what the agent is doing within a turn — reads, searches, writes, shells, all of it.
        // For shell_run, include a truncated copy of the output so the event log is
        // self-contained: no need to cross-reference changes.json to see a build error.
        // Fire-and-forget — never block the tool call itself.
        if (_eventEmitter is not null)
        {
            var arg = OrchestratorHelpers.GetArg(arguments, "path")
                   ?? OrchestratorHelpers.GetArg(arguments, "source")
                   ?? OrchestratorHelpers.GetArg(arguments, "destination")
                   ?? OrchestratorHelpers.GetArg(arguments, "command")
                   ?? OrchestratorHelpers.GetArg(arguments, "script")
                   ?? OrchestratorHelpers.GetArg(arguments, "message")
                   ?? OrchestratorHelpers.GetArg(arguments, "directory")
                   ?? OrchestratorHelpers.GetArg(arguments, "query");

            string? shellOutput = null;
            if (FunctionNameMatches(name, "shell_run") && resultText.Length > 0)
            {
                const int MaxEventShellOutput = 500;
                shellOutput = resultText.Length > MaxEventShellOutput
                    ? resultText[..MaxEventShellOutput] + $"…[{resultText.Length - MaxEventShellOutput} chars truncated]"
                    : resultText;
            }

            string? toolError = null;
            if (!succeeded && !FunctionNameMatches(name, "shell_run") && resultText.Length > 0)
            {
                const int MaxEventError = 300;
                toolError = resultText.Length > MaxEventError
                    ? resultText[..MaxEventError] + $"…[{resultText.Length - MaxEventError} chars truncated]"
                    : resultText;
            }

            _ = _eventEmitter.EmitAsync(EventTypes.ToolCall,
                agent:   agentName,
                payload: new { tool = name, arg, ok = succeeded, result_chars = resultText.Length, output = shellOutput, error = toolError });

            // Emit typed outcome event alongside the generic tool_call.
            if (resultText.StartsWith("[TIMEOUT]", StringComparison.Ordinal))
                _ = _eventEmitter.EmitAsync(EventTypes.ToolTimeout,
                    agent:   agentName,
                    payload: new { tool = name, arg });
            else if (!succeeded)
                _ = _eventEmitter.EmitAsync(EventTypes.ToolError,
                    agent:   agentName,
                    payload: new { tool = name, arg, error = toolError });
            else
                _ = _eventEmitter.EmitAsync(EventTypes.ToolResult,
                    agent:   agentName,
                    payload: new { tool = name, arg, result_chars = resultText.Length });
        }

        // Intercept search_symbol results to populate SymbolDefinition evidence nodes.
        // Read-only — goes only to the evidence graph, never the flat change log.
        if (_evidenceStore is not null
            && succeeded
            && SymbolTrackedSubstrings.Any(s => FunctionNameMatches(name, s)))
        {
            var sym = OrchestratorHelpers.GetArg(arguments, "symbol") ?? string.Empty;
            _symbolPending.Add(CurrentBranch.Value?.Key, new SymbolSearchRecord(sym, resultText, CurrentBranch.Value?.Key));
        }

        // Intercept search_callers results to populate SymbolReference evidence nodes.
        // Read-only — same path as search_symbol but produces reference nodes instead of
        // definition nodes; TargetFile is resolved from existing SymbolDefinition nodes at flush.
        if (_evidenceStore is not null
            && succeeded
            && CallerTrackedSubstrings.Any(s => FunctionNameMatches(name, s)))
        {
            var sym = OrchestratorHelpers.GetArg(arguments, "symbol") ?? string.Empty;
            _callerPending.Add(CurrentBranch.Value?.Key, new CallerSearchRecord(sym, resultText, CurrentBranch.Value?.Key));
        }

        // Only enqueue state-changing calls to _pending — these feed changes.json and are
        // read by gate checks (commandSucceeded, filesWritten, ...).
        // Read-only calls (read_file, list_files, search_content) are visible in events
        // but do not belong in the change log.
        if (!isTracked)
            return result;

        // Every shell run's output, failed ones too (a negative test reads what a failure printed), kept short so
        // changes.json stays compact for verbose suites.
        string? output = FunctionNameMatches(name, "shell_run") ? OutputExcerpt.Of(resultText) : null;

        var unit = CurrentBranch.Value;
        if (via == "background" && succeeded) BackgroundLaunched();
        var seq = runSeq ?? (targets.Count > 0 ? NextSeq() : null);
        var states = targets.Count == 0 ? null : targets.Select(t => new FileStateRecord
        {
            Path = t.Path, Seq = seq!.Value, Before = t.Before, After = t.Removed ? FileStateRecord.Absent : WrittenStateOf(t.Path),
        }).ToList();
        _pending.Add(unit?.Key, new InvocationRecord(name, arguments, succeeded, output, agentName, unit?.Turn ?? _currentTurnIndex, unit?.Key, seq, states, inputs));
        return result;
    }

}

