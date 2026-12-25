using fuseraft.Cli.Bots;
using fuseraft.Cli.Commands.Bot;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class BotTickCommandTests : IDisposable
{
    private readonly BotTestHome _home = new();

    public void Dispose() => _home.Dispose();

    [Fact]
    public async Task A_parallel_bot_takes_as_many_items_as_it_has_free_lanes_skipping_busy_ones()
    {
        var bot   = _home.Bot("builder", "workspace: worktree\nbudget: { maxParallel: 2 }\ntriggers:\n  - event: work\n  - cron: '0 9 * * *'");
        var store = _home.Store("builder");
        var items = new WorkItemStore(_home.Project);
        var a = items.Add("A", "builder", "person:sam");
        var b = items.Add("B", "builder", "person:sam");
        var c = items.Add("C", "builder", "person:sam");
        var triggers = new BotTriggers((_, _, _, _) => Task.FromResult((0, "[]")));
        var due = await triggers.DueAsync(bot, store, CancellationToken.None);
        var work = Assert.Single(due, d => d.IsWork);
        Assert.Equal(3, work.Items.Count);

        using var busy = store.TryAcquireLaneLock(b.Id, "a wake");
        var lanes = BotTickCommand.Lanes(bot, store, due, mainBusy: false);
        var narrowed = Assert.Single(lanes, d => d.IsWork);
        var taken = Assert.Single(narrowed.Items);
        Assert.Equal(a.Id, BotDue.WorkItemOf(taken));

        // Recording only the lane that woke leaves the others due at the next check.
        triggers.Commit(store, [narrowed]);
        var next = Assert.Single(await triggers.DueAsync(bot, store, CancellationToken.None), d => d.IsWork);
        Assert.Equal(new[] { b.Id, c.Id }.Order(), next.Items.Select(BotDue.WorkItemOf).Order());
    }

    [Fact]
    public void A_parallel_bot_keeps_its_other_triggers_only_while_its_ordinary_wake_is_free()
    {
        var bot  = _home.Bot("builder", "workspace: worktree\nbudget: { maxParallel: 2 }\ntriggers:\n  - event: work\n  - event: mail");
        var mail = new BotDue(new BotWakeRequest("a message from another bot", "hi"), "event:mail::", null);
        Assert.Single(BotTickCommand.Lanes(bot, _home.Store("builder"), [mail], mainBusy: false));
        Assert.Empty(BotTickCommand.Lanes(bot, _home.Store("builder"), [mail], mainBusy: true));
    }
}
