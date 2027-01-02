using fuseraft.Core.Models.Repository;
using fuseraft.Orchestration.Tracking;

namespace FuseraftCli.Tests;

/// <summary>
/// Unit tests for <see cref="EvidenceStore"/>.
///
/// The on-disk graph file is shared by every <see cref="EvidenceStore"/> instance ever
/// pointed at the same path (e.g. successive eval-suite cases run sequentially against the
/// same project). Regression coverage here targets the case where a *later* instance's
/// <see cref="EvidenceStore.SetSessionIdAsync"/> call overwrites the shared file's
/// <c>ActiveSessionId</c> after an *earlier* instance already stamped its own session —
/// queries on the earlier instance must keep using the session it was actually stamped
/// with, not whatever the file says most recently.
/// </summary>
public sealed class EvidenceStoreTests
{
    private static string NewTempGraphPath() =>
        Path.Combine(Path.GetTempPath(), $"evidence-store-test-{Guid.NewGuid():N}.json");

    [Fact]
    public async Task QueryNodes_UsesOwnStampedSession_NotLaterSharedFileOverwrite()
    {
        var path = NewTempGraphPath();
        try
        {
            var storeA = new EvidenceStore(path);
            await storeA.SetSessionIdAsync("session-A");
            await storeA.RecordAsync(
                [new EvidenceNode { NodeType = "FileWrite", SessionId = "session-A", Path = "a.py" }]);

            // Simulate the next eval case starting: a second instance over the same file
            // stamps its own (different) session, overwriting the shared ActiveSessionId.
            var storeB = new EvidenceStore(path);
            await storeB.SetSessionIdAsync("session-B");

            // storeA's own query must still see session-A's evidence, not session-B's
            // (empty) view, even though the file's ActiveSessionId now says "session-B".
            var writtenByA = await storeA.GetWrittenFilePathsAsync();

            Assert.Contains("a.py", writtenByA);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task QueryNodes_FallsBackToFileActiveSessionId_WhenInstanceNeverStamped()
    {
        var path = NewTempGraphPath();
        try
        {
            var writer = new EvidenceStore(path);
            await writer.SetSessionIdAsync("session-A");
            await writer.RecordAsync(
                [new EvidenceNode { NodeType = "FileWrite", SessionId = "session-A", Path = "a.py" }]);

            // A fresh, never-stamped instance over the same file falls back to whatever
            // the file itself says is active — preserving the original read-only-caller behavior.
            var reader = new EvidenceStore(path);
            var written = await reader.GetWrittenFilePathsAsync();

            Assert.Contains("a.py", written);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A path naming the session gives each session its own graph: a serve daemon moving to the next task moves files.
    [Fact]
    public async Task APathNamingTheSession_GivesEachSessionItsOwnGraph()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuseraft_es_{Guid.NewGuid():N}");
        try
        {
            var store = new EvidenceStore(Path.Combine(dir, "{session_id}", "evidence.json"));
            await store.SetSessionIdAsync("one");
            await store.RecordAsync([new EvidenceNode { NodeType = "FileWrite", Path = "/repo/one.cs", SessionId = "one" }]);
            await store.SetSessionIdAsync("two");
            await store.RecordAsync([new EvidenceNode { NodeType = "FileWrite", Path = "/repo/two.cs", SessionId = "two" }]);

            Assert.Equal(Path.Combine(dir, "two", "evidence.json"), store.GraphPath);
            Assert.DoesNotContain("two.cs", File.ReadAllText(Path.Combine(dir, "one", "evidence.json")));
            Assert.DoesNotContain("one.cs", File.ReadAllText(Path.Combine(dir, "two", "evidence.json")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task SetSessionIdAsync_BringsAcrossItsNodesFromThePreV165Graph()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuseraft_es_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            var legacy = Path.Combine(dir, "legacy.json");
            File.WriteAllText(legacy, System.Text.Json.JsonSerializer.Serialize(new EvidenceGraph
            {
                Nodes =
                [
                    new EvidenceNode { Id = "m", NodeType = "FileWrite", Path = "/repo/mine.cs", SessionId = "old" },
                    new EvidenceNode { Id = "t", NodeType = "FileWrite", Path = "/repo/theirs.cs", SessionId = "other" },
                ],
                Edges = [new EvidenceEdge { From = "m", To = "t" }],
            }));
            var store = new EvidenceStore(Path.Combine(dir, "{session_id}", "evidence.json")) { LegacyGraphPath = legacy };

            await store.SetSessionIdAsync("old");

            var graph = System.Text.Json.JsonSerializer.Deserialize<EvidenceGraph>(File.ReadAllText(store.GraphPath!))!;
            Assert.Equal(["/repo/mine.cs"], graph.Nodes.Select(n => n.Path));
            Assert.Empty(graph.Edges);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // As for the change log: an old graph unreadable at one resume comes across at a later one, ordered before every
    // node the resumed run recorded, and only once.
    [Fact]
    public async Task SetSessionIdAsync_BringsAcrossTheOldGraphLater_WhenItWasUnreadable()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuseraft_es_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            var legacy = Path.Combine(dir, "legacy.json");
            var template = Path.Combine(dir, "{session_id}", "evidence.json");
            File.WriteAllText(legacy, "{\"nodes\": [ {\"id\": \"m");
            var first = new EvidenceStore(template) { LegacyGraphPath = legacy };
            await first.SetSessionIdAsync("old");
            await first.RecordAsync([new EvidenceNode { Id = "n", NodeType = "FileWrite", Path = "/repo/new.cs", SessionId = "old", Seq = 1 }]);

            File.WriteAllText(legacy, System.Text.Json.JsonSerializer.Serialize(new EvidenceGraph
            {
                Nodes = [new EvidenceNode { Id = "t", NodeType = "CommandRun", Command = "sh test.sh", SessionId = "old", Seq = 9 }],
            }));
            await new EvidenceStore(template) { LegacyGraphPath = legacy }.SetSessionIdAsync("old");
            await new EvidenceStore(template) { LegacyGraphPath = legacy }.SetSessionIdAsync("old");

            var graph = System.Text.Json.JsonSerializer.Deserialize<EvidenceGraph>(File.ReadAllText(Path.Combine(dir, "old", "evidence.json")))!;
            Assert.Equal(["t", "n"], graph.Nodes.Select(n => n.Id));
            Assert.True(graph.Nodes[0].Seq < graph.Nodes[1].Seq);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task QueriesBeforeASessionIsBound_FindNothing()
    {
        var store = new EvidenceStore(Path.Combine(Path.GetTempPath(), $"fuseraft_es_{Guid.NewGuid():N}", "{session_id}", "evidence.json"));
        Assert.Empty(await store.GetWrittenFilePathsAsync());
    }
}
