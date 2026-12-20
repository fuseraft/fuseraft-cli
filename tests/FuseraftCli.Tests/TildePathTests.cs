using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli.Commands;
using fuseraft.Cli.Commands.Context;
using fuseraft.Cli.Commands.Eval;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Events;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;
using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

/// <summary>A path given as <c>~/…</c> is written in the home folder, never in a folder named <c>~</c> in the project.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class TildePathTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Directory.CreateTempSubdirectory("fuseraft-tilde-").FullName;

    public TildePathTests() => Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        Directory.Delete(_home, recursive: true);
    }

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [Fact]
    public void ExpandTilde_ChangesOnlyALeadingTilde()
    {
        Assert.Equal(Path.Combine(Home, "x", "y.md"), FuseraftPaths.ExpandTilde("~/x/y.md"));
        Assert.Equal("out/y.md", FuseraftPaths.ExpandTilde("out/y.md"));
        Assert.Equal("~backup", FuseraftPaths.ExpandTilde("~backup"));
        Assert.Null(FuseraftPaths.ExpandTilde(null));
    }

    [Fact]
    public void ATypedOutputPath_IsExpanded()
    {
        const string typed = "~/x/out.md";
        string?[] paths =
        [
            new SchemaSettings { Output = typed }.Output, new SessionsSettings { Output = typed }.Output,
            new EvalSettings { OutputPath = typed }.OutputPath, new EvalInitSettings { OutputPath = typed }.OutputPath,
            new RunSettings { OutputPath = typed }.OutputPath, new InitSettings { OutputPath = typed }.OutputPath,
        ];

        Assert.All(paths, p => Assert.Equal(Path.Combine(Home, "x", "out.md"), p));
        Assert.StartsWith(Path.Combine(Home, "x"), ContextHelpers.ResolveContextDir("~/x"));
    }

    [Fact]
    public async Task TheLogWriters_ExpandAPathNobodyElseDid()
    {
        await new EventEmitter("~/.fuseraft/logs/events.jsonl").EmitAsync("test");
        await new JsonFileStore<Dictionary<string, string>>("~/.fuseraft/logs/store.json", JsonSerializerOptions.Default, null, "test").SaveAsync([]);

        Assert.True(File.Exists(Path.Combine(_home, "logs", "events.jsonl")));
        Assert.True(File.Exists(Path.Combine(_home, "logs", "store.json")));
    }

    [Fact]
    public async Task Save_WritesTheTranscriptInTheHomeFolder()
    {
        using var emitter = new EventEmitter(Path.Combine(_home, "events.jsonl"));
        using var factory = new ChatClientFactory();
        using var client  = new NoopChatClient();
        var ctx = new ReplSessionContext(
            cwd: _home, sessionId: "tilde", startedAt: DateTime.UtcNow, modelId: "m", modelConfig: new() { ModelId = "m" },
            userCfg: null, client: client, factory: factory, keyStore: new UnavailableKeyStore(), emitter: emitter,
            eventsPath: Path.Combine(_home, "events.jsonl"), memoryStore: MemoryStore.CreateForTest(Path.Combine(_home, "memory")),
            toolsByCategory: [], systemPrompt: "p", pendingSave: false, adaptiveTrimTracker: new());

        await ReplCommands.HandleAsync(ctx, "/save", "~/.fuseraft/saved/chat.md", CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_home, "saved", "chat.md")));
    }

    [Fact]
    public async Task ACheckpointPathInATeamFile_IsInTheHomeFolder()
    {
        var team = Path.Combine(_home, "team.yaml");
        File.WriteAllText(team,
            "team: t\nagents:\n  A:\n    instructions: help\n    model: gpt-4o\nflow:\n  start: A\n  steps:\n    A:\n      - to: end\n" +
            "advanced:\n  checkpoint:\n    path: ~/.fuseraft/checkpoints\n");

        await RunCommand.BuildActiveStore(team, NullLoggerFactory.Instance, new InMemorySessionStore())
            .SaveAsync(new SessionCheckpoint { SessionId = "0123abcd", Task = "t", ConfigPath = team });

        Assert.True(File.Exists(Path.Combine(_home, "checkpoints", "0123abcd.json")));
    }

    private sealed class NoopChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }
}
