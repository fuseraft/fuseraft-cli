using fuseraft.Cli.Bots;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class WorkWatchTests : IDisposable
{
    private readonly BotTestHome _home = new();

    public void Dispose() => _home.Dispose();

    [Fact]
    public void A_stuck_item_is_nudged_then_goes_to_the_escalate_person()
    {
        var bot   = _home.Bot("builder", "escalate: owner\nbudget:\n  maxItemMinutes: 30");
        var start = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        var store = new WorkItemStore(_home.Project, () => start);
        var item  = store.Add("Thing", "builder", "person:sam");
        WorkFlow.Take(store, item.Id, "builder");

        Assert.Empty(WorkWatch.Check(_home.Project, [bot], start.AddMinutes(29)));

        var nudged = Assert.Single(WorkWatch.Check(_home.Project, [bot], start.AddMinutes(31)));
        Assert.Contains("Nudged builder", nudged);
        var mail = Assert.Single(BotMail.Unread(_home.Store("builder")));
        Assert.Contains(item.Id, mail.Message.Text);
        Assert.Empty(WorkWatch.Check(_home.Project, [bot], start.AddMinutes(50)));

        var stuck = Assert.Single(WorkWatch.Check(_home.Project, [bot], start.AddMinutes(62)));
        Assert.Contains("waits on owner", stuck);
        var now = new WorkItemStore(_home.Project).Get(item.Id)!;
        Assert.Equal(WorkStates.WaitingOnPerson, now.State);
        Assert.Equal("owner", now.WaitingOn!.Person);
    }

    [Fact]
    public async Task A_queued_item_its_wakes_dropped_three_times_goes_to_the_escalate_person()
    {
        var bot   = _home.Bot("reviewer", "escalate: owner\ntriggers:\n  - event: work\nbudget:\n  maxMinutes: 10");
        var now   = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        var store = new WorkItemStore(_home.Project, () => now);
        var item  = store.Add("Review it", "reviewer", "person:sam");
        var triggers = new BotTriggers((_, _, _, _) => throw new InvalidOperationException("unused"), () => now);

        for (var offer = 1; offer <= BotTriggers.MaxOffers; offer++)
        {
            Assert.Empty(WorkWatch.Check(_home.Project, [bot], now));
            triggers.Commit(_home.Store("reviewer"), await triggers.DueAsync(bot, _home.Store("reviewer"), CancellationToken.None));
            now = now.AddMinutes(12);
        }

        var dropped = Assert.Single(WorkWatch.Check(_home.Project, [bot], now));
        Assert.Contains("waits on owner", dropped);
        var after = new WorkItemStore(_home.Project).Get(item.Id)!;
        Assert.Equal((WorkStates.WaitingOnPerson, "owner"), (after.State, after.WaitingOn!.Person));
        Assert.Contains("no wake took it", after.WaitingOn.Reason);
    }

    [Fact]
    public void An_item_that_moves_after_a_nudge_starts_its_clock_again()
    {
        var bot   = _home.Bot("builder", "budget:\n  maxItemMinutes: 30");
        var start = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        var clock = start;
        var store = new WorkItemStore(_home.Project, () => clock);
        var item  = store.Add("Thing", "builder", "person:sam");
        WorkFlow.Take(store, item.Id, "builder");
        Assert.Single(WorkWatch.Check(_home.Project, [bot], start.AddMinutes(31)));

        clock = start.AddMinutes(40);
        WorkFlow.Set(store, item.Id, "builder", WorkStates.Building, "started");
        Assert.Empty(WorkWatch.Check(_home.Project, [bot], start.AddMinutes(65)));
        Assert.Equal(WorkStates.Building, store.Get(item.Id)!.State);
    }
}
