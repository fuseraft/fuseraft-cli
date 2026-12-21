using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;
using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

/// <summary>/mcp enable and /mcp disable, and the reconnect the settings tool uses.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class ReplCommandsMcpSwitchTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _tempHome = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");
    private readonly List<ReplSessionContext> _contexts = [];

    public ReplCommandsMcpSwitchTests() =>
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _tempHome);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ManagedMcpServers.EnvVar, null);
        foreach (var ctx in _contexts)
        {
            ctx.Emitter.Dispose();
            ctx.Factory.Dispose();
        }
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true);
    }

    private sealed class NoopChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty)));
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => AsyncEnumerable.Empty<ChatResponseUpdate>();
        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    private ReplSessionContext NewContext(Dictionary<string, List<AIFunction>> toolsByCategory)
    {
        Directory.CreateDirectory(_tempHome);
        var eventsPath = Path.Combine(_tempHome, $"events-{Guid.NewGuid():N}.jsonl");
        var ctx = new ReplSessionContext(
            cwd: _tempHome, sessionId: "mcp-remove-session", startedAt: DateTime.UtcNow,
            modelId: "test-model", modelConfig: new() { ModelId = "test-model" },
            userCfg: null, client: new NoopChatClient(), factory: new ChatClientFactory(),
            keyStore: new UnavailableKeyStore(),
            emitter: new EventEmitter(eventsPath),
            eventsPath: eventsPath,
            memoryStore: MemoryStore.CreateForTest(Path.Combine(_tempHome, "mem")),
            toolsByCategory: toolsByCategory, systemPrompt: "test system prompt", pendingSave: false,
            adaptiveTrimTracker: new());
        ctx.JsonMode = true;
        _contexts.Add(ctx);
        return ctx;
    }

    private static McpServerConfig Saved(string name) =>
        new() { Name = name, Transport = "http", Url = "http://127.0.0.1:1/mcp" };

    private static AIFunction Tool(string name) => AIFunctionFactory.Create(() => "ok", name);

    [Fact]
    public async Task Disable_SavesItOff_AndDropsItsTools()
    {
        ReplMcpServerStore.Save([Saved("Sql"), Saved("Jira")]);
        var ctx = NewContext(new(StringComparer.OrdinalIgnoreCase) { ["mcp:Sql"] = [Tool("query_database")] });

        await ReplCommands.HandleAsync(ctx, "/mcp", "disable sql", CancellationToken.None);

        Assert.False(ReplMcpServerStore.Load().Single(s => s.Name == "Sql").IsEnabled);
        Assert.True(ReplMcpServerStore.Load().Single(s => s.Name == "Jira").IsEnabled);
        Assert.False(ctx.ToolsByCategory.ContainsKey("mcp:Sql"));
    }

    [Fact]
    public async Task Enable_SavesItOn_AndTriesToConnect()
    {
        ReplMcpServerStore.Save([Saved("Sql") with { Enabled = false }]);
        var ctx = NewContext(new(StringComparer.OrdinalIgnoreCase));

        await ReplCommands.HandleAsync(ctx, "/mcp", "enable Sql", CancellationToken.None);

        var saved = Assert.Single(ReplMcpServerStore.Load());
        Assert.Null(saved.Enabled);
        Assert.False(ctx.ToolsByCategory.ContainsKey("mcp:Sql"));      // port 1 refuses, so nothing connected
        Assert.NotNull(ctx.McpManager);
    }

    [Fact]
    public async Task Switch_AServerThatIsntSaved_ChangesNothing()
    {
        ReplMcpServerStore.Save([Saved("Sql")]);
        var ctx = NewContext(new(StringComparer.OrdinalIgnoreCase));

        await ReplCommands.HandleAsync(ctx, "/mcp", "disable Jira", CancellationToken.None);

        Assert.True(Assert.Single(ReplMcpServerStore.Load()).IsEnabled);
    }

    [Fact]
    public async Task ApplySettings_SaysWhatHappened()
    {
        ReplMcpServerStore.Save([Saved("Sql") with { Enabled = false }]);
        var ctx = NewContext(new(StringComparer.OrdinalIgnoreCase) { ["mcp:Sql"] = [Tool("query_database")] });

        Assert.Contains("Turned 'Sql' off", await ReplCommands.ApplyMcpSettingsAsync(ctx, "sql", CancellationToken.None));
        Assert.Empty(ctx.ToolsByCategory);

        ReplMcpServerStore.Save([Saved("Sql")]);
        Assert.Contains("Couldn't connect 'Sql'", await ReplCommands.ApplyMcpSettingsAsync(ctx, "Sql", CancellationToken.None));
        Assert.Contains("No saved MCP server", await ReplCommands.ApplyMcpSettingsAsync(ctx, "nope", CancellationToken.None));
    }
}
