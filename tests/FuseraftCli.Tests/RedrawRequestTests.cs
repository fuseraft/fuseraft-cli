using System.Collections.Concurrent;
using fuseraft.Cli.Tui;

namespace FuseraftCli.Tests;

public sealed class RedrawRequestTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static Task OnThread(Action action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    [Fact]
    public async Task A_writer_holding_a_lock_the_UI_thread_waits_for_is_not_blocked_by_the_redraw()
    {
        // The shape of the hang: the UI thread runs a timer callback inside its own lock and waits for the renderer's,
        // while the streaming thread holds the renderer's lock and asks for a redraw, which needs the UI thread's lock.
        object rendererLock = new(), uiLock = new();
        using var uiHasItsLock = new ManualResetEventSlim();
        using var redrawn = new ManualResetEventSlim();
        var request = new RedrawRequest(action => { lock (uiLock) action(); }, redrawn.Set);

        var writer = OnThread(() =>
        {
            lock (rendererLock)
            {
                uiHasItsLock.Wait();
                request.Request();
            }
        });
        var ui = OnThread(() =>
        {
            lock (uiLock)
            {
                uiHasItsLock.Set();
                lock (rendererLock) { }
            }
        });

        await Task.WhenAll(writer, ui).WaitAsync(Patience);
        Assert.True(redrawn.Wait(Patience));
    }

    [Fact]
    public async Task Requests_while_one_is_outstanding_make_no_more_redraws()
    {
        var invoked = new BlockingCollection<Action>();
        var redraws = 0;
        var request = new RedrawRequest(invoked.Add, () => redraws++);

        request.Request();
        request.Request();
        request.Request();
        Assert.True(invoked.TryTake(out var first, Patience));
        await Task.Delay(50);
        Assert.Equal(0, invoked.Count);

        first();
        Assert.Equal(1, redraws);

        request.Request();
        Assert.True(invoked.TryTake(out var second, Patience));
        second();
        Assert.Equal(2, redraws);
    }
}
