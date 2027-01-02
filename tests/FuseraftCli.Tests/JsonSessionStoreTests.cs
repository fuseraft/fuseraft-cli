using System.Text.Json;
using fuseraft.Core.Models;
using fuseraft.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace FuseraftCli.Tests;

public sealed class JsonSessionStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"fuseraft_tests_{Guid.NewGuid():N}");
    private readonly JsonSessionStore _store;

    public JsonSessionStoreTests()
    {
        _store = new JsonSessionStore(NullLogger<JsonSessionStore>.Instance, _tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // SaveAsync / LoadAsync round-trip

    [Fact]
    public async Task RoundTrip_PreservesAllCheckpointFields()
    {
        var original = MakeCheckpoint("abc12300");

        await _store.SaveAsync(original);
        var loaded = await _store.LoadAsync("abc12300");

        Assert.NotNull(loaded);
        Assert.Equal(original.SessionId,  loaded!.SessionId);
        Assert.Equal(original.Task,       loaded.Task);
        Assert.Equal(original.ConfigPath, loaded.ConfigPath);
        Assert.Equal(original.IsComplete, loaded.IsComplete);
        Assert.Single(loaded.Messages);
        Assert.Equal(original.Messages[0].AgentName, loaded.Messages[0].AgentName);
        Assert.Equal(original.Messages[0].Content,   loaded.Messages[0].Content);
        Assert.Equal(original.Messages[0].Role,      loaded.Messages[0].Role);
        Assert.Equal(original.Messages[0].TurnIndex, loaded.Messages[0].TurnIndex);
    }

    [Fact]
    public async Task RoundTrip_KeepsTheTeamDigest_AndAnOldSessionHasNone()
    {
        await _store.SaveAsync(MakeCheckpoint("abc12301") with { TeamDigest = "0123456789abcdef" });
        await _store.SaveAsync(MakeCheckpoint("abc12302"));

        Assert.Equal("0123456789abcdef", (await _store.LoadAsync("abc12301"))!.TeamDigest);
        Assert.Null((await _store.LoadAsync("abc12302"))!.TeamDigest);
    }

    // What a replay routes and checks on is saved as typed fields, not read back out of a call's summary.
    [Fact]
    public async Task RoundTrip_KeepsAHandoffAndAShellCommand_AndAnOlderTurnHasNeither()
    {
        var turn = new fuseraft.Core.Models.Agents.AgentMessage
        {
            AgentName = "Dev", Content = "", Role = "assistant", TurnIndex = 1,
            ToolCalls = [new("shell_run", "command=echo hi", true, 40, "echo hi && echo there"), new("handoff", "goal=Ship it.", true, 60)],
            Handoff = new("review", new() { Goal = "Ship it.", Background = "bg" }, "REPORT"),
        };
        await _store.SaveAsync(MakeCheckpoint("abc12303") with { Messages = [turn] });
        await _store.SaveAsync(MakeCheckpoint("abc12304"));

        var loaded = (await _store.LoadAsync("abc12303"))!.Messages[0];
        Assert.Equal(("review", "Ship it.", "bg", "REPORT"),
            (loaded.Handoff!.Route, loaded.Handoff.Directive!.Goal, loaded.Handoff.Directive.Background, loaded.Handoff.Report));
        Assert.Equal("echo hi && echo there", loaded.ToolCalls![0].Command);
        Assert.Null(loaded.ToolCalls[1].Command);
        Assert.Null((await _store.LoadAsync("abc12304"))!.Messages[0].Handoff);
    }

    // A save cancelled part way (Ctrl-C during a save) used to leave an empty file: the session could no longer resume.
    [Fact]
    public async Task SaveAsync_Cancelled_KeepsTheLastSavedCheckpoint()
    {
        var checkpoint = MakeCheckpoint("a5001001");
        await _store.SaveAsync(checkpoint);
        checkpoint.Messages.Add(new AgentMessage { AgentName = "Coder", Content = "late" });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _store.SaveAsync(checkpoint, new CancellationToken(canceled: true)));

        var loaded = await _store.LoadAsync("a5001001");
        Assert.NotNull(loaded);
        Assert.DoesNotContain(loaded!.Messages, m => m.Content == "late");
        // index.json.lock stays: it's how processes take turns updating the index, not a leftover.
        Assert.Equal(["a5001001.json", "index.json", "index.json.lock"], Directory.GetFiles(_tempDir).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task SaveAsync_UpdatesLastUpdatedAt()
    {
        var checkpoint = MakeCheckpoint("a5001000");
        var before = DateTime.UtcNow.AddSeconds(-1);

        await _store.SaveAsync(checkpoint);

        Assert.True(checkpoint.LastUpdatedAt >= before);
    }

    [Fact]
    public async Task SaveAsync_CreatesFileOnDisk()
    {
        var checkpoint = MakeCheckpoint("f11e7e57");

        await _store.SaveAsync(checkpoint);

        var expectedPath = Path.Combine(_tempDir, "f11e7e57.json");
        Assert.True(File.Exists(expectedPath));
    }

    // LoadAsync — missing session

    [Fact]
    public async Task LoadAsync_ReturnsNull_WhenSessionDoesNotExist()
    {
        var result = await _store.LoadAsync("d0e5f0e1");

        Assert.Null(result);
    }

    // DeleteAsync

    [Fact]
    public async Task DeleteAsync_RemovesFile()
    {
        var checkpoint = MakeCheckpoint("de100100");
        await _store.SaveAsync(checkpoint);

        await _store.DeleteAsync("de100100");

        var reloaded = await _store.LoadAsync("de100100");
        Assert.Null(reloaded);
    }

    [Fact]
    public async Task DeleteAsync_DoesNotThrow_WhenSessionDoesNotExist()
    {
        var ex = await Record.ExceptionAsync(() => _store.DeleteAsync("ab057000"));

        Assert.Null(ex);
    }

    // ListAsync

    [Fact]
    public async Task ListAsync_ReturnsAllSavedCheckpoints()
    {
        await _store.SaveAsync(MakeCheckpoint("11570001"));
        await _store.SaveAsync(MakeCheckpoint("11570002"));
        await _store.SaveAsync(MakeCheckpoint("11570003"));

        var all = await _store.ListAsync();

        Assert.Equal(3, all.Count);
    }

    [Fact]
    public async Task ListAsync_ReturnsMostRecentFirst()
    {
        var first  = MakeCheckpoint("0ade0001");
        var second = MakeCheckpoint("0ade0002");

        await _store.SaveAsync(first);
        await Task.Delay(10);   // ensure timestamps differ
        await _store.SaveAsync(second);

        var all = await _store.ListAsync();

        Assert.Equal("0ade0002", all[0].SessionId);
        Assert.Equal("0ade0001", all[1].SessionId);
    }

    [Fact]
    public async Task ListAsync_ReturnsEmpty_WhenNoSessionsExist()
    {
        var all = await _store.ListAsync();

        Assert.Empty(all);
    }

    // Concurrency

    [Fact]
    public async Task ConcurrentWrites_ToDifferentSessions_DoNotCorrupt()
    {
        const int SessionCount = 20;
        var ids = Enumerable.Range(0, SessionCount)
            .Select(i => $"{i:x2}a1b2c3")
            .ToArray();

        await Parallel.ForEachAsync(ids, async (id, _) =>
        {
            await _store.SaveAsync(MakeCheckpoint(id));
        });

        foreach (var id in ids)
        {
            var loaded = await _store.LoadAsync(id);
            Assert.NotNull(loaded);
            Assert.Equal(id, loaded!.SessionId);
        }
    }

    [Fact]
    public async Task ConcurrentWrites_ToSameSession_DoNotLeaveCorruptFile()
    {
        const string SessionId = "deadbeef";
        const int Writers = 10;

        // All tasks attempt to write different content to the same file concurrently.
        // FileShare.None means some writers will receive IOException (OS serializes access)
        // — that is intentional and prevents partial writes. At least one write must succeed
        // and the file must be a valid, complete checkpoint afterwards.
        var tasks = Enumerable.Range(0, Writers).Select(async i =>
        {
            var checkpoint = new SessionCheckpoint
            {
                SessionId  = SessionId,
                Task       = $"Concurrent write #{i}",
                ConfigPath = "config/test.json",
                IsComplete = false,
                Messages   = [new AgentMessage { AgentName = "A", Content = $"msg {i}", Role = "assistant", TurnIndex = i }]
            };
            try { await _store.SaveAsync(checkpoint); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }  // Windows reports contention as access denied
        });

        var results = await Task.WhenAll(tasks);
        Assert.True(results.Any(r => r), "At least one write should have succeeded.");

        // The file must be readable and represent a complete, valid checkpoint.
        var loaded = await _store.LoadAsync(SessionId);
        Assert.NotNull(loaded);
        Assert.Equal(SessionId, loaded!.SessionId);
        Assert.NotEmpty(loaded.Messages);
    }

    [Fact]
    public async Task ListAsync_UnderConcurrentWrites_DoesNotThrow()
    {
        // Session IDs must be exactly 8 lowercase hex chars.
        var ids = Enumerable.Range(0, 10).Select(i => $"c0ffee{i:x2}").ToArray();

        var writeTask = Task.WhenAll(ids.Select(id => _store.SaveAsync(MakeCheckpoint(id))));

        var listTask = Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            _store.ListAsync()));

        // Neither writes nor concurrent lists should throw.
        var ex = await Record.ExceptionAsync(() => Task.WhenAll(writeTask, listTask));
        Assert.Null(ex);
    }

    // Helpers

    // An index that won't parse used to read as empty and be written back so: every other session vanished from the
    // list. It's a cache of the checkpoints, so it's rebuilt from them, and the unreadable file is kept aside.
    [Fact]
    public async Task ACorruptIndex_IsRebuiltFromTheCheckpoints_NotEmptied()
    {
        await _store.SaveAsync(MakeCheckpoint("a1000001"));
        await _store.SaveAsync(MakeCheckpoint("a1000002"));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "index.json"), "{ \"a1000001\": ");

        await _store.SaveAsync(MakeCheckpoint("a1000003"));

        Assert.Equal(["a1000001", "a1000002", "a1000003"], (await _store.ListIndexAsync()).Select(e => e.SessionId).Order());
        Assert.Single(Directory.GetFiles(_tempDir, "index.json.corrupt-*"));
    }

    [Fact]
    public async Task ListIndexAsync_OnACorruptIndex_ListsEverySavedSession()
    {
        await _store.SaveAsync(MakeCheckpoint("a1000001"));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "index.json"), "not json");

        Assert.Equal(["a1000001"], (await _store.ListIndexAsync()).Select(e => e.SessionId));
    }

    // Two processes saving different sessions at once: each one's entry survives.
    [Fact]
    public async Task ConcurrentSavesFromTwoStores_KeepEveryIndexEntry()
    {
        var other = new JsonSessionStore(NullLogger<JsonSessionStore>.Instance, _tempDir);
        await Task.WhenAll(
            Task.Run(async () => { for (var i = 0; i < 20; i++) await _store.SaveAsync(MakeCheckpoint($"b{i:D7}")); }),
            Task.Run(async () => { for (var i = 0; i < 20; i++) await other.SaveAsync(MakeCheckpoint($"c{i:D7}")); }));

        var index = JsonSerializer.Deserialize<Dictionary<string, object>>(await File.ReadAllTextAsync(Path.Combine(_tempDir, "index.json")))!;
        Assert.Equal(40, index.Count);
    }

    private static SessionCheckpoint MakeCheckpoint(string id) => new()
    {
        SessionId  = id,
        Task       = $"Test task for {id}",
        ConfigPath = "config/test.json",
        IsComplete = false,
        Messages   =
        [
            new AgentMessage
            {
                AgentName = "TestAgent",
                Content   = "Hello from the test agent.",
                Role      = "assistant",
                TurnIndex = 0
            }
        ]
    };
}
