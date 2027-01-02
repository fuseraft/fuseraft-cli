using fuseraft.Cli.Commands;
using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Memory;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace FuseraftCli.Tests;

/// <summary>A resume acts on what the session is once it holds the lease, not on what it read before.</summary>
[Collection("ProcessWide")]
public sealed class RunCommandResumeRaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fuseraft-race-{Guid.NewGuid():N}");
    private readonly string _dir;
    private readonly string _cwd = Directory.GetCurrentDirectory();
    private readonly string? _home = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);

    public RunCommandResumeRaceTests()
    {
        _dir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_root, "home"));
        Directory.SetCurrentDirectory(_dir);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_cwd);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task AResumeWhoseSessionFinishedBeforeItsLease_DoesNotRunTheStaleCopy()
    {
        var calls = 0;
        await using var model = new ScriptedLlmServer(_ =>
        {
            Interlocked.Increment(ref calls);
            return ScriptedLlmServer.Turn.Call("handoff", new { route_keyword = "done" });
        });
        var team = Path.Combine(_dir, "team.yaml");
        File.WriteAllText(team, $$"""
            team: Race
            models:
              scripted: { modelId: scripted, provider: openai, endpoint: "{{model.Endpoint}}", apiKey: test-key }
            agents:
              Planner:
                model: scripted
                instructions: Plan.
            flow:
              start: Planner
              steps:
                Planner:
                  - to: end
                    name: done
            security:
              fileSystemSandboxPath: {{_dir}}
            """);
        var inner = new JsonSessionStore(NullLogger<JsonSessionStore>.Instance);
        var stale = new SessionCheckpoint { SessionId = "ace00001", Task = "Add a flag.", ConfigPath = team, WorkingDirectory = _dir };
        await inner.SaveAsync(stale);

        // The owner holds the session; the moment the resume has read it, the owner saves its last turn, finishes and
        // lets go, all before the resume takes the lease.
        var owner = SessionLease.Acquire("ace00001", FuseraftPaths.ProjectSlug(_dir), "fuseraft run");
        var store = new FinishesOnFirstRead(inner, async () =>
        {
            await inner.SaveAsync(new SessionCheckpoint
            {
                SessionId = "ace00001", Task = "Add a flag.", ConfigPath = team, WorkingDirectory = _dir, IsComplete = true,
                Messages = [new AgentMessage { AgentName = "Planner", Content = "finished by the owner", TurnIndex = 0 }],
            });
            owner.Dispose();
        });

        var loggers = NullLoggerFactory.Instance;
        var exit = await new RunCommand(loggers, new PluginRegistry(loggers).RegisterDefaults(), store).ExecuteAsync(null!,
            new RunSettings { Resume = "ace00001", ConfigPath = team, NoBanner = true, Json = true }, CancellationToken.None);

        var saved = await inner.LoadAsync("ace00001");
        Assert.True(saved!.IsComplete, "the resume overwrote the finished session with the copy it read before its lease");
        Assert.Equal("finished by the owner", Assert.Single(saved.Messages).Content);
        Assert.Equal(0, calls);
        Assert.NotEqual(0, exit);
    }

    // Hands back what the store held, then runs the owner's finish before the caller gets it.
    private sealed class FinishesOnFirstRead(ISessionStore inner, Func<Task> finish) : ISessionStore
    {
        private int _reads;

        public async Task<SessionCheckpoint?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            var read = await inner.LoadAsync(sessionId, cancellationToken);
            if (Interlocked.Increment(ref _reads) == 1) await finish();
            return read;
        }

        public Task SaveAsync(SessionCheckpoint checkpoint, CancellationToken cancellationToken = default) => inner.SaveAsync(checkpoint, cancellationToken);
        public Task DeleteAsync(string sessionId, CancellationToken cancellationToken = default) => inner.DeleteAsync(sessionId, cancellationToken);
        public Task<IReadOnlyList<SessionCheckpoint>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public Task<IReadOnlyList<SessionIndexEntry>> ListIndexAsync(CancellationToken cancellationToken = default) => inner.ListIndexAsync(cancellationToken);
    }
}
