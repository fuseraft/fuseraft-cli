using System.Text.Json;
using Microsoft.Extensions.AI;
using fuseraft.Core.Models;
using fuseraft.Orchestration.Hooks;

namespace FuseraftCli.Tests;

public sealed class ValidationDiagnosticHookTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft_vdh_{Guid.NewGuid():N}");
    private readonly List<ChatMessage> _injected = [];

    public ValidationDiagnosticHookTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static OrchestrationEvent Fail(int consecutive) =>
        new(EventTypes.ValidationFail, DateTimeOffset.UtcNow, null, "Developer", 3, new { consecutive });

    private string WriteLog(string path, params (string Session, string File)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new ChangeLog
        {
            ActiveSessionId = entries[^1].Session,
            Entries = [.. entries.Select((e, i) => new ChangeEntry { SessionId = e.Session, Agent = "Developer", TurnIndex = i, FilesWritten = [e.File] })],
        }));
        return path;
    }

    [Fact]
    public async Task ReportsTheLatestEntry_OfItsOwnSession_NotAnotherRunsLatest()
    {
        var log = WriteLog(Path.Combine(_dir, "changes.json"), ("mine", "/repo/mine.cs"), ("theirs", "/repo/theirs.cs"));
        var hook = new ValidationDiagnosticHook(log, _injected.Add, session: () => "mine");

        await hook.OnEventAsync(Fail(2));

        var text = Assert.Single(_injected).Text;
        Assert.Contains("/repo/mine.cs", text);
        Assert.DoesNotContain("/repo/theirs.cs", text);
    }

    [Fact]
    public async Task ReadsItsOwnSessionsFile_WhenThePathNamesTheSession()
    {
        WriteLog(Path.Combine(_dir, "mine", "changes.json"), ("mine", "/repo/mine.cs"));
        WriteLog(Path.Combine(_dir, "theirs", "changes.json"), ("theirs", "/repo/theirs.cs"));
        var hook = new ValidationDiagnosticHook(Path.Combine(_dir, "{session_id}", "changes.json"), _injected.Add, session: () => "mine");

        await hook.OnEventAsync(Fail(2));

        Assert.Contains("/repo/mine.cs", Assert.Single(_injected).Text);
    }

    [Fact]
    public async Task InjectsNothing_WhenItsSessionRecordedNothing()
    {
        var log = WriteLog(Path.Combine(_dir, "changes.json"), ("theirs", "/repo/theirs.cs"));
        var hook = new ValidationDiagnosticHook(log, _injected.Add, session: () => "mine");

        await hook.OnEventAsync(Fail(2));

        Assert.Empty(_injected);
    }

    [Fact]
    public async Task WaitsForTheSecondConsecutiveFailure()
    {
        var log = WriteLog(Path.Combine(_dir, "changes.json"), ("mine", "/repo/mine.cs"));
        var hook = new ValidationDiagnosticHook(log, _injected.Add, session: () => "mine");

        await hook.OnEventAsync(Fail(1));

        Assert.Empty(_injected);
    }
}
