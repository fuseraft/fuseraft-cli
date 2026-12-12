using System.Diagnostics;
using System.Text;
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
///   <item>System prompt — agent instructions + relevance-ranked memory block.</item>
///   <item>Intent analysis — keywords and symbols extracted from the task.</item>
///   <item>Knowledge retrieval — always-on query of the knowledge layer (unless <c>KnowledgeWeight.None</c>).</item>
///   <item>Graph expansion — one-hop neighbour traversal for <c>KnowledgeWeight.High</c> agents.</item>
///   <item>Context budgeting — rank artifacts by confidence, trim to limits.</item>
///   <item>Prompt construction — assemble the final message list.</item>
/// </list>
///
/// <para>Invariant: <c>ContextWindowFilter.Apply()</c> is never called by orchestrators directly.
/// All history filtering happens inside this class.</para>
/// </summary>
public sealed class ContextAssemblyPipeline : IContextAssemblyPipeline
{
    private readonly IKnowledgeLayer?          _knowledgeLayer;
    private readonly KnowledgeRetriever?       _retriever;
    private readonly GraphExpansionRetriever?  _graphExpander;
    private readonly MemoryManager?            _memoryManager;
    private readonly ContextAssembler?         _contextAssembler;
    private readonly EventEmitter?             _emitter;
    private readonly ILogger?                  _logger;

    // Per-instance state, set by SetSessionId().
    private string _sessionId = string.Empty;

    // Knowledge artifact budget: 6 000 chars (~1 500 tokens).
    private const int KnowledgeBudgetChars = 6_000;

