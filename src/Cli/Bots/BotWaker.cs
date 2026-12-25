using fuseraft.Infrastructure;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using fuseraft.Cli.Acp;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Bots;

/// <summary>Why a bot is being woken: the trigger's description, and what the bot should be told about it.</summary>
/// <param name="Trigger">Shown in the run log: "schedule '0 9 * * 1-5'", "manual", "a failed CI run on main".</param>
/// <param name="Message">What the bot is told, on top of the trigger.</param>
/// <param name="Count">False for a wake that shouldn't count against the day's budget.</param>
/// <param name="By">The person who asked for the wake, for the audit log; null for a trigger.</param>
public sealed record BotWakeRequest(string Trigger, string? Message = null, bool Count = true, string? By = null);

/// <summary>Starts the REPL a wake runs on: <c>fuseraft &lt;args&gt;</c> in a directory with extra environment.</summary>
internal delegate IReplProcess BotReplLauncher(IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string?> env);

/// <summary>
/// Runs one wake of a bot: a <c>fuseraft repl --vscode --bot</c> child resuming the bot's session, given
/// the wake as a <c>/goal</c> so the REPL's judge decides when the wake's work is done. Approvals are
/// answered from the bot's allow list and the inbox's grants; anything else is denied and put in the
/// inbox. Nobody is asked anything while it runs.
/// </summary>
internal sealed class BotWaker(BotReplLauncher launch, Func<DateTimeOffset>? clock = null)
{
    private readonly BotReplLauncher _launch = launch;
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Extra REPL arguments for every wake, such as <c>--sandbox container</c>.</summary>
    public IReadOnlyList<string> ReplArgs { get; init; } = [];

    /// <summary>A team run's time limit in place of <c>budget.maxTeamMinutes</c>, for tests.</summary>
    internal TimeSpan? TeamLimit { get; init; }

    /// <summary>Progress lines, for a terminal watching the wake.</summary>
    public Action<string>? Progress { get; init; }

    public static BotReplLauncher DefaultLauncher(Action<string> stderr) =>
        (args, cwd, env) => AcpReplProcess.Start(args, cwd, env, stderr);

    /// <summary>
    /// Wakes the bot. Returns the run, or null with <paramref name="skipped"/> set when it didn't
    /// run: busy, paused, or out of budget.
    /// </summary>
    /// <summary>For a parallel wake, the work item it's for: it takes that item's lane instead of the bot's wake lock.</summary>
    public string? Lane { get; init; }

