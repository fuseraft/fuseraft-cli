using fuseraft.Infrastructure.Context;

namespace FuseraftCli.Tests;

/// <summary>The ledger reports each change to a file the agent has seen once, and says the agent's copy is stale until it looks again.</summary>
public sealed class FileLedgerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fuseraft_ledger_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FileLedger _ledger = new() { SeparateObservers = true };

    public FileLedgerTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Seen(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        _ledger.RecordSeen(path);
        return path;
    }

    [Fact]
    public void Sweep_UnchangedFile_ReportsNothing()
    {
        Seen("a.txt", "one\n");

        Assert.Empty(_ledger.Sweep());
    }

    [Fact]
    public void Sweep_ChangedFile_IsReportedOnce()
    {
        var path = Seen("a.txt", "one\n");
        File.WriteAllText(path, "one\ntwo\n");

        var change = Assert.Single(_ledger.Sweep());

        Assert.Equal(path, change.Path);
        Assert.False(change.Deleted);
        Assert.Empty(_ledger.Sweep());
    }

    [Fact]
    public void Sweep_ASameSizeEditInTheSameClockTick_IsStillReported()
    {
        var path = Seen("a.txt", "one\n");
        var time = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "ONE\n");
        // A coarse clock (about 15 ms on Windows) gives a write right after the read the same time.
        File.SetLastWriteTimeUtc(path, time);

        Assert.Single(_ledger.Sweep());
        Assert.True(_ledger.IsStale(path));
        Assert.Empty(_ledger.Sweep());
    }

    [Fact]
    public void Sweep_DeletedFile_IsReportedAndForgotten()
    {
        var path = Seen("a.txt", "one\n");
        File.Delete(path);

        Assert.True(Assert.Single(_ledger.Sweep()).Deleted);
        Assert.Empty(_ledger.Sweep());
        Assert.False(_ledger.IsStale(path));
    }

    [Fact]
    public void Sweep_TouchedButSameBytes_ReportsNothing()
    {
        var path = Seen("a.txt", "one\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        Assert.Empty(_ledger.Sweep());
        Assert.False(_ledger.IsStale(path));
    }

    [Fact]
    public void IsStale_FromTheChangeUntilTheFileIsSeenAgain()
    {
        var path = Seen("a.txt", "one\n");
        Assert.False(_ledger.IsStale(path));

        File.WriteAllText(path, "one\ntwo\n");
        Assert.True(_ledger.IsStale(path));
        _ledger.Sweep();
        Assert.True(_ledger.IsStale(path));

        _ledger.RecordSeen(path);
        Assert.False(_ledger.IsStale(path));
    }

    [Fact]
    public void IsStale_FileNeverSeen_IsFalse() =>
        Assert.False(_ledger.IsStale(Path.Combine(_dir, "unknown.txt")));

    [Fact]
    public void ToolChanges_AreKeptOnlyWhileCollecting()
    {
        var change = new FileChange("/x", Deleted: false);

        _ledger.NoteToolChanges([change]);
        Assert.Empty(_ledger.TakeToolChanges());

        _ledger.CollectToolChanges = true;
        _ledger.NoteToolChanges([change]);
        Assert.Single(_ledger.TakeToolChanges());
        Assert.Empty(_ledger.TakeToolChanges());
    }

    [Fact]
    public void TrackedFiles_KeepsOnlyTheFilesSeenMostRecently()
    {
        _ledger.TrackedFiles = 2;
        var a = Seen("a.txt", "a\n");
        var b = Seen("b.txt", "b\n");
        var c = Seen("c.txt", "c\n");
        foreach (var path in new[] { a, b, c }) File.WriteAllText(path, "changed\n");

        Assert.Equal([b, c], _ledger.Sweep().Select(ch => ch.Path).Order());
        Assert.False(_ledger.IsStale(a));
    }

    [Fact]
    public void TrackedFiles_Zero_TurnsTrackingOff()
    {
        _ledger.TrackedFiles = 0;
        var a = Seen("a.txt", "a\n");
        File.WriteAllText(a, "changed\n");

        Assert.Empty(_ledger.Sweep());
        Assert.False(_ledger.IsStale(a));
    }

    [Fact]
    public void Clear_ForgetsEverySeenFile()
    {
        var path = Seen("a.txt", "one\n");
        _ledger.Clear();
        File.WriteAllText(path, "one\ntwo\n");

        Assert.Empty(_ledger.Sweep());
        Assert.False(_ledger.IsStale(path));
    }

    // Changes a tool made are handed to the unit of work they were noted in, so a branch's go to that branch's flush.
    [Fact]
    public void TakeToolChanges_GivesEachUnitOfWorkItsOwn()
    {
        var scope = new AsyncLocal<string?>();
        _ledger.CollectToolChanges = true;
        _ledger.ToolChangeScope = () => scope.Value;
        _ledger.NoteToolChanges([new FileChange("main.txt", false)]);
        scope.Value = "branch-2";
        _ledger.NoteToolChanges([new FileChange("b.txt", true)]);

        Assert.Equal([new FileChange("b.txt", true)], _ledger.TakeToolChanges("branch-2"));
        Assert.Equal([new FileChange("main.txt", false)], _ledger.TakeToolChanges());
        Assert.Empty(_ledger.TakeToolChanges("branch-2"));
    }

    // Each observer (an agent, in a branch) runs in its own async flow, as each agent's tool calls do.
    private T As<T>(string observer, Func<T> act) => Task.Run(() => { FileLedger.ObserveAs(observer); return act(); }).GetAwaiter().GetResult();

    // #417: X read the file, then Y rewrote it through the file tools. Y's write made Y's copy current, not X's: a full
    // rewrite from X's copy would undo Y's work, so X's copy is stale until X reads it again.
    [Fact]
    public void AnotherObserversWrite_LeavesThisObserversCopyStale()
    {
        var path = Path.Combine(_dir, "shared.cs");
        File.WriteAllText(path, "v1\n");
        As("Developer/", () => { _ledger.RecordSeen(path); return 0; });
        As("Reviewer/", () => { File.WriteAllText(path, "v2\n"); _ledger.RecordSeen(path); return 0; });

        Assert.True(As("Developer/", () => _ledger.IsStale(path)));
        Assert.False(As("Reviewer/", () => _ledger.IsStale(path)));

        As("Developer/", () => { _ledger.RecordSeen(path); return 0; });
        Assert.False(As("Developer/", () => _ledger.IsStale(path)));
    }

    [Fact]
    public void TwoBranchesOfOneAgent_AreSeparateObservers()
    {
        var path = Path.Combine(_dir, "shared.cs");
        File.WriteAllText(path, "v1\n");
        As("Worker/b#1", () => { _ledger.RecordSeen(path); return 0; });
        As("Worker/b#2", () => { File.WriteAllText(path, "v2\n"); _ledger.RecordSeen(path); return 0; });

        Assert.True(As("Worker/b#1", () => _ledger.IsStale(path)));
    }

    // A sweep reports what changed among the files its own observer saw; another's notice is theirs to get.
    [Fact]
    public void Sweep_ReportsOnlyTheCurrentObserversFiles()
    {
        var mine = Path.Combine(_dir, "mine.cs");
        var theirs = Path.Combine(_dir, "theirs.cs");
        File.WriteAllText(mine, "a\n");
        File.WriteAllText(theirs, "a\n");
        As("Developer/", () => { _ledger.RecordSeen(mine); return 0; });
        As("Reviewer/", () => { _ledger.RecordSeen(theirs); return 0; });
        File.WriteAllText(mine, "b\n");
        File.WriteAllText(theirs, "b\n");

        Assert.Equal([mine], As("Developer/", () => _ledger.Sweep()).Select(c => c.Path));
        Assert.Equal([theirs], As("Reviewer/", () => _ledger.Sweep()).Select(c => c.Path));
    }

    // The REPL's ledger has one agent, and it sweeps between turns outside any tool call: that sweep must still see
    // what the agent's tool calls saw.
    [Fact]
    public void WithoutSeparateObservers_ASweepOutsideAToolCallSeesTheAgentsFiles()
    {
        var repl = new FileLedger();
        var path = Path.Combine(_dir, "a.txt");
        File.WriteAllText(path, "one\n");
        As("Assistant/", () => { repl.RecordSeen(path); return 0; });
        File.WriteAllText(path, "one\ntwo\n");

        Assert.Equal([path], repl.Sweep().Select(c => c.Path));
    }

    // Two runs in one process (eval cases, serve tasks) each build a ledger: what one saw never reaches the other.
    [Fact]
    public void TwoLedgers_ShareNothing()
    {
        var path = Seen("a.txt", "one\n");
        var other = new FileLedger { CollectToolChanges = true };
        _ledger.CollectToolChanges = true;
        _ledger.NoteToolChanges([new(path, Deleted: false)]);
        File.WriteAllText(path, "two\n");

        Assert.Empty(other.TakeToolChanges());
        Assert.False(other.IsStale(path));
        Assert.Empty(other.Sweep());
    }
}
