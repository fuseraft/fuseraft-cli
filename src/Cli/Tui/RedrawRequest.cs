namespace fuseraft.Cli.Tui;

/// <summary>Asks the UI thread for a redraw, with at most one request outstanding, and never makes the asker wait on the UI.</summary>
internal sealed class RedrawRequest(Action<Action> invoke, Action redraw)
{
    int _queued;

    public void Request()
    {
        if (Interlocked.Exchange(ref _queued, 1) != 0)
            return;
        // Handed off rather than invoked here: a writer can hold a lock a UI callback is waiting for (TuiRenderer's, while
        // a reply streams), and Terminal.Gui's Invoke can wait on a lock the UI thread holds while that callback runs.
        ThreadPool.UnsafeQueueUserWorkItem(_ => invoke(() =>
        {
            Volatile.Write(ref _queued, 0);
            redraw();
        }), null);
    }
}