    public async Task<BotRun?> WakeAsync(BotDefinition bot, BotStore store, BotWakeRequest request,
        CancellationToken ct, Func<Task<string>> workDir)
    {
        using var wakeLock = Lane is { } lane ? store.TryAcquireLaneLock(lane, $"a wake for {lane}") : store.TryAcquireWakeLock("a wake");
        if (wakeLock is null)
        {
            Skipped = Lane is { } busy
                ? $"{bot.Name} is already working on {busy} ({store.LaneHolder(busy) ?? "another wake"})."
                : $"{bot.Name} is busy ({store.WakeLockHolder() ?? "another wake or a chat"}).";
            return null;
        }
        if (NotEnabledReason(bot, store) is { } notEnabled)
        {
            Skipped = notEnabled;
            return null;
        }
        if (store.LoadState().Paused)
        {
            Skipped = $"{bot.Name} is paused. Run fuseraft bot resume {bot.Name}.";
            return null;
        }
        if (store.TryCountWake(bot.Budget, _now(), bot.TimeZone, request.Count) is not { } allowance)
        {
            var s = store.LoadState();
            Skipped = s.TokensToday >= bot.Budget.MaxTokensPerDay
                ? $"{bot.Name} has used its {bot.Budget.MaxTokensPerDay:N0} tokens for today (budget.maxTokensPerDay)."
                : $"{bot.Name} has used its {bot.Budget.MaxWakesPerDay} wakes for today (budget.maxWakesPerDay).";
            return null;
        }
        _tokenAllowance = allowance;
        _zone           = bot.TimeZone;
        _wakeTokens     = 0;
        _overBudget     = false;
        _replStopped    = false;

        var run = new BotRun
        {
            Id        = BotStore.NewId(store.LoadRuns().Select(r => r.Id)),
            Trigger   = request.Trigger,
            StartedAt = _now(),
            Lane      = Lane,
        };
        // Written now as well as at the end, so a wake whose process is killed still shows in the log.
        store.AppendRun(run);
        BotAudit.Append(store, new BotAuditEntry { At = run.StartedAt, Event = BotAuditEvents.Wake, RunId = run.Id, Where = "wake",
                                                   By = request.By, Detail = run.Trigger });

        string cwd;
        try { cwd = await workDir(); }
        catch (InvalidOperationException ex)
        {
            return Finish(store, run, BotOutcomes.Failed, error: ex.Message);
        }

        var (message, deliveredInbox, deliveredMail) = ComposeWakeMessage(bot, store, request);
        var objective = message + "\n\nThis wake is done when the work above is finished, your notes are saved with bot_write_notes, " +
                        "and your last reply is a short report of what changed and what's next. If the work needs something only a person can give " +
                        "(an approval that was denied, a decision, an answer), it is blocked, not done. Work finished on your branch and left " +
                        "for a person to review, merge or publish is done: handing it over is how a wake ends, not a block.";

        var state = store.LoadState();
        var args  = new List<string> { "repl", "--vscode", "--no-banner", "--bot", bot.Name };
        // A lane starts a conversation of its own: lanes side by side can't all carry on the bot's one conversation.
        if (Lane is null && await ResumableSessionAsync(state.SessionId, cwd, ct) is { } sid) args.AddRange(["--resume", sid]);
        args.AddRange(ReplArgs);
        var env = new Dictionary<string, string?>
        {
            [ReplBotMode.ProjectRootEnvVar] = store.ProjectRoot,
            [ReplBotMode.RunIdEnvVar]       = run.Id,
            [ReplBotMode.LaneEnvVar]        = Lane,
            [ReplJsonBridge.DiffsEnvVar]    = null,
            [JsonBridgeHumanApprovalService.QuestionsEnvVar] = null,
        };
        foreach (var (k, v) in GitIdentity(bot.Name, await HasGitIdentityAsync(cwd, ct))) env[k] = v;

        Progress?.Invoke($"waking {bot.Name}: {request.Trigger}");
        await using var repl = _launch(args, cwd, env);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new WakeClock(timeout, TimeSpan.FromMinutes(bot.Budget.MaxMinutes), _now);
        var teams = new TeamRunner(this, bot, store, run, cwd, env, clock, ct);

        var outcome = await PumpAsync(repl, bot, store, run, $"/goal --max {bot.Budget.MaxAudits} {objective}", timeout.Token, teams);
        if (outcome == BotOutcomes.TimedOut && ct.IsCancellationRequested) outcome = BotOutcomes.Interrupted;
        if (_overBudget)
        {
            outcome = BotOutcomes.OverBudget;
            run.Error ??= $"Stopped at {_wakeTokens:N0} tokens: the wake's budget was {_tokenAllowance:N0} (budget.maxTokens, budget.maxTokensPerDay).";
        }

        await repl.CloseAsync(TimeSpan.FromSeconds(15));

        // What the wake was given is only spent once the bot has actually seen it.
        if (run.SessionId is not null)
        {
            if (deliveredInbox.Count > 0)
                store.UpdateInbox(items => { foreach (var i in items.Where(i => deliveredInbox.Contains(i.Id))) i.Delivered = true; return 0; });
            BotMail.MarkRead(store, deliveredMail);
        }

        if (outcome == BotOutcomes.Blocked && run.Missing is { Length: > 0 } missing)
            store.AddToInbox(new BotInboxItem { Kind = BotInboxKinds.Question, Question = missing, CreatedAt = _now(), RunId = run.Id });

        return Finish(store, run, outcome, run.Error);
    }

    /// <summary>
    /// The bot's commits name it as their author, so its work is told apart from a person's. The committer stays whoever
    /// git says it is; a machine with no git identity (a server, a container) gets the bot, or every commit would fail.
    /// </summary>
    internal static IReadOnlyDictionary<string, string?> GitIdentity(string botName, bool hasIdentity)
    {
        var email = $"{botName}@bots.fuseraft.invalid";
        var env = new Dictionary<string, string?>
        {
            ["GIT_AUTHOR_NAME"]  = $"{botName} (fuseraft bot)",
            ["GIT_AUTHOR_EMAIL"] = email,
        };
        if (!hasIdentity)
        {
            env["GIT_COMMITTER_NAME"]  = env["GIT_AUTHOR_NAME"];
            env["GIT_COMMITTER_EMAIL"] = email;
        }
        return env;
    }

    private static async Task<bool> HasGitIdentityAsync(string cwd, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_COMMITTER_EMAIL"))) return true;
        var (code, output) = await BotTriggers.DefaultRunner("git", ["config", "--get", "user.email"], cwd, ct);
        return code == 0 && output.Trim().Length > 0;
    }

    /// <summary>Why the last <see cref="WakeAsync"/> returned null.</summary>
    public string? Skipped { get; private set; }

    /// <summary>Why the bot may not be woken here, or null: it must be enabled, and its file unchanged since.</summary>
    public static string? NotEnabledReason(BotDefinition bot, BotStore store) => OrgPolicy.Problem() ?? store.Enablement(bot) switch
    {
        BotEnablement.NotEnabled => $"{bot.Name} isn't enabled here. Review what it may do and turn it on with fuseraft bot enable {bot.Name}.",
        BotEnablement.Changed    => $"{bot.Name}'s file changed since it was enabled (its model, tools, approvals, triggers, workspace, budget or teams). " +
                                    $"Review it and turn it back on with fuseraft bot enable {bot.Name}.",
        _                        => null,
    };

    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private long _tokenAllowance = long.MaxValue;
    private long _wakeTokens;
    private bool _overBudget;
    private bool _replStopped;

