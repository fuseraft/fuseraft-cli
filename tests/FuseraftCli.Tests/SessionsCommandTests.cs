using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli.Commands;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Session;
using fuseraft.Core;
using fuseraft.Infrastructure.Memory;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")] // swaps the process-wide WireProtocol.Writer
public sealed class SessionsCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft-sessions-{Guid.NewGuid():N}");
    private readonly JsonSessionStore _store;
    private readonly TextWriter _originalWriter = WireProtocol.Writer;
    private readonly StringWriter _out = new();

    public SessionsCommandTests()
    {
        _store = new JsonSessionStore(NullLogger<JsonSessionStore>.Instance, _dir);
        WireProtocol.Writer = _out;
    }

    public void Dispose()
    {
        WireProtocol.Writer = _originalWriter;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ExecuteAsync never reads its CommandContext.
    private Task<int> RunAsync(SessionsSettings settings) =>
        new SessionsCommand(_store).ExecuteAsync(null!, settings, CancellationToken.None);

    [Fact]
    public async Task Show_Json_ReturnsSessionWithMessages()
    {
        await _store.SaveAsync(new SessionCheckpoint
        {
            SessionId = "abcd1234", Task = "Build it", ConfigPath = "/c.yaml",
            Messages = [new AgentMessage { AgentName = "Dev", Content = "done", ToolCalls = [new ToolCallRecord("write_file", "path=a", true)] }],
        });

        Assert.Equal(0, await RunAsync(new SessionsSettings { Show = "abcd1234", Json = true }));

        using var doc = JsonDocument.Parse(_out.ToString());
        var item = doc.RootElement.GetProperty("item");
        Assert.Equal("abcd1234", item.GetProperty("sessionId").GetString());
        var msg = Assert.Single(item.GetProperty("messages").EnumerateArray());
        Assert.Equal("Dev", msg.GetProperty("agentName").GetString());
        Assert.Equal("write_file", msg.GetProperty("toolCalls")[0].GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("deadbeef")] // well-formed, absent
    [InlineData("nope")]     // malformed — the store throws on these
    public async Task Show_Json_UnknownId_IsErrorEnvelope(string id)
    {
        Assert.Equal(1, await RunAsync(new SessionsSettings { Show = id, Json = true }));

        using var doc = JsonDocument.Parse(_out.ToString());
        Assert.Contains("not found", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Delete_MalformedId_IsNotFoundNotACrash()
    {
        Assert.Equal(1, await RunAsync(new SessionsSettings { Delete = "nope" }));
    }

    [Fact]
    public async Task Json_WithDelete_IsRejected()
    {
        Assert.Equal(1, await RunAsync(new SessionsSettings { Delete = "abcd1234", Json = true }));
        Assert.Contains("applies only to listing", _out.ToString());
    }

    // A REPL chat saved under a throwaway FUSERAFT_HOME, for --export to read; the home is put back afterwards.
    private async Task<T> WithReplChatAsync<T>(Func<Task<T>> run)
    {
        var original = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_dir, "home"));
        try
        {
            await ReplSessionSnapshot.SaveAsync(ReplSessionSnapshot.Capture(
                "c0ffee01", "test-model", "/work", turnIndex: 1,
                [new ChatMessage(ChatRole.System, "PROMPT"), new ChatMessage(ChatRole.User, "hi"),
                 new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "shell_run", new Dictionary<string, object?> { ["command"] = "ls" })]),
                 new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "a.txt")]),
                 new ChatMessage(ChatRole.Assistant, "One file.")], DateTime.UtcNow));
            return await run();
        }
        finally
        {
            Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, original);
        }
    }

    [Fact]
    public async Task Export_writes_the_chat_as_Markdown_with_its_tool_calls()
    {
        var file = Path.Combine(_dir, "out", "chat.md");

        var exit = await WithReplChatAsync(() => RunAsync(new SessionsSettings { Export = "c0ffee01", Output = file }));

        Assert.Equal(0, exit);
        var md = File.ReadAllText(file);
        Assert.Contains("- **Session:** c0ffee01", md);
        Assert.Contains("**↳ shell_run** · ✓", md);
        Assert.Contains("command: ls", md);
        Assert.Contains("One file.", md);
        Assert.DoesNotContain("PROMPT", md);
    }

    [Theory]
    [InlineData("deadbeef")]
    [InlineData("../../escape")]
    [InlineData("")]
    public async Task Export_of_a_chat_that_is_not_there_fails_and_writes_nothing(string id)
    {
        var file = Path.Combine(_dir, "none.md");

        var exit = await WithReplChatAsync(() => RunAsync(new SessionsSettings { Export = id, Output = file }));

        Assert.Equal(1, exit);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Output_without_export_and_export_with_listing_options_are_refused()
    {
        Assert.Equal(1, await RunAsync(new SessionsSettings { Output = "x.md" }));
        Assert.Equal(1, await RunAsync(new SessionsSettings { Export = "c0ffee01", Json = true }));
        Assert.Equal(1, await RunAsync(new SessionsSettings { Export = "c0ffee01", Delete = "all" }));
    }

    [Fact]
    public async Task Export_will_not_read_a_chat_from_outside_the_sessions_directory()
    {
        var file = Path.Combine(_dir, "escaped.md");

        var exit = await WithReplChatAsync(async () =>
        {
            // A real chat file one level up, and the directory an ID starting "/.." would pass through to reach it.
            var sessions = FuseraftPaths.GlobalReplSessions;
            File.Copy(Path.Combine(sessions, "repl-c0ffee01.json"), Path.Combine(sessions, "..", "outside.json"));
            Directory.CreateDirectory(Path.Combine(sessions, "repl-"));
            return await RunAsync(new SessionsSettings { Export = "/../../outside", Output = file });
        });

        Assert.Equal(1, exit);
        Assert.False(File.Exists(file));
    }

    // Cleanup deleting a live run's folder would pull its change log and checkpoint out from under it. A session whose
    // lease some process holds is skipped by --cleanup, --prune and --delete all, and --delete <id> refuses it.
    [Fact]
    public async Task Cleanup_SkipsASessionThatIsRunning()
    {
        var home = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
        var root = Path.Combine(_dir, "home");
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, root);
        try
        {
            var project = Path.Combine(_dir, "project");
            var slug = FuseraftPaths.ProjectSlug(project);
            foreach (var id in new[] { "aaaa0001", "bbbb0002" })
                await _store.SaveAsync(new SessionCheckpoint { SessionId = id, Task = "t", ConfigPath = "/gone.yaml", WorkingDirectory = project, IsComplete = true });
            await Task.Delay(20);

            using (fuseraft.Infrastructure.Storage.SessionLease.Acquire("aaaa0001", slug, "fuseraft run"))
            {
                Assert.Equal(0, await RunAsync(new SessionsSettings { Cleanup = true, OlderThan = "0h" }));
                Assert.Equal(["aaaa0001"], (await _store.ListIndexAsync()).Select(e => e.SessionId));

                await _store.SaveAsync(new SessionCheckpoint { SessionId = "bbbb0002", Task = "t", ConfigPath = "/gone.yaml", WorkingDirectory = project, IsComplete = true });
                Assert.Equal(0, await RunAsync(new SessionsSettings { Prune = true }));
                Assert.Equal(0, await RunAsync(new SessionsSettings { Delete = "all" }));
                Assert.Equal(["aaaa0001"], (await _store.ListIndexAsync()).Select(e => e.SessionId));

                Assert.Equal(1, await RunAsync(new SessionsSettings { Delete = "aaaa0001" }));
                Assert.NotNull(await _store.LoadAsync("aaaa0001"));
            }

            Assert.Equal(0, await RunAsync(new SessionsSettings { Cleanup = true, OlderThan = "0h" }));
            Assert.Empty(await _store.ListIndexAsync());
        }
        finally { Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, home); }
    }

    // A resume starting the moment a cleanup has checked the session isn't running: checking and then deleting let it
    // take the session and run on while its checkpoint and records were deleted. Deleting holds the session.
    [Fact]
    public async Task Delete_HoldsTheSession_SoAResumeCantStartWhileItsDeleted()
    {
        var home = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
        var root = Path.Combine(_dir, "home");
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, root);
        try
        {
            var project = Path.Combine(_dir, "project");
            var slug = FuseraftPaths.ProjectSlug(project);
            var folder = Path.Combine(FuseraftPaths.GlobalProjectSessions(slug), "cccc0003");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "changes.json"), "{}");
            var racing = new ResumesWhileDeleting(_store, slug);
            foreach (var settings in new[]
            {
                new SessionsSettings { Delete = "cccc0003" },
                new SessionsSettings { Delete = "all" },
                new SessionsSettings { Prune = true },
                new SessionsSettings { Cleanup = true, OlderThan = "0h" },
            })
            {
                await _store.SaveAsync(new SessionCheckpoint { SessionId = "cccc0003", Task = "t", ConfigPath = "/gone.yaml", WorkingDirectory = project, IsComplete = true });
                await Task.Delay(20);
                Assert.Equal(0, await new SessionsCommand(racing).ExecuteAsync(null!, settings, CancellationToken.None));
                Assert.Null(await _store.LoadAsync("cccc0003"));
            }
            Assert.Equal(4, racing.Deletes);
            Assert.Equal(0, racing.ResumesStarted);
            Assert.False(Directory.Exists(folder), "cleanup left the session's folder behind");
        }
        finally { Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, home); }
    }

    // A resume tries to take the session as each delete begins.
    private sealed class ResumesWhileDeleting(JsonSessionStore inner, string slug) : fuseraft.Core.Interfaces.ISessionStore
    {
        public int Deletes, ResumesStarted;

        public Task DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            Deletes++;
            using (var resume = fuseraft.Infrastructure.Storage.SessionLease.TryAcquire(sessionId, slug, "fuseraft run", out _))
                if (resume is not null) ResumesStarted++;
            return inner.DeleteAsync(sessionId, cancellationToken);
        }

        public Task SaveAsync(SessionCheckpoint checkpoint, CancellationToken cancellationToken = default) => inner.SaveAsync(checkpoint, cancellationToken);
        public Task<SessionCheckpoint?> LoadAsync(string sessionId, CancellationToken cancellationToken = default) => inner.LoadAsync(sessionId, cancellationToken);
        public Task<IReadOnlyList<SessionCheckpoint>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public Task<IReadOnlyList<SessionIndexEntry>> ListIndexAsync(CancellationToken cancellationToken = default) => inner.ListIndexAsync(cancellationToken);
    }
}
