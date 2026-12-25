using System.Text.Json;
using System.Text.Json.Nodes;
using fuseraft.Cli.Bots;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class BotWakerTests : IDisposable
{
    private readonly BotTestHome _home = new();

    public void Dispose() => _home.Dispose();

    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A REPL that answers the wake's /goal with <paramref name="onGoal"/>, and approval responses with <paramref name="onApproval"/>.</summary>
    private static FakeRepl Repl(Func<IEnumerable<object>> onGoal, Func<JsonObject, IEnumerable<object>>? onApproval = null)
    {
        var repl = new FakeRepl("sess0001");
        repl.OnLine = line => (string?)line["type"] switch
        {
            "user_input"        => onGoal(),
            "approval_response" => onApproval?.Invoke(line) ?? [],
            _                   => [],
        };
        return repl;
    }

    private static IEnumerable<object> Finish(string end = "Complete", string reply = "Done.", double score = 0.95, string missing = "") =>
    [
        new { type = "turn_start" },
        new { type = "token", text = "Narration before a tool. " },
        new { type = "tool_call", id = "t1", name = "read_file", summary = "README.md" },
        new { type = "token", text = reply },
        new { type = "message_end", turnIndex = 1, toolCalls = Array.Empty<object>(), inputTokens = 100, outputTokens = 20 },
        new { type = "goal_audit", iteration = 1, max = 5, score, complete = end == "Complete", blocked = end == "Blocked", missing },
        new { type = "goal_end", objective = "x", end, audits = 1, score, missing },
        new { type = "status" },
    ];

    private (BotWaker Waker, List<(IReadOnlyList<string> Args, string Cwd, IReadOnlyDictionary<string, string?> Env)> Launches) Waker(FakeRepl repl)
    {
        var launches = new List<(IReadOnlyList<string>, string, IReadOnlyDictionary<string, string?>)>();
        var waker = new BotWaker((args, cwd, env) => { launches.Add((args, cwd, env)); return repl; }, () => Now);
        return (waker, launches);
    }

    private Task<BotRun?> Wake(BotWaker waker, BotDefinition bot, string? message = null) =>
        waker.WakeAsync(bot, _home.Store(bot.Name), new BotWakeRequest("manual", message), CancellationToken.None,
            () => Task.FromResult(_home.Project));

    [Fact]
    public void Wakes_side_by_side_are_each_charged_only_for_the_items_they_changed()
    {
        var store = _home.Store("builder");
        var a = new WorkItemStore(_home.Project) { RunId = "run-a" };
        var b = new WorkItemStore(_home.Project) { RunId = "run-b" };
        var one = a.Add("One", "builder", "person:sam");
        var two = a.Add("Two", "builder", "person:sam");
        WorkFlow.Take(a, one.Id, "builder");
        WorkFlow.Take(b, two.Id, "builder");

        var runA = new BotRun { Id = "run-a", StartedAt = Now.AddMinutes(-5), InputTokens = 1_000 };
        var runB = new BotRun { Id = "run-b", StartedAt = Now.AddMinutes(-5), InputTokens = 300 };
        BotWaker.AttributeToItems(store, runA);
        BotWaker.AttributeToItems(store, runB);

        Assert.Equal([one.Id, two.Id], runA.Items);
        Assert.Equal([two.Id], runB.Items);
        Assert.Equal((500, 800), (a.Get(one.Id)!.Tokens, a.Get(two.Id)!.Tokens));
    }

    [Fact]
    public async Task A_lane_wake_takes_its_items_lock_and_starts_a_conversation_of_its_own()
    {
        var bot   = _home.Bot("tidy");
        var store = _home.Store("tidy");
        store.UpdateState(st => st.SessionId = "oldsess1");
        var (waker, launches) = Waker(Repl(() => Finish()));
        waker = new BotWaker((args, cwd, env) => { launches.Add((args, cwd, env)); return Repl(() => Finish()); }, () => Now) { Lane = "w123456" };

        using (store.TryAcquireWakeLock("a chat"))
        {
            var run = await Wake(waker, bot);
            Assert.Equal("w123456", run!.Lane);
        }
        var (args, _, env) = Assert.Single(launches);
        Assert.DoesNotContain("--resume", args);
        Assert.Equal("w123456", env["FUSERAFT_BOT_LANE"]);

        using var held = store.TryAcquireLaneLock("w123456", "a wake");
        Assert.Equal(["w123456"], store.BusyLanes());
        Assert.Null(await Wake(waker, bot));
        Assert.Contains("already working on w123456", waker.Skipped);
    }

    [Fact]
    public async Task A_complete_wake_is_logged_with_its_last_reply()
    {
        var bot  = _home.Bot("tidy", "budget: { maxAudits: 3 }");
        var repl = Repl(() => Finish());
        var (waker, launches) = Waker(repl);

        var run = await Wake(waker, bot, "Tidy the README");

        Assert.NotNull(run);
        Assert.Equal(BotOutcomes.Complete, run.Outcome);
        Assert.Equal("Done.", run.Report);
        Assert.Equal("sess0001", run.SessionId);
        Assert.Equal(1, run.ToolCalls);
        Assert.Equal(120, run.InputTokens + run.OutputTokens);

        var (args, cwd, env) = Assert.Single(launches);
        Assert.Equal(["repl", "--vscode", "--no-banner", "--bot", "tidy"], args.Take(5));
        Assert.Equal(_home.Project, cwd);
        Assert.Equal(run.Id, env["FUSERAFT_BOT_RUN"]);

        var input = (string)repl.Written.Single(w => (string?)w["type"] == "user_input")["text"]!;
        Assert.StartsWith("/goal --max 3 [wake ", input);
        Assert.Contains("Tidy the README", input);
        Assert.True(repl.Closed);
        Assert.Equal(run.Id, Assert.Single(_home.Store("tidy").LoadRuns()).Id);
    }

    [Fact]
    public async Task Approvals_follow_the_allow_list_and_the_rest_go_to_the_inbox()
    {
        var bot  = _home.Bot("tidy", "approvals: { allow: [write_file, 'shell: dotnet test'] }");
        var asks = new Queue<object>(
        [
            new { type = "approval_request", kind = "file_write", plugin = "FileSystem", action = "write_file", path = "README.md", oldContent = "", newContent = "x" },
            new { type = "approval_request", kind = "shell_command", command = "dotnet test --no-build" },
            new { type = "approval_request", kind = "shell_command", command = "git push origin main" },
            new { type = "approval_request", kind = "route_approval", keyword = "x", sourceAgent = "a", targetAgent = "b" },
        ]);
        var repl = Repl(() => [asks.Dequeue()], _ => asks.Count > 0 ? [asks.Dequeue()] : Finish());
        var (waker, _) = Waker(repl);

        var run = await Wake(waker, bot);

        var answers = repl.Written.Where(w => (string?)w["type"] == "approval_response").Select(w => (bool)w["approved"]!).ToList();
        Assert.Equal([true, true, false, false], answers);
        Assert.Equal(2, run!.Denied.Count);
        var item = Assert.Single(_home.Store("tidy").LoadInbox());
        Assert.Equal("git push origin main", item.Request!.Subject);
        Assert.Equal(run.Id, item.RunId);
    }

    [Fact]
    public async Task A_once_grant_is_used_up()
    {
        var bot     = _home.Bot("tidy");
        var request = new BotApprovalRequest("shell_command", null, null, "make deploy");
        _home.Store("tidy").UpdateState(s => s.OnceGrants.Add(request));
        var asks = new Queue<object>(
        [
            new { type = "approval_request", kind = "shell_command", command = "make deploy" },
            new { type = "approval_request", kind = "shell_command", command = "make deploy" },
        ]);
        var repl = Repl(() => [asks.Dequeue()], _ => asks.Count > 0 ? [asks.Dequeue()] : Finish());

        await Wake(Waker(repl).Waker, bot);

        var answers = repl.Written.Where(w => (string?)w["type"] == "approval_response").Select(w => (bool)w["approved"]!).ToList();
        Assert.Equal([true, false], answers);
        Assert.Empty(_home.Store("tidy").LoadState().OnceGrants);
    }

    [Fact]
    public async Task A_blocked_wake_leaves_its_question_in_the_inbox()
    {
        var bot = _home.Bot("tidy");
        var run = await Wake(Waker(Repl(() => Finish("Blocked", missing: "Which branch should I target?"))).Waker, bot);

        Assert.Equal(BotOutcomes.Blocked, run!.Outcome);
        var item = Assert.Single(_home.Store("tidy").LoadInbox());
        Assert.Equal("Which branch should I target?", item.Question);
    }

    [Fact]
    public async Task Inbox_answers_and_mail_are_given_to_the_next_wake_once()
    {
        var bot   = _home.Bot("tidy");
        var store = _home.Store("tidy");
        store.AddToInbox(new BotInboxItem { Kind = BotInboxKinds.Question, Question = "Which branch?" });
        store.UpdateInbox(items => { items[0].Status = BotInboxStatus.Answered; items[0].Answer = "release"; return 0; });
        BotMail.Send(store, "medic", "CI is red on main");

        var first = Repl(() => Finish());
        await Wake(Waker(first).Waker, bot);
        var input = (string)first.Written.Single(w => (string?)w["type"] == "user_input")["text"]!;
        Assert.Contains("\"Which branch?\" → release", input);
        Assert.Contains("From medic", input);
        Assert.Contains("CI is red on main", input);

        var second = Repl(() => Finish());
        await Wake(Waker(second).Waker, bot);
        var again = (string)second.Written.Single(w => (string?)w["type"] == "user_input")["text"]!;
        Assert.DoesNotContain("Which branch?", again);
        Assert.DoesNotContain("CI is red", again);
    }

    [Fact]
    public async Task A_paused_busy_or_spent_bot_does_not_wake()
    {
        var bot   = _home.Bot("tidy", "budget: { maxWakesPerDay: 1 }");
        var store = _home.Store("tidy");

        store.UpdateState(s => s.Paused = true);
        var (paused, launches) = Waker(Repl(() => Finish()));
        Assert.Null(await Wake(paused, bot));
        Assert.Contains("paused", paused.Skipped);
        store.UpdateState(s => s.Paused = false);

        using (store.TryAcquireWakeLock("a chat"))
        {
            var busy = Waker(Repl(() => Finish())).Waker;
            Assert.Null(await Wake(busy, bot));
            Assert.Contains("busy", busy.Skipped);
        }

        Assert.NotNull(await Wake(Waker(Repl(() => Finish())).Waker, bot));
        var spent = Waker(Repl(() => Finish())).Waker;
        Assert.Null(await Wake(spent, bot));
        Assert.Contains("maxWakesPerDay", spent.Skipped);
        Assert.Empty(launches);
    }

    [Fact]
    public async Task A_repl_that_exits_early_fails_the_wake_with_its_error()
    {
        var bot  = _home.Bot("tidy");
        var repl = new FakeRepl(start: false);
        repl.Emit(new { type = "error", text = "fuseraft is not configured." });
        repl.Exit();

        var run = await Wake(Waker(repl).Waker, bot);

        Assert.Equal(BotOutcomes.Failed, run!.Outcome);
        Assert.Contains("not configured", run.Error);
    }

    [Fact]
    public async Task A_wake_that_ends_without_a_verdict_fails()
    {
        var bot = _home.Bot("tidy");
        var run = await Wake(Waker(Repl(() => [new { type = "error", text = "--max must be" }, new { type = "status" }])).Waker, bot);
        Assert.Equal(BotOutcomes.Failed, run!.Outcome);
        Assert.Contains("--max must be", run.Error);
    }

    [Fact]
    public async Task A_workspace_that_cannot_be_made_fails_the_wake()
    {
        var bot   = _home.Bot("tidy");
        var waker = Waker(Repl(() => Finish())).Waker;
        var run = await waker.WakeAsync(bot, _home.Store("tidy"), new BotWakeRequest("manual"), CancellationToken.None,
            () => throw new InvalidOperationException("needs a git repository"));
        Assert.Equal(BotOutcomes.Failed, run!.Outcome);
        Assert.Contains("git repository", run.Error);
    }

    [Fact]
    public async Task A_bot_that_isnt_enabled_or_has_changed_doesnt_wake()
    {
        var bot   = _home.Bot("tidy", enable: false);
        var (waker, launches) = Waker(Repl(() => Finish()));

        Assert.Null(await Wake(waker, bot));
        Assert.Contains("isn't enabled here", waker.Skipped);

        _home.Store("tidy").Enable(bot, Now, "tester");
        var wider = _home.Bot("tidy", "approvals: { allow: [shell] }", enable: false);
        Assert.Null(await Wake(waker, wider));
        Assert.Contains("changed since it was enabled", waker.Skipped);
        Assert.Empty(launches);
        Assert.Empty(_home.Store("tidy").LoadRuns());
    }

    [Fact]
    public async Task A_wake_over_its_token_budget_is_stopped_and_counted()
    {
        var bot  = _home.Bot("tidy", "budget: { maxTokens: 10000, maxTokensPerDay: 12000 }");
        var repl = new FakeRepl("sess0001");
        repl.OnLine = line => (string?)line["type"] switch
        {
            "user_input" =>
            [
                new { type = "turn_start" },
                new { type = "usage", inputTokens = 6000, outputTokens = 100, cachedInputTokens = 0 },
                new { type = "usage", inputTokens = 6500, outputTokens = 100, cachedInputTokens = 0 },
            ],
            "interrupt" =>
            [
                new { type = "message_end", turnIndex = 1, toolCalls = Array.Empty<object>(), inputTokens = 12500, outputTokens = 200 },
                new { type = "goal_end", objective = "x", end = "Interrupted", audits = 0 },
                new { type = "status" },
            ],
            _ => [],
        };
        var (waker, _) = Waker(repl);

        var run = await Wake(waker, bot);

        Assert.Equal(BotOutcomes.OverBudget, run!.Outcome);
        Assert.Contains("10,000", run.Error);
        Assert.Single(repl.Written, w => (string?)w["type"] == "interrupt");
        Assert.Equal(12_700, _home.Store("tidy").LoadState().TokensToday);

        Assert.Null(await Wake(Waker(Repl(() => Finish())).Waker, bot));
    }

    [Theory]
    [InlineData("file_write", "write_file", ".fuseraft/bots/tidy.md")]
    [InlineData("file_write", "write_file", "/work/project/.fuseraft/bots/other.md")]
    [InlineData("file_write", "write_file", ".git/hooks/pre-commit")]
    [InlineData("file_write", "patch_file", "C:\\work\\project\\.git\\config")]
    [InlineData("tool_action", "delete_file", ".fuseraft/bots/tidy.md")]
    public void No_rule_allows_writing_a_bot_file_or_into_git(string kind, string action, string path)
    {
        var bot     = _home.Bot("tidy", "approvals: { allow: [write_file, patch_file, delete_file, FileSystem] }");
        var evt     = new JsonObject { ["type"] = "approval_request", ["kind"] = kind, ["plugin"] = "FileSystem", ["action"] = action,
                                       [kind == "file_write" ? "path" : "detail"] = path };
        var waker   = Waker(Repl(() => Finish())).Waker;

        var answer = System.Text.Json.JsonSerializer.SerializeToNode(waker.Decide(bot, _home.Store("tidy"), new BotRun(), evt))!;

        Assert.False((bool)answer["approved"]!);
        Assert.Single(_home.Store("tidy").LoadInbox());
    }

    [Fact]
    public void A_refused_call_is_logged_with_its_rule_and_never_reaches_the_inbox()
    {
        var bot = _home.Bot("tidy", "approvals: { allow: [shell], deny: ['shell: terraform destroy'] }");
        var evt = new JsonObject { ["type"] = "approval_request", ["kind"] = "shell_command", ["command"] = "terraform destroy" };
        var run = new BotRun();

        var answer = System.Text.Json.JsonSerializer.SerializeToNode(Waker(Repl(() => Finish())).Waker.Decide(bot, _home.Store("tidy"), run, evt))!;

        Assert.False((bool)answer["approved"]!);
        Assert.Empty(_home.Store("tidy").LoadInbox());
        Assert.Contains("refused: deny: shell: terraform destroy", Assert.Single(run.Denied));
        var logged = BotAudit.Read(_home.Store("tidy")).Last();
        Assert.Equal((BotAuditEvents.Refused, "deny: shell: terraform destroy", "terraform destroy"), (logged.Event, logged.Rule, logged.Request!.Subject));
    }

    [Fact]
    public void An_asked_call_goes_to_the_inbox_with_its_rule_in_the_log()
    {
        var bot = _home.Bot("tidy", "approvals: { allow: [shell], ask: ['shell: gh release'] }");
        var evt = new JsonObject { ["type"] = "approval_request", ["kind"] = "shell_command", ["command"] = "gh release create v2" };
        var run = new BotRun();

        var answer = System.Text.Json.JsonSerializer.SerializeToNode(Waker(Repl(() => Finish())).Waker.Decide(bot, _home.Store("tidy"), run, evt))!;

        Assert.False((bool)answer["approved"]!);
        Assert.Single(_home.Store("tidy").LoadInbox());
        Assert.Contains("ask: shell: gh release", Assert.Single(run.Denied));
        Assert.Equal((BotAuditEvents.Asked, "ask: shell: gh release"), (BotAudit.Read(_home.Store("tidy")).Last().Event, BotAudit.Read(_home.Store("tidy")).Last().Rule));
    }

    [Fact]
    public void Writing_elsewhere_is_still_allowed()
    {
        var bot = _home.Bot("tidy", "approvals: { allow: [write_file] }");
        var evt = new JsonObject { ["type"] = "approval_request", ["kind"] = "file_write", ["plugin"] = "FileSystem", ["action"] = "write_file",
                                   ["path"] = "docs/.gitignore-notes.md" };

        var answer = System.Text.Json.JsonSerializer.SerializeToNode(Waker(Repl(() => Finish())).Waker.Decide(bot, _home.Store("tidy"), new BotRun(), evt))!;

        Assert.True((bool)answer["approved"]!);
        Assert.Equal((BotAuditEvents.Allowed, "allow: write_file"), (BotAudit.Read(_home.Store("tidy")).Last().Event, BotAudit.Read(_home.Store("tidy")).Last().Rule));
    }

    [Theory]
    [InlineData("state.json", true)]
    [InlineData(".personal/helper.md", true)]
    [InlineData("mail/1.json", true)]
    [InlineData("worktree/src/app.cs", false)]
    [InlineData("lanes/w1a2b3c/src/app.js", false)]
    [InlineData("lanes/w1a2b3c.lock", true)]
    [InlineData("lanes/w1a2b3c.holder", true)]
    public void Bots_state_in_the_fuseraft_home_is_protected_but_a_worktree_is_work(string underBot, bool isProtected)
    {
        var store = _home.Store("tidy");
        var path  = underBot.StartsWith(".personal", StringComparison.Ordinal)
            ? Path.Combine(Path.GetDirectoryName(store.Root)!, underBot)
            : Path.Combine(store.Root, underBot);

        Assert.Equal(isProtected, BotWaker.Protected(new BotApprovalRequest("file_write", "FileSystem", "write_file", path)));
    }

    [Fact]
    public void A_bot_cant_write_the_global_config_or_the_project_settings_youve_approved()
    {
        Assert.True(BotWaker.Protected(new BotApprovalRequest("file_write", "FileSystem", "write_file", fuseraft.Core.FuseraftPaths.GlobalConfig)));
        Assert.True(BotWaker.Protected(new BotApprovalRequest("file_write", "FileSystem", "write_file", fuseraft.Infrastructure.ProjectApprovals.FilePath)));
    }

    [Fact]
    public void A_bots_commits_name_it_and_it_commits_where_git_has_no_identity()
    {
        var withIdentity = BotWaker.GitIdentity("medic", hasIdentity: true);
        Assert.Equal("medic (fuseraft bot)", withIdentity["GIT_AUTHOR_NAME"]);
        Assert.Equal("medic@bots.fuseraft.invalid", withIdentity["GIT_AUTHOR_EMAIL"]);
        Assert.False(withIdentity.ContainsKey("GIT_COMMITTER_EMAIL"));

        var without = BotWaker.GitIdentity("medic", hasIdentity: false);
        Assert.Equal("medic@bots.fuseraft.invalid", without["GIT_COMMITTER_EMAIL"]);
    }

    // A bot with a team, and the team file it runs.
    private (BotDefinition Bot, string TeamPath) TeamBot(string extra = "")
    {
        var teamPath = Path.Combine(_home.Project, ".fuseraft", "config", "swe.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(teamPath)!);
        if (!File.Exists(teamPath)) File.WriteAllText(teamPath, "team:\n  agents:\n    Builder: agents/builder.md\n");
        return (_home.Bot("builder", "teams: [.fuseraft/config/swe.yaml]\n" + extra), teamPath);
    }

    /// <summary>The bot asks for one team run, then finishes its goal once the team has reported back.</summary>
    private static FakeRepl TeamRepl(string team = "swe", string task = "Add a --verbose flag")
    {
        var repl = new FakeRepl("sess0001");
        repl.OnLine = line => (string?)line["type"] switch
        {
            "user_input"        => [new { type = "team_run_request", team, task }],
            "team_run_response" => Finish(),
            _                   => [],
        };
        return repl;
    }

    /// <summary>A <c>fuseraft run --bridge</c> child: sends <paramref name="events"/>, then answers approvals with <paramref name="onApproval"/>.</summary>
    private static FakeRepl TeamChild(IEnumerable<object> events, Func<JsonObject, IEnumerable<object>>? onApproval = null, Func<JsonObject, IEnumerable<object>>? onInterrupt = null)
    {
        var child = new FakeRepl(start: false);
        child.OnLine = line => (string?)line["type"] switch
        {
            "approval_response" => onApproval?.Invoke(line) ?? [],
            "interrupt"         => onInterrupt?.Invoke(line) ?? [],
            _                   => [],
        };
        foreach (var e in events) child.Emit(e);
        return child;
    }

    private static object AgentTurn(string agent, string content, int input, int output) =>
        new { type = "agent_message", message = new { agentName = agent, role = "assistant", content, turnIndex = 1, inputTokens = input, outputTokens = output, toolCalls = Array.Empty<object>() }, elapsedMs = 10 };

    private (BotWaker Waker, List<IReadOnlyList<string>> Launches) TeamWaker(FakeRepl repl, FakeRepl child, IReadOnlyList<string>? replArgs = null, TimeSpan? teamLimit = null)
    {
        var launches = new List<IReadOnlyList<string>>();
        var waker = new BotWaker((args, _, _) => { launches.Add(args); return args[0] == "run" ? child : repl; }, () => Now)
        {
            ReplArgs = replArgs ?? [], TeamLimit = teamLimit,
        };
        return (waker, launches);
    }

    [Fact]
    public async Task A_team_run_is_held_to_the_bots_approvals_and_kept_with_its_run()
    {
        var (bot, teamPath) = TeamBot("approvals: { allow: ['shell: dotnet test'] }");
        var repl  = TeamRepl();
        var asks  = new Queue<object>([new { type = "approval_request", kind = "shell_command", command = "git push origin main" }]);
        var child = TeamChild(
            [
                new { type = "ready", protocolVersion = 1, sessionId = "team0001", task = "x", config = teamPath, resumed = false, agents = new[] { "Builder" } },
                new { type = "approval_request", kind = "shell_command", command = "dotnet test" },
            ],
            _ => asks.Count > 0 ? [asks.Dequeue()] :
            [
                AgentTurn("Builder", "Added the flag; tests pass.", 1_000, 200),
                AgentTurn("Orchestrator", "[correction]", 0, 0),
                new { type = "result", sessionId = "team0001", succeeded = true, turns = 1, inputTokens = 1_500, outputTokens = 300 },
            ]);
        var (waker, launches) = TeamWaker(repl, child);

        var run = await Wake(waker, bot);

        Assert.Equal(BotOutcomes.Complete, run!.Outcome);
        Assert.Equal(["run", "--bridge", "-c", teamPath, "--work-dir", _home.Project, "--task-file"], launches[1].Take(7));
        Assert.Equal("Add a --verbose flag\n", File.ReadAllText(launches[1][7]));

        Assert.Equal([true, false], child.Written.Where(w => (string?)w["type"] == "approval_response").Select(w => (bool)w["approved"]!));
        Assert.Equal("git push origin main", Assert.Single(_home.Store("builder").LoadInbox()).Request!.Subject);

        var team = Assert.Single(run.TeamRuns);
        Assert.Equal(("swe", BotOutcomes.Complete, "team0001", 1), (team.Team, team.Outcome, team.SessionId, team.Turns));
        Assert.Equal(1_800, team.InputTokens + team.OutputTokens);
        Assert.Equal(1_800 + 120, run.InputTokens + run.OutputTokens);
        Assert.Contains("team swe", Assert.Single(team.Denied));
        Assert.Equal("Added the flag; tests pass.", team.Report);
        Assert.Equal(6, File.ReadAllLines(team.EventsPath!).Length);
        Assert.DoesNotContain("oldContent", File.ReadAllText(team.EventsPath!));

        var text = (string)repl.Written.Single(w => (string?)w["type"] == "team_run_response")["text"]!;
        Assert.Contains("Team swe: complete after 1 turn, 1,800 tokens.", text);
        Assert.Contains("git push origin main", text);
        Assert.Contains("Added the flag; tests pass.", text);
        Assert.True(child.Closed);

        var audit = BotAudit.Read(_home.Store("builder")).Select(e => e.Event).ToList();
        Assert.Contains(BotAuditEvents.TeamRun, audit);
        Assert.Contains(BotAuditEvents.TeamRunEnd, audit);
    }

    [Fact]
    public async Task A_team_run_for_a_work_item_writes_a_gate_report_into_the_workspace_and_links_it()
    {
        var (bot, _) = TeamBot();
        var items = new WorkItemStore(_home.Project);
        var item  = items.Add("Add a --verbose flag", "builder", "person:sam");
        var repl  = new FakeRepl("sess0001");
        repl.OnLine = line => (string?)line["type"] switch
        {
            "user_input"        => [new { type = "team_run_request", team = "swe", task = "Add the flag", item = item.Id }],
            "team_run_response" => Finish(),
            _                   => [],
        };
        var child = TeamChild(
        [
            new { type = "ready", sessionId = "team0001" },
            new { type = "route", from = "Builder", to = "Reviewer", gates = new[] { "anyFileWritten" }, passed = false, failedGate = "anyFileWritten", error = "No file written", attempt = 1, threshold = 3 },
            new { type = "route", from = "Builder", to = "Reviewer", gates = new[] { "anyFileWritten" }, passed = true, attempt = 0, threshold = 0 },
            new { type = "route", from = "Reviewer", to = "end", gates = new[] { "reviewApproved", "commandSucceeded" }, passed = true, attempt = 0, threshold = 0 },
            AgentTurn("Reviewer", "Approved.", 100, 20),
            new { type = "result", sessionId = "team0001", succeeded = true, inputTokens = 100, outputTokens = 20 },
        ]);
        var (waker, _) = TeamWaker(repl, child);

        var run = await Wake(waker, bot);

        var team = Assert.Single(run!.TeamRuns);
        Assert.Equal(item.Id, team.Item);
        Assert.Equal($".fuseraft/reports/{item.Id}.json", team.GateReport);
        var report = GateReport.Parse(File.ReadAllText(Path.Combine(_home.Project, team.GateReport!)))!;
        Assert.Equal(("Reviewer", "complete", item.Id), (report.FinishedBy, report.Outcome, report.Item));
        Assert.Equal(["reviewApproved", "commandSucceeded"], report.FinalGates);
        Assert.Equal([false, true, true], report.Routes.Select(r => r.Passed));
        Assert.Contains("1 blocked and corrected", report.Summary());

        var text = (string)repl.Written.Single(w => (string?)w["type"] == "team_run_response")["text"]!;
        Assert.Contains($"Gate report: .fuseraft/reports/{item.Id}.json", text);
        var linked = items.Get(item.Id)!;
        Assert.Equal([team.GateReport], linked.Reports);
        Assert.Contains("ended by Reviewer", linked.History[^1].Note);
        Assert.Equal([item.Id], run.Items);
        Assert.True(linked.Tokens > 0);
    }

    [Fact]
    public async Task A_team_run_for_an_unknown_item_doesnt_run()
    {
        var (bot, _) = TeamBot();
        var repl = new FakeRepl("sess0001");
        repl.OnLine = line => (string?)line["type"] switch
        {
            "user_input"        => [new { type = "team_run_request", team = "swe", task = "x", item = "wnope" }],
            "team_run_response" => Finish(),
            _                   => [],
        };
        var (waker, launches) = TeamWaker(repl, TeamChild([]));
        await Wake(waker, bot);
        Assert.Single(launches);
        Assert.Contains("No work item 'wnope'", (string)repl.Written.Single(w => (string?)w["type"] == "team_run_response")["text"]!);
    }

    [Fact]
    public async Task A_team_run_over_the_wakes_token_budget_stops_it_and_the_wake()
    {
        var (bot, _) = TeamBot("budget: { maxTokens: 10000 }");
        var repl  = TeamRepl();
        var child = TeamChild(
            [new { type = "ready", sessionId = "team0001" }, AgentTurn("Builder", "Working.", 9_000, 2_000)],
            onInterrupt: _ => [new { type = "result", sessionId = "team0001", succeeded = false, errorMessage = "cancelled", inputTokens = 9_000, outputTokens = 2_000 }]);
        var (waker, _) = TeamWaker(repl, child);

        var run = await Wake(waker, bot);

        Assert.Equal(BotOutcomes.OverBudget, run!.Outcome);
        Assert.Equal(BotOutcomes.OverBudget, Assert.Single(run.TeamRuns).Outcome);
        Assert.Single(child.Written, w => (string?)w["type"] == "interrupt");
        Assert.Contains(repl.Written, w => (string?)w["type"] == "interrupt");
    }

    [Fact]
    public async Task A_team_run_past_its_time_limit_is_stopped()
    {
        var (bot, _) = TeamBot();
        var repl  = TeamRepl();
        var child = TeamChild([new { type = "ready", sessionId = "team0001" }],
            onInterrupt: _ => [new { type = "result", sessionId = "team0001", succeeded = false, errorMessage = "cancelled" }]);
        var (waker, _) = TeamWaker(repl, child, teamLimit: TimeSpan.FromMilliseconds(50));

        var run = await Wake(waker, bot);

        Assert.Equal(BotOutcomes.Complete, run!.Outcome);
        var team = Assert.Single(run.TeamRuns);
        Assert.Equal(BotOutcomes.TimedOut, team.Outcome);
        Assert.Contains("budget.maxTeamMinutes", team.Error);
    }

    [Fact]
    public async Task A_team_file_changed_during_the_wake_doesnt_run()
    {
        var (bot, teamPath) = TeamBot();
        var repl  = TeamRepl();
        var child = TeamChild([]);
        var (waker, launches) = TeamWaker(repl, child);
        repl.OnLine = line => (string?)line["type"] switch
        {
            "user_input"        => Edit(),
            "team_run_response" => Finish(),
            _                   => [],
        };
        IEnumerable<object> Edit()
        {
            File.AppendAllText(teamPath, "mcpServers: {}\n");
            return [new { type = "team_run_request", team = "swe", task = "x" }];
        }

        var run = await Wake(waker, bot);

        Assert.Single(launches);
        Assert.Empty(run!.TeamRuns);
        Assert.Contains("changed during this wake", (string)repl.Written.Single(w => (string?)w["type"] == "team_run_response")["text"]!);
    }

    [Theory]
    [InlineData("nope", "No team named 'nope'")]
    [InlineData("swe", "--sandbox container")]
    public async Task A_team_run_is_refused_without_a_team_or_outside_the_wakes_container(string team, string why)
    {
        var (bot, _) = TeamBot();
        var repl = TeamRepl(team);
        var (waker, launches) = TeamWaker(repl, TeamChild([]), replArgs: team == "swe" ? ["--sandbox", "container"] : null);

        await Wake(waker, bot);

        Assert.Single(launches);
        Assert.Contains(why, (string)repl.Written.Single(w => (string?)w["type"] == "team_run_response")["text"]!);
    }

    [Fact]
    public void The_wake_clock_stops_while_a_team_runs()
    {
        var now = Now;
        using var timeout = new CancellationTokenSource();
        var clock = new BotWaker.WakeClock(timeout, TimeSpan.FromMinutes(30), () => now);

        now += TimeSpan.FromMinutes(20);
        clock.Pause();
        Assert.False(timeout.IsCancellationRequested);
        now += TimeSpan.FromHours(2);
        now += TimeSpan.FromMinutes(11);
        clock.Resume();
        Assert.False(timeout.IsCancellationRequested);

        var spent = new BotWaker.WakeClock(timeout, TimeSpan.FromMinutes(30), () => now);
        now += TimeSpan.FromMinutes(31);
        spent.Pause();
        spent.Resume();
        Assert.True(timeout.IsCancellationRequested);
    }

    [Fact]
    public async Task A_team_runs_usage_stops_it_inside_a_turn_and_isnt_counted_twice()
    {
        var (bot, _) = TeamBot("budget: { maxTokens: 10000 }");
        var repl  = TeamRepl();
        var child = TeamChild(
            [
                new { type = "ready", sessionId = "team0001" },
                new { type = "usage", agent = "Builder", inputTokens = 4_000, outputTokens = 100, cachedInputTokens = 0 },
                new { type = "usage", agent = "Builder", inputTokens = 6_000, outputTokens = 100, cachedInputTokens = 0 },
            ],
            onInterrupt: _ =>
            [
                AgentTurn("Builder", "Stopped.", 10_000, 200),
                new { type = "result", sessionId = "team0001", succeeded = false, errorMessage = "cancelled", inputTokens = 10_000, outputTokens = 200 },
            ]);
        var (waker, _) = TeamWaker(repl, child);

        var run = await Wake(waker, bot);

        var team = Assert.Single(run!.TeamRuns);
        Assert.Equal(BotOutcomes.OverBudget, team.Outcome);
        Assert.Equal((1, 10_200L), (team.Turns, team.InputTokens + team.OutputTokens));
        Assert.Single(child.Written, w => (string?)w["type"] == "interrupt");
    }

    [Fact]
    public async Task A_team_runs_session_and_turns_are_logged_while_it_runs()
    {
        var (bot, _) = TeamBot();
        var repl  = TeamRepl();
        var child = TeamChild(
            [
                new { type = "ready", sessionId = "team0001" },
                AgentTurn("Planner", "Here's the plan.", 100, 10),
                new { type = "result", sessionId = "team0001", succeeded = true, inputTokens = 100, outputTokens = 10 },
            ]);
        var (waker, _) = TeamWaker(repl, child);

        await Wake(waker, bot);

        var midRun = File.ReadAllLines(_home.Store("builder").RunsPath)
            .Select(l => JsonSerializer.Deserialize<BotRun>(l, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .SelectMany(r => r.TeamRuns).Where(t => t.Outcome == BotOutcomes.Running).ToList();
        Assert.Contains(midRun, t => t.SessionId == "team0001" && t.Turns == 0);
        Assert.Contains(midRun, t => t.Turns == 1 && t.Agent == "Planner");
    }

    /// <summary>The bot asks to resume <paramref name="session"/> of team swe, then finishes its goal.</summary>
    private static FakeRepl ResumeRepl(string session)
    {
        var repl = new FakeRepl("sess0001");
        repl.OnLine = line => (string?)line["type"] switch
        {
            "user_input"        => [new { type = "team_run_request", team = "swe", task = "", resume = session }],
            "team_run_response" => Finish(),
            _                   => [],
        };
        return repl;
    }

    [Fact]
    public async Task An_unfinished_team_run_can_be_resumed_from_its_checkpoint()
    {
        var (bot, teamPath) = TeamBot();
        var first = TeamChild([new { type = "ready", sessionId = "team0001" }],
            onInterrupt: _ => [new { type = "result", sessionId = "team0001", succeeded = false, errorMessage = "cancelled" }]);
        var firstRepl = TeamRepl();
        var (waker, _) = TeamWaker(firstRepl, first, teamLimit: TimeSpan.FromMilliseconds(50));
        var stopped = await Wake(waker, bot);
        Assert.Equal(BotOutcomes.TimedOut, Assert.Single(stopped!.TeamRuns).Outcome);
        Assert.Contains("resume \"team0001\"", (string)firstRepl.Written.Single(w => (string?)w["type"] == "team_run_response")["text"]!);

        var repl   = ResumeRepl("team0001");
        var second = TeamChild(
            [
                new { type = "ready", sessionId = "team0001", resumed = true },
                AgentTurn("Builder", "Finished.", 100, 10),
                new { type = "result", sessionId = "team0001", succeeded = true, inputTokens = 100, outputTokens = 10 },
            ]);
        var (again, launches) = TeamWaker(repl, second);

        var run = await Wake(again, bot);

        Assert.Equal(["run", "--bridge", "-c", teamPath, "--work-dir", _home.Project, "--resume", "team0001"], launches[1]);
        var team = Assert.Single(run!.TeamRuns);
        Assert.Equal((BotOutcomes.Complete, "team0001", "Add a --verbose flag"), (team.Outcome, team.ResumedFrom, team.Task));
    }

    [Theory]
    [InlineData("nobody00", "isn't the session of one of your swe team runs")]
    [InlineData("team0001", "already completed")]
    public async Task Only_an_unfinished_team_run_of_the_bots_own_can_be_resumed(string session, string why)
    {
        var (bot, _) = TeamBot();
        var done = TeamChild(
        [
            new { type = "ready", sessionId = "team0001" },
            new { type = "result", sessionId = "team0001", succeeded = true },
        ]);
        await Wake(TeamWaker(TeamRepl(), done).Waker, bot);

        var repl = ResumeRepl(session);
        var (waker, launches) = TeamWaker(repl, TeamChild([]));
        await Wake(waker, bot);

        Assert.Single(launches);
        Assert.Contains(why, (string)repl.Written.Single(w => (string?)w["type"] == "team_run_response")["text"]!);
    }
}