    private BotRun Finish(BotStore store, BotRun run, string outcome, string? error = null)
    {
        run.Outcome = outcome;
        run.Error   = error;
        run.EndedAt = _now();
        AttributeToItems(store, run);
        store.AppendRun(run);
        BotAudit.Append(store, new BotAuditEntry { At = run.EndedAt.Value, Event = BotAuditEvents.WakeEnd, RunId = run.Id, Where = "wake",
                                                   Detail = error is null ? outcome : $"{outcome}: {error}" });
        var spent = Math.Max(_wakeTokens, run.InputTokens + run.OutputTokens);
        if (spent > 0) store.CountTokens(spent, run.StartedAt, _zone);
        Progress?.Invoke($"{store.BotName}: {outcome}{(error is null ? "" : $" ({error})")}");
        try { fuseraft.Cli.Telemetry.BotTelemetry.Record(store.BotName, run, fuseraft.Infrastructure.Storage.UserConfigStore.Load().Config?.Telemetry); }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* metrics never fail a wake */ }
        return run;
    }

    /// <summary>Shares the wake's tokens between the work items it changed, and lists them on the run.</summary>
    internal static void AttributeToItems(BotStore store, BotRun run)
    {
        var items = new WorkItemStore(store.ProjectRoot);
        if (!File.Exists(items.ItemsPath)) return;
        var by = $"bot:{store.BotName}";
        // By the run each change names; wakes side by side each changed only their own items, though all in the same minutes.
        var touched = items.Load().Where(i => i.History.Any(h => h.Run is not null ? h.Run == run.Id : h.By == by && h.At >= run.StartedAt))
            .Select(i => i.Id).ToList();
        if (touched.Count == 0) return;
        run.Items = touched;
        var share = (run.InputTokens + run.OutputTokens) / touched.Count;
        items.Touch(all =>
        {
            foreach (var i in all.Where(i => touched.Contains(i.Id)))
            {
                i.Tokens += share;
                i.Wakes++;
            }
        });
    }

    private async Task<string> PumpAsync(IReplProcess repl, BotDefinition bot, BotStore store, BotRun run,
        string input, CancellationToken ct, TeamRunner teams)
    {
        var ready   = false;
        var sent    = false;
        var report  = new StringBuilder();
        var freshReply = true;
        var sawUsage   = false;
        string? goalEnd = null;
        var stray   = new List<string>();

        using var reg = ct.Register(() =>
        {
            try { repl.WriteLineAsync("""{"type":"interrupt"}""").Wait(TimeSpan.FromSeconds(5)); }
            catch (Exception) { }
        });

        try
        {
            while (await ReadAsync(repl, ct) is { } line)
            {
                JsonObject? evt;
                try { evt = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { evt = null; }
                if (evt is null)
                {
                    if (!string.IsNullOrWhiteSpace(line) && stray.Count < 10) stray.Add(line.Trim());
                    continue;
                }

                switch (Str(evt, "type"))
                {
                    case "ready":
                        ready = true;
                        run.SessionId = Str(evt, "sessionId");
                        break;
                    case "status" when ready && !sent:
                        sent = true;
                        await repl.WriteLineAsync(JsonSerializer.Serialize(new { type = "user_input", text = input }));
                        break;
                    case "status" when sent:
                        return goalEnd ?? Fail(run, "the wake ended without its goal being judged");
                    case "turn_start":
                        freshReply = true;
                        break;
                    case "token":
                        // The report is the last reply: text the model writes before a tool call, or in an earlier turn, isn't it.
                        if (freshReply) { report.Clear(); freshReply = false; }
                        report.Append(Str(evt, "text"));
                        run.Report = report.ToString().Trim();
                        break;
                    case "tool_call":
                        run.ToolCalls++;
                        freshReply = true;
                        break;
                    case "usage":
                        // Per model call and the whole prompt each time; message_end's input leaves Anthropic's cache out.
                        sawUsage = true;
                        run.InputTokens  += Long(evt, "inputTokens");
                        run.OutputTokens += Long(evt, "outputTokens");
                        _wakeTokens = run.InputTokens + run.OutputTokens;
                        await StopIfOverBudgetAsync(repl);
                        break;
                    case "message_end":
                        freshReply = true;
                        if (sawUsage) break;
                        run.InputTokens  += Long(evt, "inputTokens");
                        run.OutputTokens += Long(evt, "outputTokens");
                        _wakeTokens = run.InputTokens + run.OutputTokens;
                        await StopIfOverBudgetAsync(repl);
                        break;
                    case "file_changes" when evt["changes"] is JsonArray changes:
                        foreach (var c in changes.OfType<JsonObject>())
                            if (Str(c, "path") is { } p && !run.FilesChanged.Contains(p)) run.FilesChanged.Add(p);
                        break;
                    case "approval_request":
                        await repl.WriteLineAsync(JsonSerializer.Serialize(Decide(bot, store, run, evt)));
                        break;
                    case "team_run_request":
                        var text = await teams.RunAsync(Str(evt, "team") ?? "", Str(evt, "task") ?? "", Str(evt, "resume"), Str(evt, "item"));
                        await repl.WriteLineAsync(JsonSerializer.Serialize(new { type = "team_run_response", text }));
                        // A team run that spent the wake's tokens stops the wake as well.
                        await StopIfOverBudgetAsync(repl);
                        break;
                    case "question":
                        await repl.WriteLineAsync("""{"type":"question_response","answer":null}""");
                        break;
                    case "goal_audit":
                        run.Score   = Double(evt, "score");
                        run.Missing = Str(evt, "missing");
                        Progress?.Invoke($"{bot.Name}: audit {Long(evt, "iteration")}/{Long(evt, "max")} ({run.Score:P0})");
                        break;
                    case "goal_end":
                        goalEnd     = BotOutcomes.FromGoalEnd(Str(evt, "end") ?? "");
                        run.Score   = Double(evt, "score") ?? run.Score;
                        run.Missing = Str(evt, "missing") is { Length: > 0 } m ? m : null;
                        break;
                    case "error":
                        run.Error = Str(evt, "text");
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return BotOutcomes.TimedOut;
        }

        return Fail(run, run.Error ?? (stray.Count > 0 ? string.Join(" ", stray) : "the REPL exited"));
    }

    // Interrupted once: the REPL ends the turn and the goal, and the pump sees the goal end as usual.
    private async Task StopIfOverBudgetAsync(IReplProcess repl)
    {
        if (_replStopped || _wakeTokens < _tokenAllowance) return;
        _overBudget  = true;
        _replStopped = true;
        Progress?.Invoke($"over its token budget ({_wakeTokens:N0} of {_tokenAllowance:N0}): stopping");
        await repl.WriteLineAsync("""{"type":"interrupt"}""");
    }

    private static string Fail(BotRun run, string why)
    {
        run.Error ??= why;
        return BotOutcomes.Failed;
    }

    /// <summary>
    /// Answers one approval request: allowed by a rule or a grant; refused by a deny or built-in rule, with nobody asked;
    /// or denied and queued in the inbox for a person.
    /// </summary>
    internal object Decide(BotDefinition bot, BotStore store, BotRun run, JsonObject evt, string where = "wake", List<string>? denied = null)
    {
        var request = ToRequest(evt);
        var judgement = request is null ? BotJudgement.Ask
            : BotPolicy.Refusal(bot, request) is { } refused ? refused
            : Protected(request) ? BotJudgement.Ask
            : store.UpdateState(state => BotPolicy.Judge(bot, state, request));

        BotAudit.Append(store, new BotAuditEntry
        {
            At      = _now(),
            Event   = judgement.Verdict switch { BotVerdict.Allow => BotAuditEvents.Allowed, BotVerdict.Refuse => BotAuditEvents.Refused, _ => BotAuditEvents.Asked },
            RunId   = run.Id,
            Where   = where,
            Request = request,
            Rule    = judgement.Rule ?? (judgement.Verdict == BotVerdict.Inbox ? (request is not null && Protected(request) ? "protected path" : "no rule allows it") : null),
            Detail  = request is null ? $"unrecognised approval ({Str(evt, "kind")})" : null,
        });

        if (judgement.Verdict != BotVerdict.Allow)
        {
            var what = request?.Describe() ?? $"an unrecognised approval ({Str(evt, "kind")})";
            if (where != "wake") what = $"{what} ({where})";
            if (judgement.Verdict == BotVerdict.Refuse)
            {
                denied?.Add($"{what} (refused: {judgement.Rule})");
                run.Denied.Add($"{what} (refused: {judgement.Rule})");
                Progress?.Invoke($"{bot.Name}: refused {what} ({judgement.Rule})");
            }
            else
            {
                denied?.Add(judgement.Rule is { } r ? $"{what} ({r})" : what);
                run.Denied.Add(judgement.Rule is { } rule ? $"{what} ({rule})" : what);
                Progress?.Invoke($"{bot.Name}: denied {what} (inbox)");
                if (request is not null)
                    store.AddToInbox(new BotInboxItem { Kind = BotInboxKinds.Approval, Request = request, CreatedAt = _now(), RunId = run.Id });
            }
        }
        return new { type = "approval_response", approved = judgement.Verdict == BotVerdict.Allow };
    }

    /// <summary>
    /// A write no rule allows: to a bot file (a bot that could rewrite one could grant itself anything; the change would
    /// also turn it off) or into <c>.git</c>, whose hooks run on the next allowed <c>git_commit</c>. It goes to the inbox.
    /// </summary>
    internal static bool Protected(BotApprovalRequest request)
    {
        if (request.Kind == "shell_command") return false;
        static string Norm(string p) => "/" + p.Replace('\\', '/').Trim().TrimStart('/');
        var path = Norm(request.Subject);
        var cmp  = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (path.Contains("/.git/", cmp) || path.EndsWith("/.git", cmp)
            || path.Contains("/.fuseraft/bots/", cmp) || path.EndsWith("/.fuseraft/bots", cmp))
            return true;

        // What decides what any session may do: the global config and the project settings you approved.
        if (path.Equals(Norm(FuseraftPaths.GlobalConfig), cmp) || path.Equals(Norm(FuseraftPaths.LegacyGlobalConfig), cmp)
            || path.Equals(Norm(ProjectApprovals.FilePath), cmp))
            return true;

        // Bots' state in the fuseraft home: personal bot files, grants, inboxes, mail. Only a bot's worktrees are work:
        // its own, and each parallel lane's (lanes/<item>/, beside that lane's lock files).
        var home = Norm(Path.Combine(FuseraftPaths.GlobalRoot, "bots")).TrimEnd('/');
        if (path.Equals(home, cmp)) return true;
        if (!path.StartsWith(home + "/", cmp)) return false;
        var parts = path[(home.Length + 1)..].Split('/');
        if (parts.Length < 4 || parts[1] == ".personal") return true;
        return !(parts[2] == "worktree" || (parts[2] == "lanes" && parts.Length >= 5));
    }

    internal static BotApprovalRequest? ToRequest(JsonObject evt) => Str(evt, "kind") switch
    {
        "shell_command" => new BotApprovalRequest("shell_command", null, null, Str(evt, "command") ?? ""),
        "file_write"    => new BotApprovalRequest("file_write", Str(evt, "plugin"), Str(evt, "action"), Str(evt, "path") ?? ""),
        "tool_action"   => new BotApprovalRequest("tool_action", Str(evt, "plugin"), Str(evt, "action"), Str(evt, "detail") ?? ""),
        _               => null,
    };

    /// <summary>
    /// The message a wake starts with: what woke the bot, then everything that happened for it since
    /// its last wake (answers from its inbox, messages from its crew).
    /// </summary>
    internal (string Message, List<string> Inbox, List<string> Mail) ComposeWakeMessage(
        BotDefinition bot, BotStore store, BotWakeRequest request)
    {
        var local = TimeZoneInfo.ConvertTime(_now(), bot.TimeZone);
        var sb = new StringBuilder($"[wake {local:yyyy-MM-dd HH:mm}] Woken by {request.Trigger}.");
        if (!string.IsNullOrWhiteSpace(request.Message)) sb.Append("\n\n").Append(request.Message.Trim());

        var resolved = store.LoadInbox()
            .Where(i => i.Status != BotInboxStatus.Pending && !i.Delivered)
            .ToList();
        if (resolved.Count > 0)
        {
            sb.Append("\n\nFrom your inbox since your last wake:");
            foreach (var item in resolved)
            {
                sb.Append("\n- ").Append(item.Status switch
                {
                    BotInboxStatus.Approved => $"Approved{(item.Always ? " from now on" : " once")}: {item.Describe()}. You may do it now.",
                    BotInboxStatus.Denied   => $"Denied: {item.Describe()}.{(item.Answer is { Length: > 0 } why ? $" Reason: {why}" : "")} Don't try it another way.",
                    _                       => $"Answered: \"{item.Describe()}\" → {item.Answer}",
                });
            }
        }

        var mail = BotMail.Unread(store);
        if (mail.Count > 0)
        {
            sb.Append("\n\nMessages:");
            foreach (var (_, m) in mail)
                sb.Append($"\n- From {m.From} ({TimeZoneInfo.ConvertTime(m.SentAt, bot.TimeZone):MM-dd HH:mm}): {m.Text}");
        }

        return (sb.ToString(), [.. resolved.Select(i => i.Id)], [.. mail.Select(m => m.Path)]);
    }

    /// <summary>
    /// The bot's session, when it can be resumed in <paramref name="cwd"/>. A session that ran elsewhere (the bot
    /// moved to or from a worktree) would take the REPL back there, so the bot starts a new one; its notes carry over.
    /// </summary>
    internal static async Task<string?> ResumableSessionAsync(string? sessionId, string cwd, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        try
        {
            var snapshot = await ReplSessionSnapshot.LoadAsync(sessionId, ct);
            if (snapshot is null) return null;
            if (string.IsNullOrWhiteSpace(snapshot.Cwd)) return sessionId;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot.Cwd)),
                                 Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)), comparison) ? sessionId : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>
    /// The wake's own time limit, which stops while a team runs: a team run has a limit of its own
    /// (<c>budget.maxTeamMinutes</c>), and a wake that spent its minutes waiting on a team would have none left to read its report.
    /// </summary>
    internal sealed class WakeClock
    {
        private readonly CancellationTokenSource _timeout;
        private readonly Func<DateTimeOffset> _now;
        private TimeSpan _left;
        private DateTimeOffset _since;

        public WakeClock(CancellationTokenSource timeout, TimeSpan limit, Func<DateTimeOffset> now)
        {
            _timeout = timeout;
            _now     = now;
            _left    = limit;
            _since   = now();
            timeout.CancelAfter(limit);
        }

        public void Pause()
        {
            if (_timeout.IsCancellationRequested) return;
            _timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            _left -= _now() - _since;
        }

        public void Resume()
        {
            if (_timeout.IsCancellationRequested) return;
            _since = _now();
            if (_left <= TimeSpan.Zero) _timeout.Cancel();
            else _timeout.CancelAfter(_left);
        }
    }

    /// <summary>
    /// Runs the teams a wake asks for with <c>bot_run_team</c>: <c>fuseraft run --bridge</c> in the wake's workspace. Its
    /// approvals are answered by the bot's rules (<see cref="Decide"/>), its tokens count against the wake's budget, it
    /// has its own time limit, and its events are kept with the bot's run.
    /// </summary>
    internal sealed class TeamRunner(BotWaker waker, BotDefinition bot, BotStore store, BotRun run, string cwd,
        IReadOnlyDictionary<string, string?> env, WakeClock clock, CancellationToken ct)
    {
        /// <summary>How long a stopped team has to send its result before it's killed.</summary>
        internal static TimeSpan StopGrace { get; set; } = TimeSpan.FromSeconds(60);

        public async Task<string> RunAsync(string name, string task, string? resume = null, string? item = null)
        {
            resume = string.IsNullOrWhiteSpace(resume) ? null : resume.Trim();
            item   = string.IsNullOrWhiteSpace(item) ? null : item.Trim();
            if (item is not null)
            {
                if (new WorkItemStore(store.ProjectRoot).Get(item) is not { } found) return $"[ERROR] No work item '{item}'. The team didn't run.";
                item = found.Id;
            }
            if (Refusal(name, task, resume, out var team, out var earlier) is { } refused)
            {
                waker.Progress?.Invoke($"{bot.Name}: team run refused ({refused})");
                return $"[ERROR] {refused} The team didn't run.";
            }

            var index = run.TeamRuns.Count + 1;
            if (earlier is not null && string.IsNullOrWhiteSpace(task)) task = earlier.Task;
            var entry = new BotTeamRun { Team = team!.Name, Task = task, StartedAt = waker._now(), EventsPath = store.TeamEventsPath(run.Id, index), ResumedFrom = resume, Item = item ?? earlier?.Item };
            run.TeamRuns.Add(entry);
            store.AppendRun(run);
            BotAudit.Append(store, new BotAuditEntry { At = entry.StartedAt, Event = BotAuditEvents.TeamRun, RunId = run.Id, Where = "wake",
                                                       Detail = resume is null ? $"{team.Name}: {Shorten(task, 200)}" : $"{team.Name}: resume {resume}" });

            var dir = Path.GetDirectoryName(entry.EventsPath)!;
            Directory.CreateDirectory(dir);
            var taskPath = Path.Combine(dir, $"team-{index}-task.md");
            await File.WriteAllTextAsync(taskPath, task + "\n", CancellationToken.None);

            waker.Progress?.Invoke(resume is null ? $"{bot.Name}: running team {team.Name}" : $"{bot.Name}: resuming team {team.Name} ({resume})");
            clock.Pause();
            var routes = new List<GateRoute>();
            try
            {
                await PumpAsync(team, entry, resume is null ? ["--task-file", taskPath] : ["--resume", resume], routes);
            }
            finally
            {
                clock.Resume();
                entry.EndedAt = waker._now();
                WriteGateReport(team, entry, index, routes);
                store.AppendRun(run);
                BotAudit.Append(store, new BotAuditEntry { At = entry.EndedAt.Value, Event = BotAuditEvents.TeamRunEnd, RunId = run.Id, Where = "wake",
                                                           Detail = entry.Error is null ? $"{team.Name}: {entry.Outcome}" : $"{team.Name}: {entry.Outcome}: {entry.Error}" });
                waker.Progress?.Invoke($"{bot.Name}: team {team.Name} {entry.Outcome}");
            }
            return Report(team, entry);
        }

        // Why the team may not run, or null. The bot file and team files are read again: one changed since the wake
        // started (by the bot, say) isn't what the person enabled.
        private string? Refusal(string name, string task, string? resume, out BotTeam? team, out BotTeamRun? earlier)
        {
            team = null;
            earlier = null;
            if (resume is null && string.IsNullOrWhiteSpace(task)) return "The task is empty.";
            for (var i = 0; i + 1 < waker.ReplArgs.Count; i++)
                if (waker.ReplArgs[i] == "--sandbox" && waker.ReplArgs[i + 1].Equals("container", StringComparison.OrdinalIgnoreCase))
                    return "This wake runs its shell in a container (--sandbox container), and a team run can't yet: it would run outside it.";

            BotDefinition now;
            try { now = BotDefinitionLoader.Find(store.ProjectRoot, bot.Name); }
            catch (InvalidOperationException ex) { return $"Your bot file no longer loads: {ex.Message}"; }
            if (now.Fingerprint() != bot.Fingerprint() || NotEnabledReason(now, store) is not null)
                return "Your bot file or one of your team files changed during this wake, so it isn't what was enabled. A person has to enable you again.";

            team = now.FindTeam(name);
            if (team is null) return $"No team named '{name}'. Your teams: {string.Join(", ", now.Teams.Select(t => t.Name))}.";
            if (resume is not null)
            {
                var teamName = team.Name;
                earlier = store.LoadRuns().Where(r => r.Id != run.Id).Append(run)
                    .SelectMany(r => r.TeamRuns).LastOrDefault(t => t.SessionId == resume && t.Team == teamName);
                if (earlier is null) return $"'{resume}' isn't the session of one of your {teamName} team runs.";
                if (earlier.Outcome == BotOutcomes.Complete) return $"The {teamName} run {resume} already completed; start a new one with a task.";
                if (earlier.Outcome == BotOutcomes.Running) return $"The {teamName} run {resume} is still running.";
            }
            if (waker._wakeTokens >= waker._tokenAllowance) return "This wake has used its token budget.";
            return null;
        }

        /// <summary>
        /// Writes what the run proved to <c>.fuseraft/reports/</c> in the workspace, where the bot commits it with its change,
        /// and links it to the run's work item. A run resumed from an earlier one carries the earlier one's handoffs on.
        /// </summary>
        private void WriteGateReport(BotTeam team, BotTeamRun entry, int index, List<GateRoute> routes)
        {
            try
            {
                var name = GateReport.FileName(entry.Item, bot.Name, run.Id, index);
                var path = Path.Combine(cwd, GateReport.Folder, name);
                var earlier = entry.ResumedFrom is not null && File.Exists(path) ? GateReport.Parse(File.ReadAllText(path)) : null;
                var all = (earlier?.Routes ?? []).Concat(routes).ToList();
                var end = all.LastOrDefault(r => r.Passed && r.To == "end");
                var report = new GateReport
                {
                    Item       = entry.Item,
                    Bot        = bot.Name,
                    Team       = team.Name,
                    TeamDigest = team.Digest,
                    Task       = entry.Task,
                    Session    = entry.SessionId,
                    Outcome    = entry.Outcome,
                    Error      = entry.Error,
                    StartedAt  = earlier?.StartedAt ?? entry.StartedAt,
                    EndedAt    = entry.EndedAt,
                    Turns      = (earlier?.Turns ?? 0) + entry.Turns,
                    Tokens     = (earlier?.Tokens ?? 0) + entry.InputTokens + entry.OutputTokens,
                    FinishedBy = end?.From,
                    FinalGates = end?.Gates ?? [],
                    Routes     = all,
                    Fuseraft   = typeof(BotWaker).Assembly.GetName().Version?.ToString(3),
                };
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                BotStore.WriteAtomic(path, report.ToJson());
                entry.GateReport = $"{GateReport.Folder}/{name}";
                if (entry.Item is { } item)
                {
                    var rel = entry.GateReport;
                    new WorkItemStore(store.ProjectRoot).Touch(items =>
                    {
                        if (items.FirstOrDefault(i => i.Id == item) is not { } it) return;
                        if (!it.Reports.Contains(rel)) it.Reports.Add(rel);
                        it.History.Add(new WorkEvent { At = waker._now(), By = $"bot:{bot.Name}", State = it.State, Station = it.Station,
                                                       Note = $"team {team.Name} {report.Summary()} ({rel})", Run = run.Id });
                    });
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                waker.Progress?.Invoke($"{bot.Name}: the gate report couldn't be written ({ex.Message})");
            }
        }

        private async Task PumpAsync(BotTeam team, BotTeamRun entry, IReadOnlyList<string> start, List<GateRoute> routes)
        {
            var args = new List<string> { "run", "--bridge", "-c", team.Path, "--work-dir", cwd };
            args.AddRange(start);
            await using var child = waker._launch(args, cwd, env);
            await using var events = new StreamWriter(entry.EventsPath!, append: false) { AutoFlush = true };

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(waker.TeamLimit ?? TimeSpan.FromMinutes(bot.Budget.MaxTeamMinutes));
            string? stopped = null;
            long counted = 0;
            using var grace = new CancellationTokenSource();
            var token = limit.Token;

            // Interrupted, a team run saves its checkpoint and sends its result; one that doesn't in time is killed.
            async Task StopAsync(string why)
            {
                if (stopped is not null) return;
                stopped = why;
                try { await child.WriteLineAsync("""{"type":"interrupt"}"""); } catch (Exception) { }
                grace.CancelAfter(StopGrace);
                token = grace.Token;
            }

            void Count(long input, long output)
            {
                entry.InputTokens += input;
                entry.OutputTokens += output;
                run.InputTokens  += input;
                run.OutputTokens += output;
                counted += input + output;
                waker._wakeTokens = run.InputTokens + run.OutputTokens;
            }

            async Task StopIfOverAsync()
            {
                if (waker._wakeTokens < waker._tokenAllowance) return;
                waker._overBudget = true;
                await StopAsync(BotOutcomes.OverBudget);
            }

            var sawResult = false;
            var sawUsage  = false;
            while (true)
            {
                string? line;
                try { line = await child.ReadLineAsync().WaitAsync(token); }
                catch (OperationCanceledException)
                {
                    if (stopped is not null) break;
                    await StopAsync(ct.IsCancellationRequested ? BotOutcomes.Interrupted : BotOutcomes.TimedOut);
                    continue;
                }
                if (line is null) break;

                JsonObject? evt;
                try { evt = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { evt = null; }
                if (evt is null) continue;

                switch (Str(evt, "type"))
                {
                    case "ready":
                        entry.SessionId = Str(evt, "sessionId");
                        // Written as it goes, so bot log shows a long team run's session and progress before it ends.
                        store.AppendRun(run);
                        break;
                    case "approval_request":
                        var answer = waker.Decide(bot, store, run, evt, where: $"team {team.Name}", denied: entry.Denied);
                        await child.WriteLineAsync(JsonSerializer.Serialize(answer));
                        // The diff is in the files the run changed; the log keeps what was asked and the answer.
                        evt.Remove("oldContent");
                        evt.Remove("newContent");
                        evt["approved"] = JsonSerializer.SerializeToNode(answer)?["approved"]?.DeepClone();
                        break;
                    case "question":
                        await child.WriteLineAsync("""{"type":"question_response","answer":null}""");
                        break;
                    case "route":
                        routes.Add(new GateRoute
                        {
                            From       = Str(evt, "from") ?? "",
                            To         = Str(evt, "to") ?? "",
                            Gates      = evt["gates"] is JsonArray g ? [.. g.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0)] : [],
                            Passed     = evt["passed"] is JsonValue p && p.TryGetValue<bool>(out var passed) && passed,
                            FailedGate = Str(evt, "failedGate"),
                            Error      = Str(evt, "error"),
                            Attempt    = (int)Long(evt, "attempt"),
                        });
                        break;
                    case "usage":
                        // Per model call (since 1.53.0), so the budget holds inside one long turn; agent_message is the fallback.
                        sawUsage = true;
                        Count(Long(evt, "inputTokens"), Long(evt, "outputTokens"));
                        await StopIfOverAsync();
                        break;
                    case "agent_message" when evt["message"] is JsonObject m:
                        var turnEnded = Str(m, "agentName") is { } agent && agent != "Orchestrator";
                        if (turnEnded)
                        {
                            entry.Turns++;
                            entry.Agent = Str(m, "agentName");
                            if (Str(m, "content") is { Length: > 0 } content) entry.Report = content.Trim();
                        }
                        if (!sawUsage)
                        {
                            Count(Long(m, "inputTokens"), Long(m, "outputTokens"));
                            await StopIfOverAsync();
                        }
                        if (turnEnded) store.AppendRun(run);
                        break;
                    case "result":
                        sawResult = true;
                        entry.SessionId ??= Str(evt, "sessionId");
                        var total = Long(evt, "inputTokens") + Long(evt, "outputTokens");
                        if (total > counted)
                            Count(Math.Max(0, Long(evt, "inputTokens") - entry.InputTokens), Math.Max(0, Long(evt, "outputTokens") - entry.OutputTokens));
                        entry.Outcome = evt["succeeded"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok ? BotOutcomes.Complete : BotOutcomes.Failed;
                        if (entry.Outcome == BotOutcomes.Failed) entry.Error = Str(evt, "errorMessage") ?? "the team run failed";
                        break;
                }
                await events.WriteLineAsync(evt.ToJsonString());
                if (sawResult) break;
            }

            await child.CloseAsync(TimeSpan.FromSeconds(15));
            if (stopped is not null)
            {
                entry.Outcome = stopped;
                entry.Error = stopped switch
                {
                    BotOutcomes.OverBudget => $"Stopped at {waker._wakeTokens:N0} tokens: the wake's budget was {waker._tokenAllowance:N0}.",
                    BotOutcomes.TimedOut   => $"Stopped after {bot.Budget.MaxTeamMinutes} minutes (budget.maxTeamMinutes).",
                    _                      => "The wake was stopped.",
                };
            }
            else if (!sawResult)
            {
                entry.Outcome = BotOutcomes.Failed;
                entry.Error ??= "the team run exited without a result";
            }
        }

        private static string Report(BotTeam team, BotTeamRun entry)
        {
            var sb = new StringBuilder($"Team {team.Name}: {entry.Outcome}");
            sb.Append($" after {entry.Turns} turn{(entry.Turns == 1 ? "" : "s")}, {entry.InputTokens + entry.OutputTokens:N0} tokens.");
            if (entry.Error is { } error) sb.Append($"\n{error}");
            if (entry.SessionId is { } sid)
            {
                sb.Append($"\nSession {sid}.");
                if (entry.Outcome is BotOutcomes.TimedOut or BotOutcomes.OverBudget or BotOutcomes.Interrupted or BotOutcomes.Failed)
                    sb.Append($" To continue it from its checkpoint rather than start over, call bot_run_team with team \"{team.Name}\" and resume \"{sid}\".");
            }
            if (entry.Denied.Count > 0)
            {
                sb.Append("\nDenied by your approvals (in your inbox where a person can approve them; don't run the team again to get around them):");
                foreach (var d in entry.Denied.Distinct()) sb.Append("\n- ").Append(d);
            }
            if (entry.GateReport is { } gates)
                sb.Append($"\nGate report: {gates}. Commit it with the change, so whoever reviews it sees which gates passed.");
            if (entry.Report is { } last) sb.Append("\n\nThe team's last message:\n").Append(Shorten(last, 4_000));
            return sb.ToString();
        }

        private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
    }

    private static async Task<string?> ReadAsync(IReplProcess repl, CancellationToken ct) =>
        await repl.ReadLineAsync().WaitAsync(ct);

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long Long(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;

    private static double? Double(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
}
