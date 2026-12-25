using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class WorkItemStoreTests : IDisposable
{
    private readonly BotTestHome _home = new();
    private DateTimeOffset _now = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

    public void Dispose() => _home.Dispose();

    private WorkItemStore Store() => new(_home.Project, () => _now);

    [Fact]
    public void An_item_moves_from_station_to_station_and_its_history_says_how()
    {
        var store = Store();
        var item  = store.Add("Add a flag", "builder", "person:sam", "fuseraft --verbose");

        WorkFlow.Take(store, item.Id, "builder");
        WorkFlow.Set(store, item.Id, "builder", WorkStates.Building, "on it", branch: "bots/builder/flag");
        WorkFlow.Pass(store, item.Id, "bot:builder", "reviewer", "please check", mustOwn: true);
        WorkFlow.Pass(store, item.Id, "bot:reviewer", "builder", "missing a test", mustOwn: false);

        var now = store.Get(item.Id)!;
        Assert.Equal(WorkStates.Queued, now.State);
        Assert.Equal("builder", now.Station);
        Assert.Equal("bots/builder/flag", now.Branch);
        Assert.Equal(1, now.Returns);
        Assert.Equal(["added", "taken", "on it", "please check", "missing a test"], now.History.Select(h => h.Note));
    }

    [Fact]
    public void Only_the_station_takes_an_item_and_only_once_its_dependencies_are_done()
    {
        var store = Store();
        var first = store.Add("First", "builder", "person:sam");
        var next  = store.Add("Next", "builder", "person:sam", dependsOn: [first.Id]);

        Assert.Contains("not you", Assert.Throws<ArgumentException>(() => WorkFlow.Take(store, first.Id, "reviewer")).Message);
        Assert.Contains($"waits on {first.Id}", Assert.Throws<ArgumentException>(() => WorkFlow.Take(store, next.Id, "builder")).Message);
        Assert.Equal([first.Id], WorkItemStore.Ready(store.Load(), "builder").Select(i => i.Id));

        WorkFlow.Take(store, first.Id, "builder");
        Assert.Contains("not queued", Assert.Throws<ArgumentException>(() => WorkFlow.Take(store, first.Id, "builder")).Message);
        WorkFlow.Set(store, first.Id, "builder", WorkStates.Done, "shipped");

        Assert.Equal(WorkStates.Claimed, WorkFlow.Take(store, next.Id, "builder").State);
    }

    [Fact]
    public void An_owner_sets_only_its_own_items_and_only_to_its_states()
    {
        var store = Store();
        var item  = store.Add("Thing", "builder", "person:sam");
        Assert.Contains("isn't yours", Assert.Throws<ArgumentException>(() => WorkFlow.Set(store, item.Id, "builder", WorkStates.Done, "x")).Message);
        WorkFlow.Take(store, item.Id, "builder");
        Assert.Contains("isn't a state you set", Assert.Throws<ArgumentException>(() => WorkFlow.Set(store, item.Id, "builder", WorkStates.Cancelled, "x")).Message);
        Assert.Contains("No work item", Assert.Throws<ArgumentException>(() => WorkFlow.Take(store, "wnope", "builder")).Message);
        Assert.Contains("No work item 'wnope' to depend on", Assert.Throws<ArgumentException>(() => store.Add("x", "builder", "p", dependsOn: ["wnope"])).Message);
    }

    [Fact]
    public void A_blocked_item_waits_on_a_person_until_they_answer()
    {
        var store = Store();
        var item  = store.Add("Migrate", "builder", "person:sam");
        WorkFlow.Take(store, item.Id, "builder");
        WorkFlow.Block(store, item.Id, "bot:builder", "Which database?\nstaging or prod", "owner");

        var waiting = store.Get(item.Id)!;
        Assert.Equal(WorkStates.WaitingOnPerson, waiting.State);
        Assert.Null(waiting.Owner);
        Assert.Equal("Which database? staging or prod", waiting.WaitingOn!.Reason);
        Assert.Equal("owner", waiting.WaitingOn.Person);

        var answered = WorkFlow.Resolve(store, item.Id, "sam", "staging", station: null);
        Assert.Equal(WorkStates.Queued, answered.State);
        Assert.Null(answered.WaitingOn);
        Assert.Equal("person:sam", answered.History[^1].By);
        Assert.Contains("isn't waiting", Assert.Throws<ArgumentException>(() => WorkFlow.Resolve(store, item.Id, "sam", "again", null)).Message);
    }

    [Fact]
    public void A_failed_item_is_retried_and_a_cancelled_one_kept_for_a_month()
    {
        var store = Store();
        var item  = store.Add("Thing", "builder", "person:sam");
        WorkFlow.Take(store, item.Id, "builder");
        WorkFlow.Set(store, item.Id, "builder", WorkStates.Failed, "tests broke");
        Assert.Equal(WorkStates.Queued, WorkFlow.Retry(store, item.Id, "sam", "fixer").State);
        Assert.Equal("fixer", store.Get(item.Id)!.Station);

        WorkFlow.Cancel(store, item.Id, "sam", "not needed");
        Assert.Single(store.ForLease());
        _now = _now.AddDays(31);
        store.Add("Other", "builder", "person:sam");
        Assert.Null(store.Get(item.Id));
    }

    [Fact]
    public void The_same_source_isnt_queued_twice()
    {
        var store = Store();
        var a = store.Add("Issue 12", "triage", "poll:triage", source: "poll:triage/12");
        var b = store.Add("Issue 12 again", "triage", "poll:triage", source: "poll:triage/12");
        Assert.Equal(a.Id, b.Id);
        Assert.Single(store.Load());
    }

    [Fact]
    public void Merging_keeps_whichever_side_changed_an_item_last()
    {
        var store = Store();
        var item  = store.Add("Thing", "builder", "person:sam");
        var older = store.Get(item.Id)!;
        _now = _now.AddMinutes(5);
        WorkFlow.Take(store, item.Id, "builder");

        older.Title = "stale";
        var other = new WorkItem { Id = "wother", Title = "From elsewhere", Station = "reviewer", UpdatedAt = _now };
        store.Merge([older, other]);

        Assert.Equal(WorkStates.Claimed, store.Get(item.Id)!.State);
        Assert.Equal("From elsewhere", store.Get("wother")!.Title);
    }
}
