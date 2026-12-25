using System.Text.Json;
using System.Text.Json.Serialization;

namespace fuseraft.Core.Bots;

/// <summary>What a bot keeps between wakes, apart from its notes, runs and inbox.</summary>
public sealed class BotState
{
    /// <summary>The REPL session every wake and every <c>bot chat</c> resumes.</summary>
    public string? SessionId { get; set; }

    public bool Paused { get; set; }

    /// <summary>The local day <see cref="WakesToday"/> counts, as <c>yyyy-MM-dd</c>.</summary>
    public string? Day { get; set; }

    public int WakesToday { get; set; }

    /// <summary>Tokens the wakes of <see cref="Day"/> have used.</summary>
    public long TokensToday { get; set; }

    /// <summary>
    /// The bot file's <see cref="BotDefinition.Fingerprint"/> when a person last enabled it here. Null, or a different
    /// fingerprint, and nothing wakes the bot: a bot file arrives with a pull as easily as with <c>bot new</c>.
    /// </summary>
    public string? EnabledFingerprint { get; set; }

    public DateTimeOffset? EnabledAt { get; set; }

    public DateTimeOffset? LastWakeAt { get; set; }

    /// <summary>Per trigger key: when it last fired, and for events the newest item already seen.</summary>
    public Dictionary<string, BotTriggerState> Triggers { get; set; } = [];

    /// <summary>Rules a person approved "always" from the inbox, on top of the bot file's own.</summary>
    public List<string> Grants { get; set; } = [];

    /// <summary>Requests a person approved once: each is used up by the first matching request.</summary>
    public List<BotApprovalRequest> OnceGrants { get; set; } = [];
}

public sealed class BotTriggerState
{
    public DateTimeOffset? LastFiredAt { get; set; }

    /// <summary>For events: the id of the newest run, issue or message already acted on.</summary>
    public string? Cursor { get; set; }
}

