using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Agents;
using fuseraft.Infrastructure;

namespace fuseraft.Orchestration.Context;

/// <summary>
/// Single entry point for all agent context construction.
///
/// <para>Pipeline stages:</para>
/// <list type="number">
///   <item>Intent analysis — keywords and symbols extracted from the task, to rank memory.</item>
///   <item>System prompt — agent instructions + relevance-ranked memory block.</item>
///   <item>History — the agent's view of the conversation, by its isolation.</item>
///   <item>Prompt construction — assemble the final message list.</item>
/// </list>
///
/// <para>Invariant: <c>ContextWindowFilter.Apply()</c> is never called by orchestrators directly.
/// All history filtering happens inside this class.</para>
/// </summary>
public sealed class ContextAssemblyPipeline : IContextAssemblyPipeline
{
    private readonly MemoryManager?            _memoryManager;
    private readonly ContextAssembler?         _contextAssembler;
    private readonly EventEmitter?             _emitter;
    private readonly ILogger?                  _logger;

    // Per-instance state, set by SetSessionId().
    private string _sessionId = string.Empty;

    public ContextAssemblyPipeline(
        MemoryManager?            memoryManager     = null,
        ContextAssembler?         contextAssembler  = null,
        EventEmitter?             eventEmitter      = null,
        ILogger<ContextAssemblyPipeline>? logger    = null)
    {
        _memoryManager    = memoryManager;
        _contextAssembler = contextAssembler;
        _emitter          = eventEmitter;
        _logger           = logger;
    }

    public void SetSessionId(string sessionId)
    {
        _sessionId = sessionId;
        _contextAssembler?.SetSessionId(sessionId);
    }

