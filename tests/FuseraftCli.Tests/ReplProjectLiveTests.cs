using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class ReplProjectLiveTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _tempHome = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");
    private readonly List<ReplSessionContext> _contexts = [];

    private string Project => Path.Combine(_tempHome, "project");

    public ReplProjectLiveTests()
    {
        Directory.CreateDirectory(Project);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _tempHome);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        foreach (var ctx in _contexts)
        {
            ctx.Emitter.Dispose();
            ctx.Factory.Dispose();
        }
        if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true);
    }

    private sealed class NoopChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty)));
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            AsyncEnumerable.Empty<ChatResponseUpdate>();
        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    private static AIFunction FakeTool(string name) => AIFunctionFactory.Create(() => "ok", name, $"Fake {name}.");

    private ReplSessionContext NewContext()
    {
        var eventsPath = Path.Combine(_tempHome, $"events-{Guid.NewGuid():N}.jsonl");
        var ctx = new ReplSessionContext(
            cwd: Project, sessionId: "project-live", startedAt: DateTime.UtcNow,
            modelId: "test-model", modelConfig: new() { ModelId = "test-model" },
            userCfg: null, client: new NoopChatClient(), factory: new ChatClientFactory(),
            keyStore: new UnavailableKeyStore(), emitter: new EventEmitter(eventsPath), eventsPath: eventsPath,
            memoryStore: MemoryStore.CreateForTest(Path.Combine(_tempHome, "mem")),
            toolsByCategory: new(StringComparer.OrdinalIgnoreCase)
            {
                ["FileSystem"] = [FakeTool("read_file"), FakeTool("write_file")],
                ["Shell"]      = [FakeTool("shell_run")],
                ["Git"]        = [FakeTool("git_status"), FakeTool("git_commit")],
            },
            systemPrompt: "test", pendingSave: false, adaptiveTrimTracker: new())
        { JsonMode = true };
        ctx.ChatOptions = ctx.BuildChatOptions();
        _contexts.Add(ctx);
        return ctx;
    }

    private static List<string> RequestTools(ReplSessionContext ctx) => [.. ctx.ChatOptions!.Tools!.Select(t => t.Name)];

    private async Task<IReadOnlySet<string>> SaveAndApply(ReplSessionContext ctx, ProjectSettings settings, bool explicitYolo, params string[] keys)
    {
        settings.Save(Project);
        return await ReplProjectLive.ApplyAsync(ctx, Project, explicitYolo, keys);
    }

    [Fact]
    public async Task SafeModeOn_TakesShellOutOfTheNextRequest()
    {
        var ctx = NewContext();

        var applied = await SaveAndApply(ctx, new ProjectSettings { SafeMode = true }, false, "repl.safeMode");

        Assert.Contains("repl.safeMode", applied);
        Assert.True(ctx.SafeMode);
        Assert.DoesNotContain("shell_run", RequestTools(ctx));
    }

    [Fact]
    public async Task SafeModeOn_GivesWayToAnExplicitYolo()
    {
        var ctx = NewContext();

        var applied = await SaveAndApply(ctx, new ProjectSettings { SafeMode = true }, true, "repl.safeMode");

        Assert.Empty(applied);
        Assert.False(ctx.SafeMode);
    }

    [Fact]
    public async Task SafeModeOff_LeavesTheChatInSafeMode()
    {
        var ctx = NewContext();
        await SaveAndApply(ctx, new ProjectSettings { SafeMode = true }, false, "repl.safeMode");

        var applied = await SaveAndApply(ctx, new ProjectSettings(), false, "repl.safeMode");

        Assert.Empty(applied);
        Assert.True(ctx.SafeMode);
    }

    [Fact]
    public async Task DisabledTools_NewEntriesGoOff_ACategoryAndASingleTool()
    {
        var ctx = NewContext();

        var applied = await SaveAndApply(ctx, new ProjectSettings { DisabledTools = ["Git", "write_file"] }, false, "repl.disabledTools");

        Assert.Contains("repl.disabledTools", applied);
        var tools = RequestTools(ctx);
        Assert.DoesNotContain("git_status", tools);
        Assert.DoesNotContain("write_file", tools);
        Assert.Contains("read_file", tools);
        Assert.Equal(["Git", "write_file"], ctx.ProjectDisabledTools);
    }

    [Fact]
    public async Task DisabledTools_ARemovedEntryStaysOff_UntilTheNextStart()
    {
        var ctx = NewContext();
        await SaveAndApply(ctx, new ProjectSettings { DisabledTools = ["Git"] }, false, "repl.disabledTools");

        var applied = await SaveAndApply(ctx, new ProjectSettings(), false, "repl.disabledTools");

        Assert.Empty(applied);
        Assert.DoesNotContain("git_status", RequestTools(ctx));
    }

    [Fact]
    public async Task MaxTurnInputTokens_LowersTheChatsLimitAtOnce()
    {
        var ctx = NewContext();

        var applied = await SaveAndApply(ctx, new ProjectSettings { MaxTurnInputTokens = 50_000 }, false, "repl.maxTurnInputTokens");

        Assert.Contains("repl.maxTurnInputTokens", applied);
        Assert.Equal(50_000, ctx.Limits.MaxTurnInputTokens);
    }

    [Fact]
    public async Task MemoryModel_WaitsForTheFileToBeApproved()
    {
        var ctx = NewContext();
        var settings = new ProjectSettings { MemoryModel = "claude-haiku-4-5" };

        Assert.Empty(await SaveAndApply(ctx, settings, false, "memory.model"));
        Assert.Null(ctx.ProjectMemoryModel);

        ProjectApprovals.Approve(Project, settings);
        Assert.Contains("memory.model", await ReplProjectLive.ApplyAsync(ctx, Project, false, ["memory.model"]));
        Assert.Equal("claude-haiku-4-5", ctx.ProjectMemoryModel);
    }

    [Fact]
    public async Task KeysThatWaitForTheNextStart_AreNotApplied()
    {
        var ctx = NewContext();

        var applied = await SaveAndApply(ctx, new ProjectSettings { Sandbox = "container", FileSystemDeny = ["secrets/**"] },
            false, "repl.sandbox", "security.fileSystemDeny");

        Assert.Empty(applied);
    }
}
