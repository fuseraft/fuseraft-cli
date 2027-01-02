using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Config;
using fuseraft.Orchestration.Context;

namespace FuseraftCli.Tests;

/// <summary>The change log a compaction summary is given as ground truth: the compacted session's own entries, bounded.</summary>
public sealed class ConversationCompactorChangeLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft_cccl_{Guid.NewGuid():N}");

    public ConversationCompactorChangeLogTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class RecordingClient : IChatClient
    {
        public string Prompt { get; private set; } = "";

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Prompt = string.Join("\n", messages.Select(m => m.Text));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary text")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    private static List<AgentMessage> Messages(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new AgentMessage
        {
            AgentName = "Developer",
            Content   = $"turn {i}",
            Role      = i % 2 == 0 ? "user" : "assistant",
            TurnIndex = i,
        })];

    private void WriteLog(string path, IEnumerable<ChangeEntry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new ChangeLog { Entries = [.. entries] }));
    }

    private static async Task<string> SummaryPromptAsync(string changeLogPath, string session)
    {
        var client = new RecordingClient();
        var compactor = new ConversationCompactor(client, new CompactionConfig { Mode = "llm", KeepRecentTurns = 1 },
            NullLogger<ConversationCompactor>.Instance, changeLogPath: changeLogPath);
        compactor.SetSessionId(session);
        await compactor.CompactAsync("task", Messages(5));
        return client.Prompt;
    }

    // Another run's entries in a shared log were presented to the summariser as this session's authoritative history.
    [Fact]
    public async Task OnlyTheCompactedSessionsEntries_AreGiven()
    {
        var log = Path.Combine(_dir, "changes.json");
        WriteLog(log, [
            new ChangeEntry { SessionId = "mine", Agent = "Developer", FilesWritten = ["/repo/mine.cs"] },
            new ChangeEntry { SessionId = "theirs", Agent = "Developer", FilesWritten = ["/repo/theirs.cs"] },
        ]);

        var prompt = await SummaryPromptAsync(log, "mine");

        Assert.Contains("/repo/mine.cs", prompt);
        Assert.DoesNotContain("/repo/theirs.cs", prompt);
    }

    [Fact]
    public async Task ThePathNamingTheSession_IsReadForTheCompactedSession()
    {
        WriteLog(Path.Combine(_dir, "mine", "changes.json"), [new ChangeEntry { SessionId = "mine", Agent = "Developer", FilesWritten = ["/repo/mine.cs"] }]);

        var prompt = await SummaryPromptAsync(Path.Combine(_dir, "{session_id}", "changes.json"), "mine");

        Assert.Contains("/repo/mine.cs", prompt);
    }

    // An unbounded log could overflow the summary call itself; the newest entries are the ones kept.
    [Fact]
    public async Task ALongLog_KeepsTheNewestEntries_AndSaysHowManyWereLeftOut()
    {
        var log = Path.Combine(_dir, "changes.json");
        WriteLog(log, Enumerable.Range(0, 2_000).Select(i =>
            new ChangeEntry { SessionId = "mine", Agent = "Developer", TurnIndex = i, FilesWritten = [$"/repo/file{i:D4}.cs"] }));

        var prompt = await SummaryPromptAsync(log, "mine");

        Assert.Contains("/repo/file1999.cs", prompt);
        Assert.DoesNotContain("/repo/file0000.cs", prompt);
        Assert.Contains("earlier entries left out", prompt);
    }
}