    public async Task<AssembledContext> AssembleAsync(
        AgentExecutionRequest request,
        CancellationToken     ct = default)
    {
        var sw         = Stopwatch.StartNew();
        var agentName  = request.AgentName;
        var task       = request.Task;
        var history    = request.SharedHistory;
        var agentCfg   = request.AgentConfig;

        // ── Stage 1: Intent Analysis ─────────────────────────────────────────
        var signals = IntentAnalyzer.Analyze(task);

        // ── Stage 2: Memory Block ────────────────────────────────────────────
        var (memoryBlock, memLoaded, memIncluded) =
            await BuildMemoryBlockAsync(agentName, signals, ct);

        // ── Stage 3: System Prompt ───────────────────────────────────────────
        var baseInstructions = agentCfg?.Instructions ?? string.Empty;
        var augmentedInstr   = request.AdditionalInstructions is { Length: > 0 } extra
            ? (string.IsNullOrWhiteSpace(baseInstructions) ? extra : $"{baseInstructions}\n\n{extra}")
            : baseInstructions;
        var systemPrompt = BuildSystemPrompt(augmentedInstr, memoryBlock);

        // ── Stage 4: History / Context Assembly ──────────────────────────────
        IReadOnlyList<ChatMessage> baseMessages;
        IReadOnlyList<ChatMessage> historyMessages = [];  // used for breakdown stats below
        int sessionContextChars = 0;
        int historyChars        = 0;
        var contextStrategy     = ContextAssemblyMetrics.Strategies.SharedHistoryFallback;
        IReadOnlyList<string> declaredSources = [];
        IReadOnlyList<string> emptySources    = [];

        var isolation = agentCfg?.Isolation ?? AgentIsolation.Fresh;
        var directive = request.Directive
            ?? (isolation is AgentIsolation.Fresh or AgentIsolation.Fork
                ? OrchestratorHelpers.FindLastDirective(history)
                : null);

        if (isolation == AgentIsolation.Fresh)
        {
            // Fresh: never touch SharedHistory. Build from the synthesized directive (if any)
            // plus whatever Context: sources this agent declares — even when that list is empty,
            // this is NOT the SharedHistoryFallback path.
            var contextSources = (IReadOnlyList<ContextSource>?)agentCfg?.Context ?? [];
            if (_contextAssembler is not null)
            {
                var assembled   = await _contextAssembler.AssembleForAgentAsync(
                    agentName, task, contextSources,
                    history as IList<ChatMessage> ?? new List<ChatMessage>(history), directive, ct);
                baseMessages    = assembled.Messages;
                historyChars    = baseMessages.Sum(m => m.Text?.Length ?? 0);
                historyMessages = baseMessages;
                declaredSources = contextSources.Select(s => s.Source).ToList();
                emptySources    = assembled.EmptySources;
            }
            else
            {
                // No assembler configured — degrade to the directive/task alone rather than
                // falling back to the shared transcript, preserving the Fresh isolation invariant.
                baseMessages    = [new ChatMessage(ChatRole.User, directive?.Format() ?? task)];
                historyChars    = baseMessages.Sum(m => m.Text?.Length ?? 0);
                historyMessages = baseMessages;
            }
            contextStrategy = ContextAssemblyMetrics.Strategies.ArtifactSpec;
        }
        else if (agentCfg?.Context is { Count: > 0 } contextSources2 && _contextAssembler is not null)
        {
            // `sees: conversation` and `sees: fork` agents see the shared conversation; their sources are added after
            // it, at the end, where a change to them leaves the conversation's cached prefix alone. They used to
            // replace it, so these agents saw only their own past turns.
            var filtered    = ContextWindowFilter.Apply(history, agentCfg?.ContextWindow);
            var empty       = new List<string>();
            var block       = await _contextAssembler.BuildArtifactBlockAsync(contextSources2, empty, ct);
            baseMessages    = block is null ? filtered : [.. filtered, block];
            if (isolation == AgentIsolation.Fork && directive is not null)
                baseMessages = [.. baseMessages, new ChatMessage(ChatRole.User, directive.Format())];
            historyChars    = filtered.Sum(m => m.Text?.Length ?? 0);
            historyMessages = filtered;
            contextStrategy = ContextAssemblyMetrics.Strategies.ArtifactSpec;
            declaredSources = contextSources2.Select(s => s.Source).ToList();
            emptySources    = empty;
        }
        else
        {
            var filtered   = ContextWindowFilter.Apply(history, agentCfg?.ContextWindow);
            historyChars   = filtered.Sum(m => m.Text?.Length ?? 0);
            historyMessages = filtered;
            var sessionCtx = _contextAssembler is not null
                ? await _contextAssembler.ReadSessionContextAsync(ct)
                : null;

            if (sessionCtx is not null)
                sessionContextChars = sessionCtx.Length;

            baseMessages = BuildDefaultMessages(filtered, sessionCtx);

            // Fork: layer the synthesized directive on top of the full shared transcript.
            if (isolation == AgentIsolation.Fork && directive is not null)
                baseMessages = [.. baseMessages, new ChatMessage(ChatRole.User, directive.Format())];
        }

        // ── History breakdown (role + compaction) ────────────────────────────
        int  historyMsgCount       = historyMessages.Count;
        int  historyUserCount      = 0;
        int  historyAssistantCount = 0;
        int  historyToolCount      = 0;
        bool historyHasCompaction  = false;
        foreach (var m in historyMessages)
        {
            if      (m.Role == ChatRole.User)      historyUserCount++;
            else if (m.Role == ChatRole.Assistant) historyAssistantCount++;
            else if (m.Role == ChatRole.Tool)      historyToolCount++;
            // Compaction summaries are user-role messages injected by ConversationCompactor /
            // ContextRebuilder. The IsCompactionSummary flag lives only on AgentMessage and is
            // lost when replayed into the shared ChatMessage history — detect by a marker that
            // is actually present in every summary format (unlike "RESUMPTION NOTE:", which is
            // an optional trailing footer, not a prefix, and never appears at all in "intent"
            // mode — this check could never fire). The CONVERSATION SUMMARY
            // header can itself be preceded by a prefix block (reasoning/symbol/objective/brief/
            // exploration), so these are substring checks, not StartsWith.
            if (!historyHasCompaction
                && m.Role == ChatRole.User
                && m.Text is { } text
                && (text.Contains("[CONVERSATION SUMMARY", StringComparison.Ordinal)
                    || text.Contains("[INTENT-DERIVED RECONSTRUCTION", StringComparison.Ordinal)
                    || text.Contains("[COMPACTION FAILED", StringComparison.Ordinal)
                    || text.Contains("[CONTEXT RECONSTRUCTION", StringComparison.Ordinal)))
                historyHasCompaction = true;
        }

        // ── Stage 5: Prompt Construction ─────────────────────────────────────
        var finalMessages = new List<ChatMessage>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            finalMessages.Add(new ChatMessage(ChatRole.System, systemPrompt));

        finalMessages.AddRange(baseMessages);

        sw.Stop();
        var budget  = TokenBudget.Unlimited;
        var metrics = new ContextAssemblyMetrics
        {
            AgentName                  = agentName,
            MemoryEntriesLoaded        = memLoaded,
            MemoryEntriesIncluded      = memIncluded,
            TotalContextChars          = finalMessages.Sum(m => m.Text?.Length ?? 0),
            SystemPromptChars          = systemPrompt.Length,
            MemoryChars                = memoryBlock?.Length ?? 0,
            SessionContextChars        = sessionContextChars,
            HistoryChars               = historyChars,
            HistoryMessageCount        = historyMsgCount,
            HistoryUserCount           = historyUserCount,
            HistoryAssistantCount      = historyAssistantCount,
            HistoryToolCount           = historyToolCount,
            HistoryHasCompactionSummary = historyHasCompaction,
            AssemblyDuration           = sw.Elapsed,
            ContextStrategy            = contextStrategy,
            DeclaredSources            = declaredSources,
            EmptySources               = emptySources,
        };

        _logger?.LogDebug(
            "[ContextPipeline] {Agent}: {MsgCount} messages, {MemIncluded}/{MemLoaded} memory | {Ms}ms",
            agentName, finalMessages.Count,
            metrics.MemoryEntriesIncluded, metrics.MemoryEntriesLoaded,
            (int)sw.Elapsed.TotalMilliseconds);

        return new AssembledContext(systemPrompt, finalMessages, budget, metrics);
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    private async Task<(string? Block, int Loaded, int Included)> BuildMemoryBlockAsync(
        string agentName,
        IntentSignals signals,
        CancellationToken ct)
    {
        if (_memoryManager is null) return (null, 0, 0);
        try
        {
            IReadOnlyList<string> terms = [.. signals.Keywords, .. signals.ReferencedSymbols, .. signals.FailurePatterns];
            var block = await _memoryManager.PreTurnAsync(agentName, terms, ct);
            return block is not null ? (block, 1, 1) : (null, 0, 0);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (null, 0, 0); }
    }

    private static string BuildSystemPrompt(string instructions, string? memoryBlock)
    {
        if (string.IsNullOrWhiteSpace(memoryBlock))
            return instructions;
        if (string.IsNullOrWhiteSpace(instructions))
            return memoryBlock;
        return $"{instructions}\n\n{memoryBlock}";
    }

    // Appends the session context file content after all history messages so it sits
    // at the recency boundary, where models pay the most attention.
    private static IReadOnlyList<ChatMessage> BuildDefaultMessages(
        IReadOnlyList<ChatMessage> filtered,
        string?                   sessionCtx)
    {
        if (sessionCtx is null) return filtered;

        var result = new List<ChatMessage>(filtered.Count + 1);
        result.AddRange(filtered);
        result.Add(new ChatMessage(ChatRole.User, $"[Session Context]\n\n{sessionCtx.Trim()}"));
        return result;
    }
}
