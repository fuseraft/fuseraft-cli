using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplStatusLineTests
{
    private static readonly ReplStatus Status = new("claude-opus-5-5", 3, 0.42, ContextLevel.Clear, ["plan"], 1000, 200, 800, 0.0123m);

    [Fact]
    public void Clean_KeepsTheFirstLineAndColors_DropsOtherEscapes()
    {
        Assert.Equal("main \u001b[32m✓\u001b[0m", ReplStatusLine.Clean("\n main \u001b[32m✓\u001b[0m\nsecond line"));
        Assert.Equal("titlemoved", ReplStatusLine.Clean("\u001b]0;evil\u0007title\u001b[2Jmoved"));
        Assert.Equal("ab", ReplStatusLine.Clean("a\u0007b"));
        Assert.Null(ReplStatusLine.Clean("  \n\n"));
        Assert.Equal(500, ReplStatusLine.Clean(new string('x', 900))!.Length);
    }

    [Fact]
    public void Payload_CarriesTheStatus()
    {
        var json = ReplStatusLine.Payload(Status, "/work", "abc123");
        Assert.Contains("\"model\":\"claude-opus-5-5\"", json);
        Assert.Contains("\"costUsd\":0.0123", json);
        Assert.Contains("\"sessionId\":\"abc123\"", json);
    }

    [Fact]
    public async Task Run_ReturnsWhatTheCommandPrinted_FromTheJsonOnStdin()
    {
        if (OperatingSystem.IsWindows()) return;
        var json = ReplStatusLine.Payload(Status, Path.GetTempPath(), "s1");
        var line = await ReplStatusLine.RunAsync(["sh", "-c", "grep -o '\"turn\":[0-9]*'"], json, Path.GetTempPath(), CancellationToken.None);
        Assert.Equal("\"turn\":3", line);
    }

    [Fact]
    public async Task Run_GivesNothing_OnFailureMissingProgramOrTimeout()
    {
        if (OperatingSystem.IsWindows()) return;
        var tmp = Path.GetTempPath();
        Assert.Null(await ReplStatusLine.RunAsync(["sh", "-c", "echo hi; exit 3"], "{}", tmp, CancellationToken.None));
        Assert.Null(await ReplStatusLine.RunAsync(["definitely-not-a-real-program-xyz"], "{}", tmp, CancellationToken.None));
        Assert.Null(await ReplStatusLine.RunAsync([], "{}", tmp, CancellationToken.None));
        var started = DateTime.UtcNow;
        Assert.Null(await ReplStatusLine.RunAsync(["sh", "-c", "sleep 10; echo late"], "{}", tmp, CancellationToken.None));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(6));
    }
}