/// <summary>An approval a wake couldn't get, or a question it ended on, waiting for a person.</summary>
public sealed class BotInboxItem
{
    public string Id { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string Kind { get; set; } = BotInboxKinds.Approval;
    public BotApprovalRequest? Request { get; set; }
    public string? Question { get; set; }
    public string Status { get; set; } = BotInboxStatus.Pending;
    public string? Answer { get; set; }
    public bool Always { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    /// <summary>Who resolved it, for the record: "sam on laptop", or the person and token a dashboard answered with.</summary>
    public string? ResolvedBy { get; set; }
    /// <summary>The bot file an "always" approval's rule was written into; null when it was kept as a grant on this machine.</summary>
    public string? RuleAddedTo { get; set; }

    /// <summary>The resolution was passed on to the bot at the start of a wake.</summary>
    public bool Delivered { get; set; }

    /// <summary>The run that asked.</summary>
    public string? RunId { get; set; }

    public string Describe() => Kind == BotInboxKinds.Question ? Question ?? "(question)" : Request?.Describe() ?? "(approval)";
}

public static class BotInboxKinds
{
    public const string Approval = "approval";
    public const string Question = "question";
}

public static class BotInboxStatus
{
    public const string Pending  = "pending";
    public const string Approved = "approved";
    public const string Denied   = "denied";
    public const string Answered = "answered";
}

/// <summary>One wake, as the run log records it.</summary>
public sealed class BotRun
{
    public string Id { get; set; } = string.Empty;

    /// <summary>For a parallel wake, the work item its lane is for; null for the bot's one-at-a-time wakes.</summary>
    public string? Lane { get; set; }
    public string Trigger { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? SessionId { get; set; }
    public string Outcome { get; set; } = BotOutcomes.Running;
    public double? Score { get; set; }
    public string? Missing { get; set; }
    public string? Report { get; set; }
    public int ToolCalls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public List<string> Denied { get; set; } = [];
    public List<string> FilesChanged { get; set; } = [];
    public string? Error { get; set; }

    /// <summary>The team runs this wake started with <c>bot_run_team</c>, in order.</summary>
    public List<BotTeamRun> TeamRuns { get; set; } = [];

    /// <summary>The work items this wake changed; each carries a share of its tokens.</summary>
    public List<string> Items { get; set; } = [];
}

/// <summary>One team run inside a wake: what it was asked, how it ended, what it spent, and where its events are kept.</summary>
public sealed class BotTeamRun
{
    public string Team { get; set; } = string.Empty;
    public string Task { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    /// <summary>The team session, resumable with <c>fuseraft run --resume</c>.</summary>
    public string? SessionId { get; set; }
    /// <summary>The session this run continued with <c>bot_run_team</c>'s <c>resume</c>; null for a fresh run.</summary>
    public string? ResumedFrom { get; set; }

    /// <summary>The work item the run was for, when the bot named one.</summary>
    public string? Item { get; set; }

    /// <summary>The gate report the run wrote, as a path in the workspace (<c>.fuseraft/reports/…</c>).</summary>
    public string? GateReport { get; set; }
    /// <summary>The agent whose turn ended last; updated while the run is going.</summary>
    public string? Agent { get; set; }
    /// <summary><c>running</c>, <c>complete</c>, <c>failed</c>, <c>timedOut</c>, <c>overBudget</c> or <c>interrupted</c>.</summary>
    public string Outcome { get; set; } = BotOutcomes.Running;
    public int Turns { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    /// <summary>The last agent's final message.</summary>
    public string? Report { get; set; }
    public List<string> Denied { get; set; } = [];
    /// <summary>The run's bridge events, one JSON object a line: every turn, gate correction, approval and the result.</summary>
    public string? EventsPath { get; set; }
    public string? Error { get; set; }
}

public enum BotEnablement { Enabled, NotEnabled, Changed }

public static class BotOutcomes
{
    public const string Running     = "running";
    public const string Complete    = "complete";
    public const string Blocked     = "blocked";
    public const string Stalled     = "stalled";
    public const string Capped      = "capped";
    public const string Interrupted = "interrupted";
    public const string JudgeFailed = "judgeFailed";
    public const string TimedOut    = "timedOut";
    public const string OverBudget  = "overBudget";
    public const string Failed      = "failed";

    /// <summary>The REPL's <c>/goal</c> end (<c>Complete</c>, <c>Blocked</c>, …) as a run outcome.</summary>
    public static string FromGoalEnd(string end) => end switch
    {
        "Complete"    => Complete,
        "Blocked"     => Blocked,
        "Stalled"     => Stalled,
        "Capped"      => Capped,
        "Interrupted" => Interrupted,
        "JudgeFailed" => JudgeFailed,
        _             => Failed,
    };
}

/// <summary>
/// A bot's files under the global fuseraft home (<c>~/.fuseraft/bots/&lt;project&gt;/&lt;bot&gt;/</c>):
/// <c>state.json</c>, <c>notes.md</c> (the bot's own memory, which it edits), <c>runs.jsonl</c>,
/// <c>inbox.json</c> and <c>mail/</c>. Outside the project so a worktree wake and the main checkout
/// share them, and so nothing a bot keeps ends up committed.
/// </summary>
public sealed class BotStore
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented          = true,
    };

    private static readonly JsonSerializerOptions JsonLine = new(Json) { WriteIndented = false };

    public BotStore(string projectRoot, string botName)
    {
        ProjectRoot = Path.GetFullPath(projectRoot);
        BotName     = botName;
        Root        = Path.Combine(FuseraftPaths.GlobalRoot, "bots", FuseraftPaths.ProjectSlug(ProjectRoot), botName);
    }

    public string ProjectRoot { get; }
    public string BotName { get; }
    public string Root { get; }

    /// <summary>
    /// <c>project.json</c> beside the project's bots: the project's path, which its folder name can't be turned back
    /// into, for tools that list bot logs by project (fuseraft-web's audit page).
    /// </summary>
    public string ProjectFilePath => Path.Combine(Path.GetDirectoryName(Root)!, "project.json");

    public string StatePath => Path.Combine(Root, "state.json");
    public string NotesPath => Path.Combine(Root, "notes.md");
    public string RunsPath  => Path.Combine(Root, "runs.jsonl");
    public string InboxPath => Path.Combine(Root, "inbox.json");
    public string MailDir   => Path.Combine(Root, "mail");
    public string LockPath  => Path.Combine(Root, "wake.lock");

    /// <summary>Where the events of a wake's <paramref name="index"/>th team run (from 1) are kept.</summary>
    public string TeamEventsPath(string runId, int index) => Path.Combine(Root, "runs", runId, $"team-{index}.jsonl");
    private string MutexPath => Path.Combine(Root, "state.lock");

    public BotState LoadState() => Read<BotState>(StatePath) ?? new BotState();

    /// <summary>Reads, changes and writes the state under a lock, so a tick and an inbox answer can't lose each other's change.</summary>
    public T UpdateState<T>(Func<BotState, T> change)
    {
        using var _ = Lock();
        var state  = LoadState();
        var result = change(state);
        WriteAtomic(StatePath, JsonSerializer.Serialize(state, Json));
        RecordProject();
        return result;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Recorded = new(StringComparer.Ordinal);

    /// <summary>Writes <see cref="ProjectFilePath"/> once per process, and again only if it names another path.</summary>
    private void RecordProject()
    {
        var path = ProjectFilePath;
        if (Recorded.ContainsKey(path) && File.Exists(path)) return;
        try
        {
            var content = JsonSerializer.Serialize(new { path = ProjectRoot }, Json);
            if (!File.Exists(path) || File.ReadAllText(path) != content) WriteAtomic(path, content);
            Recorded[path] = 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a label, never worth failing a wake */ }
    }

    public void UpdateState(Action<BotState> change) => UpdateState(s => { change(s); return 0; });

    public string ReadNotes() => File.Exists(NotesPath) ? File.ReadAllText(NotesPath) : string.Empty;

    /// <summary>Creates <c>notes.md</c> with a header the bot can fill in, if it doesn't exist yet.</summary>
    public void EnsureNotes()
    {
        Directory.CreateDirectory(Root);
        if (!File.Exists(NotesPath))
            File.WriteAllText(NotesPath, $"# {BotName}: notes\n\nWhat I've learned, decided and still have to do. I keep this file up to date at the end of every wake.\n");
    }

    public IReadOnlyList<BotInboxItem> LoadInbox() => Read<List<BotInboxItem>>(InboxPath) ?? [];

    public T UpdateInbox<T>(Func<List<BotInboxItem>, T> change)
    {
        using var _ = Lock();
        var items  = Read<List<BotInboxItem>>(InboxPath) ?? [];
        var result = change(items);
        WriteAtomic(InboxPath, JsonSerializer.Serialize(items, Json));
        return result;
    }

    /// <summary>Adds a pending item unless an identical one is already waiting. Returns the waiting item.</summary>
    public BotInboxItem AddToInbox(BotInboxItem item) => UpdateInbox(items =>
    {
        var same = items.FirstOrDefault(i => i.Status == BotInboxStatus.Pending && i.Kind == item.Kind &&
                                             i.Request == item.Request && i.Question == item.Question);
        if (same is not null) return same;
        if (item.Id.Length == 0) item.Id = NewId(items.Select(i => i.Id));
        items.Add(item);
        return item;
    });

    public void AppendRun(BotRun run)
    {
        Directory.CreateDirectory(Root);
        using var _ = Lock();
        File.AppendAllText(RunsPath, JsonSerializer.Serialize(run, JsonLine) + "\n");
    }

    /// <summary>
    /// The run log, oldest first. A wake is written when it starts and again when it ends, and the last line for a run
    /// wins. One still marked running when nothing holds the lock was stopped from outside (its process killed, the
    /// machine restarted): it's reported as interrupted. A line that doesn't parse is skipped.
    /// </summary>
    public IReadOnlyList<BotRun> LoadRuns()
    {
        if (!File.Exists(RunsPath)) return [];
        var runs  = new List<BotRun>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(RunsPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            BotRun? run;
            try { run = JsonSerializer.Deserialize<BotRun>(line, Json); }
            catch (JsonException) { continue; }
            if (run is null) continue;
            if (index.TryGetValue(run.Id, out var at)) runs[at] = run;
            else { index[run.Id] = runs.Count; runs.Add(run); }
        }
        foreach (var r in runs.Where(r => r.Outcome == BotOutcomes.Running && (r.Lane is null ? WakeLockHolder() : LaneHolder(r.Lane)) is null))
        {
            r.Outcome = BotOutcomes.Interrupted;
            r.Error ??= "The wake's process stopped before it finished (killed, or the machine or server restarted).";
        }
        return runs;
    }

    /// <summary>Takes the wake lock: null when another wake (or chat) of this bot holds it.</summary>
    public IDisposable? TryAcquireWakeLock(string holder)
    {
        Directory.CreateDirectory(Root);
        FileStream? stream = null;
        // A few tries: WakeLockHolder (bot list, which VS Code and the web poll) holds the file for an instant too.
        for (var attempt = 0; stream is null; attempt++)
        {
            try
            {
                stream = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(50);
            }
            catch (IOException)
            {
                return null;
            }
        }
        File.WriteAllText(HolderPath, $"{holder} (pid {Environment.ProcessId}, since {DateTimeOffset.Now:HH:mm})");
        return new WakeLock(stream, HolderPath);
    }

    /// <summary>Where a parallel wake's lane locks live, one per work item.</summary>
    public string LanesDir => Path.Combine(Root, "lanes");

    /// <summary>Takes the lock of the lane for work item <paramref name="item"/>: null when a wake already holds it.</summary>
    public IDisposable? TryAcquireLaneLock(string item, string holder)
    {
        Directory.CreateDirectory(LanesDir);
        try
        {
            var stream = new FileStream(Path.Combine(LanesDir, item + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var holderPath = Path.Combine(LanesDir, item + ".holder");
            File.WriteAllText(holderPath, $"{holder} (pid {Environment.ProcessId}, since {DateTimeOffset.Now:HH:mm})");
            return new WakeLock(stream, holderPath);
        }
        catch (IOException) { return null; }
    }

    /// <summary>Who holds the lane for <paramref name="item"/>, when a wake does.</summary>
    public string? LaneHolder(string item)
    {
        var path = Path.Combine(LanesDir, item + ".lock");
        if (!File.Exists(path)) return null;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return null;
        }
        catch (FileNotFoundException) { return null; }
        catch (IOException)
        {
            var holder = Path.Combine(LanesDir, item + ".holder");
            try { return File.Exists(holder) ? File.ReadAllText(holder).Trim() : "another process"; }
            catch (IOException) { return "another process"; }
        }
    }

    /// <summary>The work items whose lanes a wake holds now.</summary>
    public IReadOnlyList<string> BusyLanes() => !Directory.Exists(LanesDir) ? []
        : [.. Directory.EnumerateFiles(LanesDir, "*.lock").Select(Path.GetFileNameWithoutExtension).OfType<string>().Where(i => LaneHolder(i) is not null)];

    /// <summary>Who holds the wake lock, when someone does.</summary>
    public string? WakeLockHolder()
    {
        if (!File.Exists(LockPath)) return null;
        try
        {
            using var probe = new FileStream(LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return null;
        }
        catch (FileNotFoundException) { return null; }
        catch (IOException)
        {
            try { return File.Exists(HolderPath) ? File.ReadAllText(HolderPath).Trim() : "another process"; }
            catch (IOException) { return "another process"; }
        }
    }

    private string HolderPath => Path.Combine(Root, "wake.holder");

    private sealed class WakeLock(FileStream stream, string holderPath) : IDisposable
    {
        public void Dispose()
        {
            try { File.Delete(holderPath); } catch (IOException) { }
            stream.Dispose();
        }
    }

    /// <summary>
    /// Counts a wake against today's budget. Null when the day's wakes or tokens are spent; otherwise the tokens this wake
    /// may use: the smaller of the per-wake budget and what's left of the day's. Uncounted wakes still respect the tokens.
    /// </summary>
    public long? TryCountWake(BotBudget budget, DateTimeOffset now, TimeZoneInfo zone, bool count = true) => UpdateState(state =>
    {
        var day = TimeZoneInfo.ConvertTime(now, zone).ToString("yyyy-MM-dd");
        if (state.Day != day) { state.Day = day; state.WakesToday = 0; state.TokensToday = 0; }
        var left = budget.MaxTokensPerDay - state.TokensToday;
        if (left <= 0 || (count && state.WakesToday >= budget.MaxWakesPerDay)) return (long?)null;
        if (count) state.WakesToday++;
        state.LastWakeAt = now;
        return Math.Min(budget.MaxTokens, left);
    });

    /// <summary>Adds a wake's tokens to the day it started on.</summary>
    public void CountTokens(long tokens, DateTimeOffset startedAt, TimeZoneInfo zone) => UpdateState(state =>
    {
        var day = TimeZoneInfo.ConvertTime(startedAt, zone).ToString("yyyy-MM-dd");
        if (state.Day == day) state.TokensToday += tokens;
    });

    /// <summary>Whether the bot may be woken: enabled here, and its file not changed since.</summary>
    public BotEnablement Enablement(BotDefinition bot)
    {
        var enabled = LoadState().EnabledFingerprint;
        return enabled is null ? BotEnablement.NotEnabled
             : enabled == bot.Fingerprint() ? BotEnablement.Enabled
             : BotEnablement.Changed;
    }

    /// <summary>Enables the bot as its file now stands, and logs who did and what that allows.</summary>
    public void Enable(BotDefinition bot, DateTimeOffset now, string by)
    {
        UpdateState(s =>
        {
            s.EnabledFingerprint = bot.Fingerprint();
            s.EnabledAt          = now;
        });
        static string List(IReadOnlyList<string> rules) => rules.Count == 0 ? "none" : string.Join(", ", rules);
        BotAudit.Append(this, new BotAuditEntry
        {
            At     = now,
            Event  = BotAuditEvents.Enabled,
            Where  = "cli",
            By     = by,
            Detail = $"model {bot.Model ?? "default"}; tools {(bot.Tools is null ? "read-only" : string.Join(", ", bot.Tools))}; " +
                     $"allow {List(bot.Allow)}; ask {List(bot.Ask)}; deny {List(bot.Deny)}" +
                     (bot.Approvers.Count == 0 ? "" : $"; approvers {string.Join(", ", bot.Approvers.Select(kv => $"{kv.Key}: {string.Join(" ", kv.Value)}"))}"),
        });
    }

    public static string NewId(IEnumerable<string> taken)
    {
        var used = taken.ToHashSet(StringComparer.Ordinal);
        string id;
        do id = Guid.NewGuid().ToString("N")[..6]; while (used.Contains(id));
        return id;
    }

    /// <summary>Runs <paramref name="action"/> under the store's lock, which isn't re-entrant: not from inside UpdateState or UpdateInbox.</summary>
    public T WithLock<T>(Func<T> action)
    {
        using var _ = Lock();
        return action();
    }

    private IDisposable Lock()
    {
        Directory.CreateDirectory(Root);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                return new FileStream(MutexPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
        }
    }

    internal static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (JsonException) { return null; }
    }

    internal static void WriteAtomic(string path, string content)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, content);
        // On Windows a reader that has the file open for an instant makes the replace fail; it's only ever brief.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(25);
            }
            catch
            {
                try { File.Delete(tmp); } catch (IOException) { }
                throw;
            }
        }
    }
}
