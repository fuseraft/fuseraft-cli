using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class BotStoreTests : IDisposable
{
    private readonly BotTestHome _home = new();

    public void Dispose() => _home.Dispose();

    [Fact]
    public void State_round_trips()
    {
        var store = _home.Store("tidy");
        store.UpdateState(s => { s.SessionId = "abc"; s.Grants.Add("write_file"); });
        var state = store.LoadState();
        Assert.Equal("abc", state.SessionId);
        Assert.Equal(["write_file"], state.Grants);
    }

    [Fact]
    public void Writing_state_records_the_project_path_beside_its_bots()
    {
        var store = _home.Store("tidy");
        store.UpdateState(s => s.SessionId = "abc");

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(store.ProjectFilePath));
        Assert.Equal(store.ProjectRoot, doc.RootElement.GetProperty("path").GetString());
        Assert.Equal(Path.GetDirectoryName(store.Root), Path.GetDirectoryName(store.ProjectFilePath));
    }

    [Fact]
    public void Wake_budget_counts_per_day_and_resets()
    {
        var store  = _home.Store("tidy");
        var budget = new BotBudget(2, 1, 1, 1_000, 10_000);
        var day1   = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

        Assert.NotNull(store.TryCountWake(budget, day1, TimeZoneInfo.Utc));
        Assert.NotNull(store.TryCountWake(budget, day1.AddHours(1), TimeZoneInfo.Utc));
        Assert.Null(store.TryCountWake(budget, day1.AddHours(2), TimeZoneInfo.Utc));
        Assert.NotNull(store.TryCountWake(budget, day1.AddDays(1), TimeZoneInfo.Utc));
    }

    [Fact]
    public void Inbox_keeps_one_of_identical_pending_items()
    {
        var store   = _home.Store("tidy");
        var request = new BotApprovalRequest("shell_command", null, null, "make");
        var first   = store.AddToInbox(new BotInboxItem { Request = request });
        var second  = store.AddToInbox(new BotInboxItem { Request = request });
        Assert.Equal(first.Id, second.Id);
        Assert.Single(store.LoadInbox());

        store.UpdateInbox(items => items[0].Status = BotInboxStatus.Denied);
        store.AddToInbox(new BotInboxItem { Request = request });
        Assert.Equal(2, store.LoadInbox().Count);
    }

    [Fact]
    public void Runs_append_and_a_bad_line_is_skipped()
    {
        var store = _home.Store("tidy");
        store.AppendRun(new BotRun { Id = "r1", Outcome = BotOutcomes.Complete });
        File.AppendAllText(store.RunsPath, "not json\n");
        store.AppendRun(new BotRun { Id = "r2", Outcome = BotOutcomes.Blocked });
        Assert.Equal(["r1", "r2"], store.LoadRuns().Select(r => r.Id));
    }

    [Fact]
    public void Wake_lock_is_exclusive_and_names_its_holder()
    {
        var store = _home.Store("tidy");
        using (var held = store.TryAcquireWakeLock("a chat"))
        {
            Assert.NotNull(held);
            Assert.Null(store.TryAcquireWakeLock("a wake"));
            Assert.StartsWith("a chat", store.WakeLockHolder());
        }
        Assert.Null(store.WakeLockHolder());
        using var again = store.TryAcquireWakeLock("a wake");
        Assert.NotNull(again);
    }

    [Fact]
    public void State_lives_under_the_home_not_the_project()
    {
        var store = _home.Store("tidy");
        store.EnsureNotes();
        Assert.False(store.Root.StartsWith(_home.Project, StringComparison.Ordinal));
        Assert.Contains("# tidy: notes", store.ReadNotes());
    }

    [Fact]
    public void Mail_is_delivered_oldest_first_then_filed()
    {
        var store = _home.Store("tidy");
        BotMail.Send(store, "medic", "first");
        BotMail.Send(store, "medic", "second");
        var unread = BotMail.Unread(store);
        Assert.Equal(["first", "second"], unread.Select(u => u.Message.Text));

        BotMail.MarkRead(store, unread.Select(u => u.Path));
        Assert.Empty(BotMail.Unread(store));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(store.MailDir, "read")).Length);
    }

    [Fact]
    public void Mail_too_long_is_refused()
    {
        var ex = Assert.Throws<ArgumentException>(() => BotMail.Send(_home.Store("tidy"), "x", new string('a', BotMail.MaxMessageChars + 1)));
        Assert.Contains("the limit is", ex.Message);
    }

    [Fact]
    public void A_wake_gets_what_is_left_of_the_days_tokens()
    {
        var store  = _home.Store("tidy");
        var budget = new BotBudget(10, 1, 1, 1_000, 2_500);
        var day1   = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(1_000, store.TryCountWake(budget, day1, TimeZoneInfo.Utc));
        store.CountTokens(2_000, day1, TimeZoneInfo.Utc);
        Assert.Equal(500, store.TryCountWake(budget, day1, TimeZoneInfo.Utc));
        store.CountTokens(600, day1, TimeZoneInfo.Utc);
        Assert.Null(store.TryCountWake(budget, day1, TimeZoneInfo.Utc, count: false));
        Assert.Equal(1_000, store.TryCountWake(budget, day1.AddDays(1), TimeZoneInfo.Utc));
    }

    [Fact]
    public void A_run_written_twice_is_listed_once_as_it_ended()
    {
        var store = _home.Store("tidy");
        store.AppendRun(new BotRun { Id = "r1", Outcome = BotOutcomes.Running });
        store.AppendRun(new BotRun { Id = "r2", Outcome = BotOutcomes.Complete });
        store.AppendRun(new BotRun { Id = "r1", Outcome = BotOutcomes.Blocked });

        Assert.Equal([("r1", BotOutcomes.Blocked), ("r2", BotOutcomes.Complete)], store.LoadRuns().Select(r => (r.Id, r.Outcome)));
    }

    [Fact]
    public void A_run_left_running_with_nobody_holding_the_lock_was_interrupted()
    {
        var store = _home.Store("tidy");
        store.AppendRun(new BotRun { Id = "r1", Outcome = BotOutcomes.Running });

        using (store.TryAcquireWakeLock("a wake"))
            Assert.Equal(BotOutcomes.Running, Assert.Single(store.LoadRuns()).Outcome);

        var run = Assert.Single(store.LoadRuns());
        Assert.Equal(BotOutcomes.Interrupted, run.Outcome);
        Assert.Contains("stopped before it finished", run.Error);
    }

    [Fact]
    public void A_bot_is_enabled_until_what_it_may_do_changes()
    {
        var store = _home.Store("tidy");
        var bot   = _home.Bot("tidy", "approvals: { allow: [write_file] }", enable: false);
        Assert.Equal(BotEnablement.NotEnabled, store.Enablement(bot));

        store.Enable(bot, DateTimeOffset.UtcNow, "tester");
        Assert.Equal(BotEnablement.Enabled, store.Enablement(bot));

        var reworded = _home.Bot("tidy", "approvals: { allow: [write_file] }", description: "Tidies", goal: "Tidier", enable: false);
        Assert.Equal(BotEnablement.Enabled, store.Enablement(reworded));

        var wider = _home.Bot("tidy", "approvals: { allow: [write_file, shell] }", enable: false);
        Assert.Equal(BotEnablement.Changed, store.Enablement(wider));
    }
}