    public ContextAssemblyPipeline(
        IKnowledgeLayer?          knowledgeLayer    = null,
        MemoryManager?            memoryManager     = null,
        ContextAssembler?         contextAssembler  = null,
        GraphExpansionRetriever?  graphExpander     = null,
        RepositoryKnowledgeStore? knowledgeStore    = null,
        EventEmitter?             eventEmitter      = null,
        ILogger<ContextAssemblyPipeline>? logger    = null)
    {
        _knowledgeLayer   = knowledgeLayer;
        _retriever        = knowledgeLayer is not null
            ? new KnowledgeRetriever(knowledgeLayer, knowledgeStore: knowledgeStore)
            : null;
        _graphExpander    = graphExpander;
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
        var weight     = agentCfg?.KnowledgeWeight ?? KnowledgeWeight.Default;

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

        // ── Stage 4: Knowledge Retrieval ─────────────────────────────────────
        var knowledgeItems    = new List<KnowledgeItem>();
        var artifacts         = new List<ContextArtifact>();
        int knRetrieved       = 0;
        ContextArtifact? knowledgeArtifact = null;

        if (weight != KnowledgeWeight.None && _retriever is not null && !signals.IsEmpty)
        {
            var (retrieved, retrievedCount) = await RetrieveKnowledgeAsync(agentName, signals, weight, ct);
            knRetrieved = retrievedCount;
            knowledgeItems.AddRange(retrieved);

            if (knowledgeItems.Count > 0)
            {
                var block = FormatKnowledgeBlock(knowledgeItems);
                knowledgeArtifact = new ContextArtifact(
                    Type:     "knowledge",
                    Title:    "Retrieved Knowledge",
                    Content:  block,
                    Priority: 90);
                artifacts.Add(knowledgeArtifact);
            }
        }

        // ── Stage 5: History / Context Assembly ──────────────────────────────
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
            // an optional trailing footer, not a prefix, and never appears at all for map-reduce
            // sessions or "intent" mode — this check could never fire). The CONVERSATION SUMMARY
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

        // ── Stage 6: Artifact Injection ──────────────────────────────────────
        var finalMessages = new List<ChatMessage>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            finalMessages.Add(new ChatMessage(ChatRole.System, systemPrompt));

        finalMessages.AddRange(baseMessages);

        int knowledgeChars = 0;
        if (knowledgeArtifact is not null)
        {
            bool hasExplicitBroker = agentCfg?.Context?.Any(s =>
                s.Source.StartsWith("broker", StringComparison.OrdinalIgnoreCase)) == true;

            if (!hasExplicitBroker)
            {
                var knowledgeText = $"[Pipeline Knowledge]\n\n{knowledgeArtifact.Content}";
                bool alreadyPresent = baseMessages.Any(m =>
                    m.Role == ChatRole.User &&
                    string.Equals(m.Text, knowledgeText, StringComparison.Ordinal));

                if (!alreadyPresent)
                {
                    knowledgeChars = knowledgeArtifact.Content.Length;
                    finalMessages.Add(new ChatMessage(ChatRole.User, knowledgeText));
                }
            }
        }

        sw.Stop();
        var budget  = TokenBudget.Unlimited;
        var metrics = new ContextAssemblyMetrics
        {
            AgentName                  = agentName,
            KnowledgeItemsRetrieved    = knRetrieved,
            KnowledgeItemsIncluded     = knowledgeItems.Count,
            MemoryEntriesLoaded        = memLoaded,
            MemoryEntriesIncluded      = memIncluded,
            ArtifactsAssembled         = artifacts.Count,
            TotalContextChars          = finalMessages.Sum(m => m.Text?.Length ?? 0),
            SystemPromptChars          = systemPrompt.Length,
            MemoryChars                = memoryBlock?.Length ?? 0,
            SessionContextChars        = sessionContextChars,
            KnowledgeChars             = knowledgeChars,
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
            "[ContextPipeline] {Agent}: {MsgCount} messages, {KnIncluded}/{KnRetrieved} knowledge, " +
            "{MemIncluded}/{MemLoaded} memory, {ArtCount} artifacts | weight={Weight} | {Ms}ms",
            agentName, finalMessages.Count,
            metrics.KnowledgeItemsIncluded, metrics.KnowledgeItemsRetrieved,
            metrics.MemoryEntriesIncluded, metrics.MemoryEntriesLoaded,
            artifacts.Count, weight, (int)sw.Elapsed.TotalMilliseconds);

        return new AssembledContext(systemPrompt, finalMessages, artifacts, knowledgeItems, budget, metrics);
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

    // Returns (included items, total retrieved before budgeting).
    private async Task<(IReadOnlyList<KnowledgeItem> Items, int RetrievedCount)> RetrieveKnowledgeAsync(
        string agentName,
        IntentSignals signals,
        KnowledgeWeight weight,
        CancellationToken ct)
    {
        var queryCount = signals.ReferencedSymbols.Count + signals.Keywords.Count + signals.FailurePatterns.Count;
        if (_emitter is not null)
            _ = _emitter.EmitAsync(EventTypes.KnowledgeLookup, agent: agentName, payload: new
            {
                query_count      = queryCount,
                symbols          = signals.ReferencedSymbols.Count,
                keywords         = signals.Keywords.Count,
                failure_patterns = signals.FailurePatterns.Count,
                weight           = weight.ToString(),
            });

        var allSignals = signals;

        // Graph expansion: for High-weight agents, expand seed symbols one hop.
        if (weight >= KnowledgeWeight.High && _graphExpander is not null &&
            signals.ReferencedSymbols.Count > 0)
        {
            try
            {
                var expanded = await _graphExpander.ExpandAsync(signals.ReferencedSymbols, ct: ct);
                if (expanded.Count > 0)
                {
                    allSignals = new IntentSignals
                    {
                        Keywords          = signals.Keywords,
                        ReferencedSymbols = signals.ReferencedSymbols.Concat(expanded)
                                               .Distinct(StringComparer.OrdinalIgnoreCase)
                                               .Take(20)
                                               .ToList(),
                        FailurePatterns   = signals.FailurePatterns,
                    };
                }
            }
            catch { /* graph expansion is best-effort */ }
        }

        IReadOnlyList<RetrievedItem> rawItems;
        try   { rawItems = await _retriever!.RetrieveAsync(allSignals, ct); }
        catch { return ([], 0); }

        int retrievedCount = rawItems.Count;

        // For Low weight, only include high-confidence items.
        var filtered = weight == KnowledgeWeight.Low
            ? rawItems.Where(r => r.ConfidenceTier is "Verified" or "Inferred").ToList()
            : rawItems.Where(r => !r.IsExpired).ToList();

        // Budget to KnowledgeBudgetChars.
        var budgeted = ContextBudgeter.Budget(filtered, KnowledgeBudgetChars);

        var items = budgeted
            .Select(r => new KnowledgeItem(
                Id:         r.Result.Id,
                Kind:       r.Result.Kind.ToString(),
                Title:      r.Result.Title ?? string.Empty,
                Content:    r.Result.Summary ?? string.Empty,
                Confidence: TierToConfidence(r.ConfidenceTier)))
            .ToList();

        if (_emitter is not null)
        {
            if (items.Count > 0)
                _ = _emitter.EmitAsync(EventTypes.KnowledgeHit, agent: agentName, payload: new
                {
                    retrieved = retrievedCount,
                    included  = items.Count,
                });
            else
                _ = _emitter.EmitAsync(EventTypes.KnowledgeMiss, agent: agentName, payload: new
                {
                    retrieved   = retrievedCount,
                    query_count = queryCount,
                });
        }

        return (items, retrievedCount);
    }

    private static float TierToConfidence(string tier) => tier switch
    {
        "Verified" => 0.95f,
        "Inferred" => 0.80f,
        "Assumed"  => 0.60f,
        _          => 0.40f,
    };

    private static string FormatKnowledgeBlock(IReadOnlyList<KnowledgeItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Knowledge Broker — retrieved context]");

        var byKind = items.GroupBy(i => i.Kind, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var group in byKind.OrderBy(g => g.Key))
        {
            sb.AppendLine();
            sb.AppendLine($"## {group.Key}");
            foreach (var item in group)
            {
                sb.Append($"- {item.Title}");
                if (!string.IsNullOrWhiteSpace(item.Content))
                    sb.Append($": {item.Content}");
                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd();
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
