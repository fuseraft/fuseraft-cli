using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

/// <summary>goal.maxIterations, goal.maxTokenBudget and goal.judgeModel.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class ReplGoalSettingsTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _tempHome = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");
    private readonly List<string> _eventsPaths = [];
    private readonly List<ReplSessionContext> _contexts = [];

    public ReplGoalSettingsTests() => Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _tempHome);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        foreach (var ctx in _contexts) { ctx.Emitter.Dispose(); ctx.Factory.Dispose(); }
        foreach (var path in _eventsPaths) if (File.Exists(path)) File.Delete(path);
        if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true);
    }

    private static string Verdict(bool complete = false, string missing = "tests", double score = 0.4) =>
        System.Text.Json.JsonSerializer.Serialize(new { score, complete, blocked = false, missing });

    private sealed class ScriptedClient(
        IEnumerable<string> agentReplies, IEnumerable<string> verdicts, Action<int>? onAgentTurn = null) : IChatClient
    {
        private readonly Queue<string> _agent = new(agentReplies);
        private readonly Queue<string> _judge = new(verdicts);

        public int AgentTurns { get; private set; }
        public List<string> JudgePrompts { get; } = [];

        public ChatClientMetadata Metadata => new("test", null!, "stub");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            JudgePrompts.Add(messages.Last().Text);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _judge.Dequeue())));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            AgentTurns++;
            onAgentTurn?.Invoke(AgentTurns);
            await Task.Yield();
            yield return new ChatResponseUpdate
            {
                Role     = ChatRole.Assistant,
                Contents = [new TextContent(_agent.Dequeue()), new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 })],
            };
        }

        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }

    private ReplSessionContext NewContext(IChatClient client)
    {
        var eventsPath = Path.Combine(Path.GetTempPath(), $"fuseraft-test-events-{Guid.NewGuid():N}.jsonl");
        _eventsPaths.Add(eventsPath);
        var ctx = new ReplSessionContext(
            cwd: "/tmp", sessionId: "goal-settings-session", startedAt: DateTime.UtcNow,
            modelId: "test-model", modelConfig: new() { ModelId = "test-model" },
            userCfg: null, client: client, factory: new ChatClientFactory(),
            keyStore: new UnavailableKeyStore(),
            emitter: new EventEmitter(eventsPath),
            eventsPath: eventsPath,
            memoryStore: MemoryStore.CreateForTest(Path.Combine(Path.GetTempPath(), $"fuseraft-test-mem-{Guid.NewGuid():N}")),
            toolsByCategory: [], systemPrompt: "test system prompt", pendingSave: false,
            adaptiveTrimTracker: new());
        ctx.JsonMode = true;
        _contexts.Add(ctx);
        return ctx;
    }

    [Fact]
    public async Task MaxIterations_IsTheDefaultBudget_WithoutMax()
    {
        var client = new ScriptedClient(["did a", "did b", "did c"], [Verdict(missing: "a"), Verdict(missing: "b"), Verdict(missing: "c")]);
        var ctx = NewContext(client);
        ctx.UserCfg = new UserConfig { Goal = new GoalConfig { MaxIterations = 2 } };

        await ReplCommands.HandleAsync(ctx, "/goal", "build it", CancellationToken.None);

        Assert.Equal(GoalEnd.Capped, ctx.LastGoal!.End);
        Assert.Equal(2, ctx.LastGoal.Audits);
    }

    [Fact]
    public async Task MaxFlag_BeatsTheSetting()
    {
        var client = new ScriptedClient(["did a"], [Verdict(missing: "a")]);
        var ctx = NewContext(client);
        ctx.UserCfg = new UserConfig { Goal = new GoalConfig { MaxIterations = 9 } };

        await ReplCommands.HandleAsync(ctx, "/goal", "--max 1 build it", CancellationToken.None);

        Assert.Equal(1, ctx.LastGoal!.MaxIterations);
    }

    [Fact]
    public async Task TokenBudget_StopsTheGoal_BeforeAnotherAudit()
    {
        // Each scripted turn reports 15 tokens: the first stays under 20, the second goes over.
        var client = new ScriptedClient(["did a", "did b", "did c"], [Verdict(missing: "a"), Verdict(missing: "b")]);
        var ctx = NewContext(client);
        ctx.UserCfg = new UserConfig { Goal = new GoalConfig { MaxTokenBudget = 20 } };

        await ReplCommands.HandleAsync(ctx, "/goal", "build it", CancellationToken.None);

        Assert.Equal(GoalEnd.BudgetReached, ctx.LastGoal!.End);
        Assert.Equal(2, client.AgentTurns);
        Assert.Single(client.JudgePrompts);
        Assert.Contains("token budget", ReplCommands.DescribeGoalEnd(ctx.LastGoal));
        Assert.Equal(GoalEnd.BudgetReached, GoalRecord.FromSaved(ctx.LastGoal.ToSaved())!.End);
    }

    [Fact]
    public void JudgeClient_IsTheChatsOwn_UnlessJudgeModelIsSet()
    {
        var ctx = NewContext(new ScriptedClient([], []));
        Assert.Same(ctx.Client, ReplCommands.JudgeClient(ctx));

        // A local connection the judge inherits, so no API key is needed wherever the test runs.
        ctx.ModelConfig = new() { ModelId = "test-model", Provider = "ollama", Endpoint = "http://127.0.0.1:11434" };
        ctx.UserCfg = new UserConfig { Goal = new GoalConfig { JudgeModel = "llama3.2" } };
        Assert.NotSame(ctx.Client, ReplCommands.JudgeClient(ctx));
    }
}
