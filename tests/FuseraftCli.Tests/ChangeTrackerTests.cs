using System.Text.Json;
using fuseraft.Core.Models;
using fuseraft.Orchestration;
using fuseraft.Orchestration.Tracking;

namespace FuseraftCli.Tests;

/// <summary>
/// Unit tests for <see cref="ChangeTracker"/> and the <see cref="ChangeLog"/> model.
///
/// The middleware capture path (CapturingMiddleware) requires a live MAF agent
/// invocation and is covered by integration tests. These tests cover the parts
/// that are independently testable:
/// <list type="bullet">
///   <item><see cref="ChangeTracker.SetSessionIdAsync"/> — file I/O and session stamping.</item>
///   <item>CommandRecord Output serialisation / deserialisation — backward-compat contract.</item>
///   <item>FlushTurnAsync with an empty queue — must be a no-op.</item>
/// </list>
/// </summary>
public sealed class ChangeTrackerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft_ct_{Guid.NewGuid():N}");
    private string LogPath => Path.Combine(_dir, "changes.json");

    public ChangeTrackerTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ChangeTracker Tracker() => new(LogPath);

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private async Task<ChangeLog> ReadLog()
    {
        var json = await File.ReadAllTextAsync(LogPath);
        return JsonSerializer.Deserialize<ChangeLog>(json, JsonOpts) ?? new ChangeLog();
    }

    // -------------------------------------------------------------------------
    // SetSessionIdAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SetSessionId_CreatesFile_WhenMissing()
    {
        await Tracker().SetSessionIdAsync("abc12345");

        Assert.True(File.Exists(LogPath));
        var log = await ReadLog();
        Assert.Equal("abc12345", log.ActiveSessionId);
    }

    [Fact]
    public async Task SetSessionId_OverwritesExistingSessionId()
    {
        var tracker = Tracker();
        await tracker.SetSessionIdAsync("session-1");
        await tracker.SetSessionIdAsync("session-2");

        var log = await ReadLog();
        Assert.Equal("session-2", log.ActiveSessionId);
    }

    [Fact]
    public async Task SetSessionId_PreservesExistingEntries()
    {
        // Simulate a log that already has entries from a prior session.
        var existing = new ChangeLog
        {
            ActiveSessionId = "old",
            Entries =
            [
                new ChangeEntry
                {
                    Agent     = "Developer",
                    TurnIndex = 0,
                    Timestamp = DateTime.UtcNow,
                    SessionId = "old",
                    FilesWritten = ["main.go"]
                }
            ]
        };
        await File.WriteAllTextAsync(LogPath, JsonSerializer.Serialize(existing));

        await Tracker().SetSessionIdAsync("new-session");

        var log = await ReadLog();
        Assert.Equal("new-session", log.ActiveSessionId);
        Assert.Single(log.Entries);  // existing entry must not be lost
        Assert.Equal("old", log.Entries[0].SessionId);
    }

    // -------------------------------------------------------------------------
    // A resume runs again every turn its checkpoint never saved; only this session's entries for those turns go.
    [Fact]
    public async Task ReconcileAsync_DropsThisSessionsLaterTurns_AndNothingElse()
    {
        File.WriteAllText(LogPath, JsonSerializer.Serialize(new ChangeLog
        {
            Entries =
            [
                new() { SessionId = "mine",  Agent = "Dev", TurnIndex = 2, CommandsRun = [new() { Command = "kept-earlier" }] },
                new() { SessionId = "mine",  Agent = "Dev", TurnIndex = 3, CommandsRun = [new() { Command = "dropped" }] },
                new() { SessionId = "other", Agent = "Dev", TurnIndex = 5, CommandsRun = [new() { Command = "kept-other" }] },
            ],
        }));
        var tracker = Tracker();
        await tracker.SetSessionIdAsync("mine");

        await tracker.ReconcileAsync(new DurableFrontier(3));

        Assert.Equal(["kept-earlier", "kept-other"], (await ReadLog()).Entries.Select(e => e.CommandsRun[0].Command));
    }

    // A batch stopped part way keeps the branches whose reply was saved, and drops the rest; another batch, and an entry
    // written before branches were named, keep the main flow's rule.
    [Fact]
    public async Task ReconcileAsync_KeepsSavedBranchesOfTheOpenBatch_AndTheLogAndGraphAgree()
    {
        var graphPath = Path.Combine(_dir, "evidence.json");
        File.WriteAllText(LogPath, JsonSerializer.Serialize(new ChangeLog
        {
            Entries =
            [
                new() { SessionId = "s", Agent = "A", TurnIndex = 4, Batch = "open", Branch = 1, CommandsRun = [new() { Command = "saved-branch" }] },
                new() { SessionId = "s", Agent = "B", TurnIndex = 4, Batch = "open", Branch = 2, CommandsRun = [new() { Command = "lost-branch" }] },
                new() { SessionId = "s", Agent = "B", TurnIndex = 2, Batch = "done", Branch = 2, CommandsRun = [new() { Command = "earlier-batch" }] },
                new() { SessionId = "s", Agent = "B", TurnIndex = 4, CommandsRun = [new() { Command = "untagged" }] },
            ],
        }));
        File.WriteAllText(graphPath, JsonSerializer.Serialize(new fuseraft.Core.Models.Repository.EvidenceGraph
        {
            Nodes =
            [
                new() { Id = "n1", SessionId = "s", NodeType = "CommandRun", Turn = 4, Batch = "open", Branch = 1, Command = "saved-branch" },
                new() { Id = "n2", SessionId = "s", NodeType = "CommandRun", Turn = 4, Batch = "open", Branch = 2, Command = "lost-branch" },
                new() { Id = "n3", SessionId = "s", NodeType = "FileWrite", Turn = 4, Batch = "open", Branch = 2, Path = "lost.txt" },
                new() { Id = "n4", SessionId = "other", NodeType = "CommandRun", Turn = 9, Batch = "open", Branch = 2, Command = "other-session" },
            ],
            Edges = [new() { From = "n2", To = "n3", Relation = "produced" }, new() { From = "n1", To = "n4", Relation = "kept" }],
        }));
        var graph = new EvidenceStore(graphPath);
        var tracker = new ChangeTracker(LogPath, evidenceStore: graph);
        await tracker.SetSessionIdAsync("s");

        await tracker.ReconcileAsync(new DurableFrontier(6, "open", new HashSet<int> { 1 }));

        Assert.Equal(["saved-branch", "earlier-batch", "untagged"], (await ReadLog()).Entries.Select(e => e.CommandsRun[0].Command));
        var kept = JsonSerializer.Deserialize<fuseraft.Core.Models.Repository.EvidenceGraph>(File.ReadAllText(graphPath))!;
        Assert.Equal(["n1", "n4"], kept.Nodes.Select(n => n.Id));
        Assert.Equal("kept", Assert.Single(kept.Edges).Relation);
    }

    // Two branches running at once each flush only their own calls, under their own number.
    [Fact]
    public async Task FlushBranchAsync_TakesOnlyItsOwnBranchsCalls()
    {
        var tracker = Tracker();
        await tracker.SetSessionIdAsync("s");
        async Task RunBranch(string agent, int number, string command)
        {
            await Task.Yield();
            tracker.BeginBranch(agent, 3, "batch", number);
            await tracker.TrackAsync("shell_run", new Dictionary<string, object?> { ["command"] = command },
                _ => ValueTask.FromResult<object?>("ok"), agent, CancellationToken.None);
        }
        await Task.WhenAll(RunBranch("A", 1, "cmd-a"), RunBranch("B", 2, "cmd-b"));
        await tracker.TrackAsync("shell_run", new Dictionary<string, object?> { ["command"] = "cmd-main" },
            _ => ValueTask.FromResult<object?>("ok"), "Lead", CancellationToken.None);

        await tracker.FlushBranchAsync("A", 3, "batch", 1);
        var afterA = (await ReadLog()).Entries;
        await tracker.FlushTurnAsync("Lead", 4);
        await tracker.FlushBranchAsync("B", 3, "batch", 2);

        Assert.Equal(("cmd-a", 1), (Assert.Single(Assert.Single(afterA).CommandsRun).Command, afterA[0].Branch!.Value));
        Assert.Equal([("A", "cmd-a", (int?)1), ("Lead", "cmd-main", null), ("B", "cmd-b", 2)],
            (await ReadLog()).Entries.Select(e => (e.Agent, e.CommandsRun.Single().Command, e.Branch)));
    }

    // Without a session there is no telling whose entries are whose.
    [Fact]
    public async Task ReconcileAsync_WithoutASession_KeepsEverything()
    {
        File.WriteAllText(LogPath, JsonSerializer.Serialize(new ChangeLog
        {
            Entries = [new() { Agent = "Dev", TurnIndex = 3, CommandsRun = [new() { Command = "kept" }] }],
        }));

        await Tracker().ReconcileAsync(new DurableFrontier(0));

        Assert.Single((await ReadLog()).Entries);
    }

    // FlushTurnAsync — empty queue
    // -------------------------------------------------------------------------

    [Fact]
    public async Task FlushTurnAsync_FilesAToolChanged_CountAsWrittenOrDeleted()
    {
        var ledger  = new fuseraft.Infrastructure.Context.FileLedger();
        var graphPath = Path.Combine(_dir, "evidence.json");
        var tracker = new ChangeTracker(LogPath, evidenceStore: new EvidenceStore(graphPath), ledger: ledger);
        ledger.NoteToolChanges([
            new("/repo/src/a.cs", Deleted: false),
            new("/repo/src/old.cs", Deleted: true),
        ]);

        await tracker.FlushTurnAsync("Developer", 0);

        var entry = Assert.Single((await ReadLog()).Entries);
        Assert.Contains("/repo/src/a.cs", entry.FilesWritten);
        Assert.Contains("/repo/src/old.cs", entry.FilesDeleted);
        // The graph, which gates read first, records them as the log does.
        var nodes = JsonSerializer.Deserialize<fuseraft.Core.Models.Repository.EvidenceGraph>(File.ReadAllText(graphPath))!.Nodes;
        Assert.Equal([("FileWrite", "/repo/src/a.cs"), ("FileDelete", "/repo/src/old.cs")], nodes.Select(n => (n.NodeType, n.Path!)));
    }

    // Freshness: each change records its place in the session's order and the file's content before and after it; a
    // shell run takes its place when it starts, and files it changed without naming them share its place.
    [Fact]
    public async Task FileChanges_RecordOrderAndContent_AndARunsOwnEditsShareItsPlace()
    {
        var ledger = new fuseraft.Infrastructure.Context.FileLedger();
        var graphPath = Path.Combine(_dir, "evidence.json");
        var tracker = new ChangeTracker(LogPath, evidenceStore: new EvidenceStore(graphPath), ledger: ledger) { WorkRoot = _dir };
        await tracker.SetSessionIdAsync("s");
        tracker.BeginTurn("Dev", 0);
        var file = Path.Combine(_dir, "a.txt");
        File.WriteAllText(file, "one");

        await tracker.TrackAsync("write_file", new Dictionary<string, object?> { ["path"] = "a.txt" },
            _ => { File.WriteAllText(file, "two"); return ValueTask.FromResult<object?>("ok"); }, "Dev", CancellationToken.None);
        // As the middleware runs it: the ledger notes what changed during the call after the call returns, tied to its id.
        await tracker.TrackAsync("shell_run", new Dictionary<string, object?> { ["command"] = "fmt" },
            _ => { File.WriteAllText(file, "two, formatted"); return ValueTask.FromResult<object?>("done"); }, "Dev", "call-fmt", CancellationToken.None);
        ledger.NoteToolChanges([new(file, Deleted: false) { CallId = "call-fmt", Hashed = true, Before = Hash("two"), After = Hash("two, formatted") }]);
        await tracker.TrackAsync("delete_file", new Dictionary<string, object?> { ["path"] = file },
            _ => { File.Delete(file); return ValueTask.FromResult<object?>("ok"); }, "Dev", CancellationToken.None);
        await tracker.FlushTurnAsync("Dev", 0);

        var entry = Assert.Single((await ReadLog()).Entries);
        var states = entry.FileStates!.OrderBy(f => f.Seq).ToList();
        var run = Assert.Single(entry.CommandsRun).Seq!.Value;
        Assert.True(states[0].Seq < run && states[2].Seq > run);
        Assert.Equal(run, states[1].Seq);
        Assert.Equal((Hash("one"), Hash("two")), (states[0].Before, states[0].After));
        Assert.Equal((Hash("two"), Hash("two, formatted")), (states[1].Before, states[1].After));
        Assert.Equal(FileStateRecord.Absent, states[2].After);
        var nodes = JsonSerializer.Deserialize<fuseraft.Core.Models.Repository.EvidenceGraph>(File.ReadAllText(graphPath))!.Nodes;
        Assert.Equal(["FileWrite", "FileDelete", "FileWrite", "CommandRun"], nodes.Select(n => n.NodeType));
        Assert.Equal(Hash("one"), nodes.First(n => n.Seq == states[0].Seq).PriorHash);

        static string Hash(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    private static Dictionary<string, object?> Cmd(string command) => new() { ["command"] = command };
    private static ValueTask<object?> Ok(CancellationToken _) => ValueTask.FromResult<object?>("ok");

    // A change found before a call is ordered before it, so it makes an earlier pass stale but not this call's. It counts
    // for freshness only: nobody's tool wrote it, so it isn't a file written.
    [Fact]
    public async Task AChangeFoundBeforeACall_OrdersBeforeIt_AndIsNotAFileWritten()
    {
        var ledger = new fuseraft.Infrastructure.Context.FileLedger();
        var graphPath = Path.Combine(_dir, "evidence.json");
        var tracker = new ChangeTracker(LogPath, evidenceStore: new EvidenceStore(graphPath), ledger: ledger);
        await tracker.SetSessionIdAsync("s");
        tracker.BeginTurn("Dev", 0);
        await tracker.TrackAsync("shell_run", Cmd("test"), Ok, "Dev", "c1", CancellationToken.None);
        ledger.NoteToolChanges([new("/w/a.cs", Deleted: false) { CallId = "c1", Outside = true, Hashed = true, Before = "h1", After = "h2" }]);
        await tracker.FlushTurnAsync("Dev", 0);

        var entry = Assert.Single((await ReadLog()).Entries);
        Assert.True(Assert.Single(entry.FileStates!).Seq < entry.CommandsRun[0].Seq);
        Assert.Empty(entry.FilesWritten);
        var nodes = JsonSerializer.Deserialize<fuseraft.Core.Models.Repository.EvidenceGraph>(File.ReadAllText(graphPath))!.Nodes;
        Assert.Contains(nodes, n => n.NodeType == ChangeTracker.ChangedOutsideNode && n.Path == "/w/a.cs");
    }

    // While another mutating call runs alongside a run, or a background job may still be running, what changed during the
    // run can't be told from their changes: it orders after the run, so the run's pass doesn't claim it.
    [Theory]
    [InlineData("alone", false)]
    [InlineData("overlap", true)]
    [InlineData("background", true)]
    public async Task ARunsOwnChanges_AreItsOwnOnlyWhenNothingElseCouldHaveMadeThem(string situation, bool after)
    {
        var ledger = new fuseraft.Infrastructure.Context.FileLedger();
        var tracker = new ChangeTracker(LogPath, ledger: ledger);
        await tracker.SetSessionIdAsync("s");
        tracker.BeginTurn("Dev", 0);
        if (situation == "background")
            await tracker.TrackAsync("shell_run_background", Cmd("serve"), _ => ValueTask.FromResult<object?>("Background job started. Job ID: 1"), "Dev", "bg", CancellationToken.None);
        await tracker.TrackAsync("shell_run", Cmd("test"), async ct =>
        {
            if (situation == "overlap")
                await tracker.TrackAsync("write_file", new Dictionary<string, object?> { ["path"] = Path.Combine(_dir, "other.txt") }, Ok, "Other", "w", ct);
            return "ok";
        }, "Dev", "run", CancellationToken.None);
        ledger.NoteToolChanges([new("/w/a.cs", Deleted: false) { CallId = "run", Hashed = true, Before = "h1", After = "h2" }]);
        await tracker.FlushTurnAsync("Dev", 0);

        var entries = (await ReadLog()).Entries;
        var run = entries.SelectMany(e => e.CommandsRun).Single(c => c.Command == "test").Seq;
        var change = entries.SelectMany(e => e.FileStates ?? []).Single(f => f.Path == "/w/a.cs").Seq;
        Assert.Equal(after, change > run);
        if (!after) Assert.Equal(run, change);
    }

    // A run's declared dependencies are read when it finishes, whether or not any tool opened their files; if they changed
    // while another call ran alongside it, they have no state the run can claim.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARun_RecordsWhatItsDeclaredDependenciesHeld(bool overlap)
    {
        var src = Path.Combine(_dir, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.cs"), "one");
        var scope = fuseraft.Orchestration.Validation.VerificationScope.For(["src/**"], [], _dir);
        var tracker = new ChangeTracker(LogPath) { WorkRoot = _dir, DeclaredDependencies = _ => scope };
        await tracker.SetSessionIdAsync("s");
        await tracker.TrackAsync("shell_run", Cmd("test"), async ct =>
        {
            File.WriteAllText(Path.Combine(src, "a.cs"), "two");
            if (overlap)
                await tracker.TrackAsync("write_file", new Dictionary<string, object?> { ["path"] = Path.Combine(_dir, "x.txt") }, Ok, "Other", "w", ct);
            return "ok";
        }, "Dev", "run", CancellationToken.None);
        await tracker.FlushTurnAsync("Dev", 0);

        var input = Assert.Single((await ReadLog()).Entries.SelectMany(e => e.CommandsRun).Single(c => c.Command == "test").Inputs!);
        Assert.Equal("src/**", input.Glob);
        if (overlap)
        {
            Assert.Null(input.Digest);
            Assert.StartsWith("changed while it ran", input.Problem);
        }
        else
            Assert.Equal(scope.Snapshot("src/**").Digest, input.Digest);
    }

    // A run takes its place when it starts: a change another branch makes while it runs orders after it, so the run
    // can't pass for a file it may have read before the change.
    [Fact]
    public async Task ARunTakesItsPlaceWhenItStarts()
    {
        var tracker = new ChangeTracker(LogPath) { WorkRoot = _dir };
        await tracker.SetSessionIdAsync("s");
        var file = Path.Combine(_dir, "b.txt");

        await tracker.TrackAsync("shell_run", new Dictionary<string, object?> { ["command"] = "slow test" }, async _ =>
        {
            await tracker.TrackAsync("write_file", new Dictionary<string, object?> { ["path"] = file },
                _ => { File.WriteAllText(file, "mid-run"); return ValueTask.FromResult<object?>("ok"); }, "Other", CancellationToken.None);
            return "passed";
        }, "Dev", CancellationToken.None);
        await tracker.FlushTurnAsync("Dev", 0);

        var entries = (await ReadLog()).Entries;
        Assert.True(entries.Single(e => e.Agent == "Other").FileStates!.Single().Seq > entries.Single(e => e.Agent == "Dev").CommandsRun.Single().Seq);
    }

    // A resumed session goes on from the last place it saved, so what it does next orders after all of that.
    [Fact]
    public async Task SetSessionId_ContinuesTheSessionsOrder()
    {
        File.WriteAllText(LogPath, JsonSerializer.Serialize(new ChangeLog
        {
            Entries = [new() { SessionId = "s", Agent = "Dev", CommandsRun = [new() { Command = "t", Seq = 7 }],
                FileStates = [new() { Path = "x", Seq = 9 }] }],
        }));
        var tracker = Tracker();
        await tracker.SetSessionIdAsync("s");
        await tracker.TrackAsync("shell_run", new Dictionary<string, object?> { ["command"] = "again" },
            _ => ValueTask.FromResult<object?>("ok"), "Dev", CancellationToken.None);
        await tracker.FlushTurnAsync("Dev", 1);

        Assert.True((await ReadLog()).Entries[^1].CommandsRun[0].Seq > 9);
    }

    // A stopped try's records go, but what it changed is still on disk: a file that no longer holds what the saved record
    // says becomes one change after everything saved, and one it put back as it was doesn't.
    [Fact]
    public async Task ReconcileAsync_RecordsWhatAStoppedTryLeftChanged()
    {
        var graphPath = Path.Combine(_dir, "evidence.json");
        var changed = Path.Combine(_dir, "changed.txt");
        var restored = Path.Combine(_dir, "restored.txt");
        File.WriteAllText(changed, "lost edit");
        File.WriteAllText(restored, "saved");
        var saved = HashOf(restored);
        File.WriteAllText(LogPath, JsonSerializer.Serialize(new ChangeLog
        {
            Entries =
            [
                new() { SessionId = "s", Agent = "Dev", TurnIndex = 0, CommandsRun = [new() { Command = "test", Seq = 1 }],
                    FileStates = [new() { Path = restored, Seq = 2, Before = "old", After = saved }] },
                new() { SessionId = "s", Agent = "Dev", TurnIndex = 1, FilesWritten = [changed, restored],
                    FileStates = [new() { Path = changed, Seq = 3, Before = "orig", After = "lost" },
                                  new() { Path = restored, Seq = 4, Before = saved, After = "x" }] },
            ],
        }));
        var tracker = new ChangeTracker(LogPath, evidenceStore: new EvidenceStore(graphPath));
        await tracker.SetSessionIdAsync("s");

        await tracker.ReconcileAsync(new DurableFrontier(1));

        var log = await ReadLog();
        var stopped = Assert.Single(log.Entries, e => e.Agent == ChangeTracker.StoppedTryAgent);
        var state = Assert.Single(stopped.FileStates!);
        Assert.Equal((changed, "orig", HashOf(changed)), (state.Path, state.Before, state.After));
        Assert.True(state.Seq > 4);
        Assert.Empty(stopped.FilesWritten);
        var nodes = JsonSerializer.Deserialize<fuseraft.Core.Models.Repository.EvidenceGraph>(File.ReadAllText(graphPath))!.Nodes;
        Assert.Equal(ChangeTracker.StoppedTryChange, Assert.Single(nodes).NodeType);

        static string HashOf(string path) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
    }

    // Each command keeps the exit code it ended with; one that never finished (denied, timed out) has none, rather than a
    // made-up 1. A background job is recorded as started, not run.
    [Fact]
    public async Task ShellCalls_KeepTheirOwnExitCodeAndMechanism()
    {
        var graphPath = Path.Combine(_dir, "evidence.json");
        var tracker = new ChangeTracker(LogPath, evidenceStore: new EvidenceStore(graphPath));
        async Task Run(string tool, string key, string command, string result) =>
            await tracker.TrackAsync(tool, new Dictionary<string, object?> { [key] = command },
                _ => ValueTask.FromResult<object?>(result), "Dev", CancellationToken.None);
        await Run("shell_run", "command", "ok", "fine");
        await Run("shell_run", "command", "bad", "[EXIT 3]\nboom");
        await Run("shell_run", "command", "denied", "[DENIED] Shell command blocked by user.");
        await Run("shell_run", "command", "slow", "[TIMEOUT] after 60s");
        await Run("shell_run_script", "script", "set -e\nmake", "built");
        await Run("shell_run_background", "command", "serve", "Background job started. Job ID: 1");
        await Run("shell_run_background", "command", "refused", "[DENIED] no");

        await tracker.FlushTurnAsync("Dev", 0);

        var entry = Assert.Single((await ReadLog()).Entries);
        Assert.Equal(
            [("ok", true, (int?)0, (string?)null), ("bad", false, 3, null), ("denied", false, null, null), ("slow", false, null, null),
             ("set -e\nmake", true, 0, "script")],
            entry.CommandsRun.Select(c => (c.Command, c.Succeeded, c.ExitCode, c.Via)));
        Assert.Equal(["serve"], entry.CommandsStarted);
        var nodes = JsonSerializer.Deserialize<fuseraft.Core.Models.Repository.EvidenceGraph>(File.ReadAllText(graphPath))!.Nodes;
        Assert.Equal(
            [("CommandRun", "ok", (int?)0, (string?)null), ("CommandRun", "bad", 3, null), ("CommandRun", "denied", null, null),
             ("CommandRun", "slow", null, null), ("CommandRun", "set -e\nmake", 0, "script"), ("CommandStarted", "serve", null, "background")],
            nodes.Select(n => (n.NodeType, n.Command!, n.ExitCode, n.Via)));
    }

    // A turn that only started a background job is still a turn with something to record.
    [Fact]
    public async Task FlushTurnAsync_ATurnThatOnlyStartedAJob_IsRecorded()
    {
        var tracker = Tracker();
        await tracker.TrackAsync("shell_run_background", new Dictionary<string, object?> { ["command"] = "serve" },
            _ => ValueTask.FromResult<object?>("Background job started. Job ID: 1"), "Dev", CancellationToken.None);

        await tracker.FlushTurnAsync("Dev", 0);

        Assert.Equal(["serve"], Assert.Single((await ReadLog()).Entries).CommandsStarted);
    }

    [Fact]
    public async Task FlushTurnAsync_EmptyQueue_DoesNotWriteFile()
    {
        var tracker = Tracker();
        await tracker.FlushTurnAsync("Developer", 0);

        Assert.False(File.Exists(LogPath));
    }

    // -------------------------------------------------------------------------
    // CommandRecord Output — serialisation contract
    // -------------------------------------------------------------------------

    [Fact]
    public void CommandRecord_Output_SerializesToJson()
    {
        var record = new CommandRecord { Command = "go test ./...", Succeeded = true, Output = "ok  \twebapp\t0.017s" };

        var json = JsonSerializer.Serialize(record);

        Assert.Contains("\"Output\"", json);
        Assert.Contains("ok", json);
    }

    [Fact]
    public void CommandRecord_NullOutput_OmittedFromJson()
    {
        // Output=null must be omitted by WhenWritingNull so old records stay compact
        // and backward-compatible parsers don't see an unexpected key.
        var log = new ChangeLog
        {
            Entries = [
                new ChangeEntry
                {
                    Agent       = "Developer",
                    TurnIndex   = 0,
                    Timestamp   = DateTime.UtcNow,
                    CommandsRun = [new CommandRecord { Command = "go build ./...", Succeeded = true }]
                }
            ]
        };
        var opts = new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        var json = JsonSerializer.Serialize(log, opts);

        Assert.DoesNotContain("\"Output\"", json);
    }

    [Fact]
    public void CommandRecord_NullOutput_DeserializesFromLegacyJson()
    {
        // Records written before output capture was introduced have no Output field.
        // They must deserialise without error and Output must be null.
        const string legacy = """{"Command":"go test ./...","succeeded":true}""";

        var record = JsonSerializer.Deserialize<CommandRecord>(legacy, JsonOpts);

        Assert.NotNull(record);
        Assert.Equal("go test ./...", record!.Command);
        Assert.True(record.Succeeded);
        Assert.Null(record.Output);
    }

    [Fact]
    public void CommandRecord_WithOutput_RoundTrips()
    {
        const string output = "=== RUN TestFoo\n--- PASS: TestFoo (0.00s)\nok  webapp  0.013s";
        var original = new CommandRecord { Command = "go test ./...", Succeeded = true, Output = output };

        var json   = JsonSerializer.Serialize(original);
        var parsed = JsonSerializer.Deserialize<CommandRecord>(json, JsonOpts);

        Assert.Equal(original.Command,   parsed!.Command);
        Assert.Equal(original.Succeeded, parsed.Succeeded);
        Assert.Equal(original.Output,    parsed.Output);
    }

    // -------------------------------------------------------------------------
    // ChangeLog ActiveSessionId — cross-session contamination guard
    // -------------------------------------------------------------------------

    [Fact]
    public void ChangeLog_ActiveSessionId_NullByDefault()
    {
        var log = new ChangeLog();
        Assert.Null(log.ActiveSessionId);
    }

    [Fact]
    public async Task SetSessionId_TwoDifferentTrackers_ShareTheSameFile_SecondWins()
    {
        // Simulates a restart where a new ChangeTracker instance opens an existing file.
        await Tracker().SetSessionIdAsync("first");
        await Tracker().SetSessionIdAsync("second");

        var log = await ReadLog();
        Assert.Equal("second", log.ActiveSessionId);
    }

    // -------------------------------------------------------------------------
    // Session ownership (docs/concurrency.md)
    // -------------------------------------------------------------------------

    private static async Task RecordTurn(ChangeTracker tracker, string file, int turn)
    {
        tracker.RecordFileChanges("Developer", [new(file, Deleted: false)]);
        await tracker.FlushTurnAsync("Developer", turn);
    }

    private static ChangeLog Read(string path) =>
        JsonSerializer.Deserialize<ChangeLog>(File.ReadAllText(path), JsonOpts) ?? new ChangeLog();

    // Each session has its own log: a concurrent run in the same project writes another file.
    [Fact]
    public async Task APathNamingTheSession_GivesEachSessionItsOwnLog()
    {
        var template = Path.Combine(_dir, "{session_id}", "changes.json");
        var a = new ChangeTracker(template);
        var b = new ChangeTracker(template);
        await a.SetSessionIdAsync("a");
        await b.SetSessionIdAsync("b");

        await RecordTurn(a, "/repo/a.cs", 0);
        await RecordTurn(b, "/repo/b.cs", 0);

        Assert.Equal(Path.Combine(_dir, "a", "changes.json"), a.LogPath);
        Assert.Equal(["/repo/a.cs"], Read(a.LogPath!).Entries.SelectMany(e => e.FilesWritten));
        Assert.Equal(["/repo/b.cs"], Read(b.LogPath!).Entries.SelectMany(e => e.FilesWritten));
    }

    // Two trackers on one file (as before v1.65.0, or a team that points both at one path) used to lose each other's entries.
    [Fact]
    public async Task TwoTrackersOnOneLog_LoseNoEntries()
    {
        var a = new ChangeTracker(LogPath);
        var b = new ChangeTracker(LogPath);
        await a.SetSessionIdAsync("a");
        await b.SetSessionIdAsync("b");

        await Task.WhenAll(
            Task.Run(async () => { for (var i = 0; i < 40; i++) await RecordTurn(a, $"/repo/a{i}.cs", i); }),
            Task.Run(async () => { for (var i = 0; i < 40; i++) await RecordTurn(b, $"/repo/b{i}.cs", i); }));

        var log = await ReadLog();
        Assert.Equal(40, log.Entries.Count(e => e.SessionId == "a"));
        Assert.Equal(40, log.Entries.Count(e => e.SessionId == "b"));
    }

    // A serve daemon moves one tracker from task to task: the next task starts a log of its own.
    [Fact]
    public async Task SetSessionIdAsync_ToAnotherSession_MovesToItsLog()
    {
        var template = Path.Combine(_dir, "{session_id}", "changes.json");
        var tracker = new ChangeTracker(template);
        await tracker.SetSessionIdAsync("first");
        await RecordTurn(tracker, "/repo/first.cs", 0);

        await tracker.SetSessionIdAsync("second");
        await RecordTurn(tracker, "/repo/second.cs", 0);

        Assert.Equal(["/repo/first.cs"], Read(Path.Combine(_dir, "first", "changes.json")).Entries.SelectMany(e => e.FilesWritten));
        Assert.Equal(["/repo/second.cs"], Read(Path.Combine(_dir, "second", "changes.json")).Entries.SelectMany(e => e.FilesWritten));
    }

    [Fact]
    public async Task FlushTurnAsync_BeforeASessionIsBound_SaysSo()
    {
        var tracker = new ChangeTracker(Path.Combine(_dir, "{session_id}", "changes.json"));
        tracker.RecordFileChanges("Developer", [new("/repo/a.cs", Deleted: false)]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => tracker.FlushTurnAsync("Developer", 0));
        Assert.Contains("none is bound", ex.Message);
    }

    // A session begun before v1.65.0 resumes with its own entries from the project-wide log, and no other session's.
    [Fact]
    public async Task SetSessionIdAsync_BringsAcrossItsEntriesFromThePreV165Log()
    {
        var legacy = Path.Combine(_dir, "legacy-changes.json");
        await File.WriteAllTextAsync(legacy, JsonSerializer.Serialize(new ChangeLog
        {
            Entries =
            [
                new ChangeEntry { SessionId = "old", Agent = "Developer", FilesWritten = ["/repo/mine.cs"] },
                new ChangeEntry { SessionId = "other", Agent = "Developer", FilesWritten = ["/repo/theirs.cs"] },
            ],
        }));
        var tracker = new ChangeTracker(Path.Combine(_dir, "{session_id}", "changes.json")) { LegacyLogPath = legacy };

        await tracker.SetSessionIdAsync("old");

        Assert.Equal(["/repo/mine.cs"], Read(tracker.LogPath!).Entries.SelectMany(e => e.FilesWritten));
        Assert.Equal(2, Read(legacy).Entries.Count);
    }

    [Fact]
    public async Task SetSessionIdAsync_ImportsThePreV165EntriesOnce()
    {
        var legacy = Path.Combine(_dir, "legacy-changes.json");
        await File.WriteAllTextAsync(legacy, JsonSerializer.Serialize(new ChangeLog
        {
            Entries = [new ChangeEntry { SessionId = "old", Agent = "Developer", FilesWritten = ["/repo/mine.cs"] }],
        }));
        var template = Path.Combine(_dir, "{session_id}", "changes.json");

        await new ChangeTracker(template) { LegacyLogPath = legacy }.SetSessionIdAsync("old");
        await new ChangeTracker(template) { LegacyLogPath = legacy }.SetSessionIdAsync("old");

        Assert.Single(Read(Path.Combine(_dir, "old", "changes.json")).Entries);
    }

    // The lease keeps a second process off a session, but if two binds of it did import at once, the store's
    // read-modify-write lock still brings the old entries across once.
    [Fact]
    public async Task SetSessionIdAsync_TwoBindsImportingAtOnce_BringTheOldEntriesAcrossOnce()
    {
        var legacy = Path.Combine(_dir, "legacy-changes.json");
        await File.WriteAllTextAsync(legacy, JsonSerializer.Serialize(new ChangeLog
        {
            Entries = [.. Enumerable.Range(0, 50).Select(i => new ChangeEntry { SessionId = "old", Agent = "Developer", TurnIndex = i, FilesWritten = [$"/repo/{i}.cs"] })],
        }));
        var template = Path.Combine(_dir, "{session_id}", "changes.json");
        using var start = new Barrier(8);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            var tracker = new ChangeTracker(template) { LegacyLogPath = legacy };
            start.SignalAndWait();
            await tracker.SetSessionIdAsync("old");
        })));

        Assert.Equal(50, Read(Path.Combine(_dir, "old", "changes.json")).Entries.Count);
        Assert.Equal(50, Read(legacy).Entries.Count);
    }

    // The old log couldn't be read when the session resumed (an older fuseraft rewriting it in place, say) and the
    // resumed run went on recording. Its pre-v1.65.0 entries must still come across on a later resume, not be lost
    // because the session's own log is no longer empty.
    [Fact]
    public async Task SetSessionIdAsync_ImportsThePreV165EntriesLater_WhenTheOldLogWasUnreadable()
    {
        var legacy = Path.Combine(_dir, "legacy-changes.json");
        var template = Path.Combine(_dir, "{session_id}", "changes.json");
        await File.WriteAllTextAsync(legacy, "{\"entries\": [ {\"sessionId\": \"old\", \"agent\": \"Dev");

        var first = new ChangeTracker(template) { LegacyLogPath = legacy };
        await first.SetSessionIdAsync("old");
        await RecordTurn(first, "/repo/new.cs", 5);

        await File.WriteAllTextAsync(legacy, JsonSerializer.Serialize(new ChangeLog
        {
            Entries = [new ChangeEntry
            {
                SessionId = "old", Agent = "Tester", TurnIndex = 2, FilesWritten = ["/repo/old.cs"],
                CommandsRun = [new CommandRecord { Command = "sh test.sh", Succeeded = true, ExitCode = 0, Seq = 7 }],
            }],
        }));
        await new ChangeTracker(template) { LegacyLogPath = legacy }.SetSessionIdAsync("old");
        await new ChangeTracker(template) { LegacyLogPath = legacy }.SetSessionIdAsync("old");

        var entries = Read(Path.Combine(_dir, "old", "changes.json")).Entries;
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.FilesWritten.Contains("/repo/old.cs"));
        // The old test ran before anything the resumed run did: a late import must not make it look newer than the
        // resumed run's write, or a gate would count it as verifying that write.
        var oldTest = entries.SelectMany(e => e.CommandsRun).Single().Seq!.Value;
        var newWrite = entries.SelectMany(e => e.FileStates ?? []).Single(f => f.Path == "/repo/new.cs").Seq;
        Assert.True(oldTest < newWrite, $"old test seq {oldTest} is not before the new write's {newWrite}");
    }

    // #420: every earlier run's records were read and rewritten on each flush, so a run's cost grew with the project's
    // history. Now a run reads and writes only its own log: with a thousand earlier sessions beside it (and a
    // pre-v1.65.0 project log holding all of them), its log is byte for byte what it is in an empty project.
    [Fact]
    public async Task ASessionsLog_DoesNotGrowWithEarlierSessions()
    {
        async Task<string> RunInProject(string project, int earlier)
        {
            var template = Path.Combine(project, "{session_id}", "changes.json");
            var legacy = Path.Combine(project, "legacy.json");
            Directory.CreateDirectory(project);
            var old = new ChangeLog();
            for (var i = 0; i < earlier; i++)
            {
                var entries = Enumerable.Range(0, 5).Select(t => new ChangeEntry { SessionId = $"old{i}", Agent = "Developer", TurnIndex = t, FilesWritten = [$"/repo/f{i}_{t}.cs"] }).ToList();
                Directory.CreateDirectory(Path.Combine(project, $"old{i}"));
                File.WriteAllText(Path.Combine(project, $"old{i}", "changes.json"), JsonSerializer.Serialize(new ChangeLog { Entries = entries }));
                old.Entries.AddRange(entries);
            }
            File.WriteAllText(legacy, JsonSerializer.Serialize(old));

            var tracker = new ChangeTracker(template) { LegacyLogPath = legacy };
            await tracker.SetSessionIdAsync("current");
            for (var t = 0; t < 3; t++) await RecordTurn(tracker, $"/repo/current{t}.cs", t);
            return tracker.LogPath!;
        }

        var empty = await RunInProject(Path.Combine(_dir, "empty"), 0);
        var busy = await RunInProject(Path.Combine(_dir, "busy"), 1_000);

        var (a, b) = (Read(empty), Read(busy));
        Assert.Equal(3, b.Entries.Count);
        Assert.All(b.Entries, e => Assert.Equal("current", e.SessionId));
        Assert.Equal(a.Entries.SelectMany(e => e.FilesWritten), b.Entries.SelectMany(e => e.FilesWritten));
        Assert.InRange(new FileInfo(busy).Length, new FileInfo(empty).Length - 200, new FileInfo(empty).Length + 200);
    }
}
