using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Config;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure.Memory;
using fuseraft.Orchestration.Context;

namespace FuseraftCli.Tests;

public sealed class CompactionCoordinatorTests
{
    private static readonly BudgetEvalResult OverCutover = new(
        InputTokens: 110_000, CumulativeInputTokens: 110_000,
        SingleTurnTrigger: false, SingleTurnThreshold: 200_000,
        CutoverTrigger: true, CutoverThreshold: 100_000);

    // A first turn over the cutover left one message: the compaction skipped, but the run still restarted
    // from the checkpoint, before the turn's handoff had been checked.
    [Fact]
    public async Task EvaluateCompactionTrigger_OneMessage_DoesNotCompact()
    {
        var checkpoint = Checkpoint(1);

        Assert.False(await Coordinator().EvaluateCompactionTriggerAsync(checkpoint, checkpoint.Messages[^1], OverCutover, statusActive: false));
    }

    [Fact]
    public async Task EvaluateCompactionTrigger_TwoMessages_OverCutover_Compacts()
    {
        var checkpoint = Checkpoint(2);

        Assert.True(await Coordinator().EvaluateCompactionTriggerAsync(checkpoint, checkpoint.Messages[^1], OverCutover, statusActive: false));
    }

    private static CompactionCoordinator Coordinator() => new(
        new IdleOrchestrator(),
        new ConversationCompactor(new UnusedChatClient(), new CompactionConfig { Mode = "llm", KeepRecentTurns = 1 },
            NullLogger<ConversationCompactor>.Instance),
        new InMemorySessionStore(), eventEmitter: null, sessionMetrics: null, contextWindowRecorder: null,
        adaptiveTrimTracker: null, resumeHint: id => id);

    private static SessionCheckpoint Checkpoint(int messages)
    {
        var checkpoint = new SessionCheckpoint { SessionId = "s1", Task = "t", ConfigPath = "team.yaml" };
        for (var i = 0; i < messages; i++)
            checkpoint.Messages.Add(new AgentMessage { AgentName = "Recon", Content = $"turn {i}", TurnIndex = i });
        return checkpoint;
    }

    private sealed class IdleOrchestrator : IOrchestrator
    {
        public bool ReachedEnd => false;

        public event Action<string>?                  AgentStarting      { add { } remove { } }
        public event Action<string, string, string?>? ToolCalling        { add { } remove { } }
        public event Action<string, int, int>?        TokenBudgetWarning { add { } remove { } }

        public Task<OrchestrationResult> RunAsync(string task, IReadOnlyList<AgentMessage>? priorHistory = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new OrchestrationResult { SessionId = "s1", Succeeded = true });

        public async IAsyncEnumerable<AgentMessage> StreamAsync(string task, IReadOnlyList<AgentMessage>? priorHistory = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public void SetSessionId(string sessionId) { }
    }

    private sealed class UnusedChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("not called");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("not called");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
