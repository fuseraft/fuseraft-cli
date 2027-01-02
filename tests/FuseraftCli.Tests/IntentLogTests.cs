using fuseraft.Orchestration.Tracking;

namespace FuseraftCli.Tests;

public sealed class IntentLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft_intents_{Guid.NewGuid():N}");

    public IntentLogTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Dictionary<string, object?> Args(string path) => new() { ["path"] = path };

    // Two sessions in one intent log (a serve daemon before v1.65.0): compaction of one read the other's intents for
    // the same turn numbers.
    [Fact]
    public async Task Readers_AnswerForTheirOwnSessionOnly()
    {
        var path = Path.Combine(_dir, "intents.json");
        var mine = new IntentLog(path);
        mine.SetSessionId("mine");
        var theirs = new IntentLog(path);
        theirs.SetSessionId("theirs");
        await mine.RecordPendingAsync("Developer", 1, "write_file", Args("mine.cs"));
        await theirs.RecordPendingAsync("Developer", 1, "write_file", Args("theirs.cs"));

        var inRange = await mine.GetIntentsForRangeAsync(0, 5);
        var all = await mine.GetAllIntentsAsync();

        Assert.All(inRange.Concat(all), e => Assert.Equal("mine", e.SessionId));
        Assert.Single(all);
    }

    // SetSessionId resolves the template each time, not the path it resolved last: a second task gets its own file.
    [Fact]
    public async Task SetSessionId_AgainMovesToTheNextSessionsFile()
    {
        var log = new IntentLog(Path.Combine(_dir, "{session_id}", "intents.json"));
        log.SetSessionId("one");
        await log.RecordPendingAsync("Developer", 0, "write_file", Args("one.cs"));
        log.SetSessionId("two");
        await log.RecordPendingAsync("Developer", 0, "write_file", Args("two.cs"));

        Assert.DoesNotContain("two.cs", File.ReadAllText(Path.Combine(_dir, "one", "intents.json")));
        Assert.DoesNotContain("one.cs", File.ReadAllText(Path.Combine(_dir, "two", "intents.json")));
    }
}
