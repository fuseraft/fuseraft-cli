using System.Runtime.CompilerServices;
using AgentGovernance;
using AgentGovernance.Hypervisor;
using AgentGovernance.Trust;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using fuseraft.Core;
using fuseraft.Core.Images;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Infrastructure.Agents;

/// <summary>
/// Composes the chat-client middleware chain (in-turn compaction, adaptive context-trim retry,
/// pre-flight budget/payload enforcement, telemetry events) and the governance middleware ring
/// (<see cref="ChangeTracker"/>/<see cref="SandboxEnforcementFilter"/>) around a constructed
/// agent. Extracted from <see cref="AgentFactory"/> — single-caller-only from <c>Create</c>,
/// built on top of <see cref="AgentContextCompactionFilters"/> for the always-on per-turn
/// filter pipeline.
/// </summary>
internal sealed class AgentMiddlewareBuilder(
    ILogger logger,
    ChangeTracker? changeTracker,
    SecurityConfig? securityConfig,
    GovernanceKernel? governanceKernel,
    AdaptiveTrimTracker? adaptiveTrimTracker = null,
    fuseraft.Orchestration.Contracts.ArtifactWriteGuard? artifactGuard = null,
    IReadOnlyCollection<ArtifactWriterInfo>? artifactWriters = null)
{
    /// <summary>
    /// Composes the context-trim and adaptive-retry middleware layer around
    /// <paramref name="chatClient"/>. Handles in-turn deduplication, window trimming,
    /// handoff detection, pre-flight budget/payload enforcement, and ContextExceeded retries
    /// for both non-streaming and streaming paths.
    /// </summary>
    public IChatClient BuildMiddlewareChain(
        IChatClient chatClient,
        AgentConfig config,
        ChatOptions? chatOptions,
        int maxContextChars,
        int maxInTurnChars,
        int maxInTurnToolPairs,
        int toolSchemaChars,
        long maxPayloadBytes,
        bool hasHandoff,
        EventEmitter? emitter = null,
        int triggerChars = 0)
    {
        // Always wrap: the adaptive context-trim retry fires on any provider rejection
        // classified as ContextExceeded, regardless of whether explicit limits are set.
        // Monotonic counter shared across all inner calls for this agent instance.
        // Lets us correlate inner_call_context events with http_reasoning events in the log.
        int innerCallSeq = 0;

        // Newer models reject a forced tool call outright (Claude Sonnet 5.5 and Opus 5.5: "tool_choice: type \"tool\" and
        // \"any\" are not supported for this model"). After the first rejection this agent asks with auto from then on,
        // so no later request fails the same way or switches tool_choice, which also costs the provider's message cache.
        var forcedToolChoiceRejected = false;

        // A model whose output limit is below DefaultMaxOutputTokens refuses the default cap; after the first refusal
        // this agent asks without one, as it would have before the default existed.
        var outputCapRejected = false;

        // A model that takes no images refuses every request with one in it, and an image inspect_file opened stays in the
        // history; after the first refusal this agent sends a note in its place from then on.
        var imagesRejected = false;

        // Reference budget for AgentContextCompactionFilters.CompactionTriggerRatio — gates
        // the sliding tool-pair window so it only engages once a turn is actually
        // approaching its budget, keeping the request prefix (and a provider's prompt cache)
        // stable below that. Falls back to DefaultTriggerChars when the caller has no
        // configured context-window size and passes no trigger of its own.
        if (triggerChars <= 0)
            triggerChars = maxContextChars > 0 ? maxContextChars : AgentContextCompactionFilters.DefaultTriggerChars;

        // The in-turn budgets are in estimated chars; this shrinks them by how far the provider's own count of the
        // last request outran the estimate (see InputTokenCalibration).
        // Requests under a quarter of the trigger are too small to judge by (see InputTokenCalibration).
        var calibration = new InputTokenCalibration(minSampleChars: triggerChars / 4);
        var rewrites = new RequestRewriteTracker();
        var meter = adaptiveTrimTracker?.Meter;
        string MeterKey(string? run) => run is null ? config.Name : $"{config.Name}/{run}";
        // A trim drops superseded content, collapses old tool rounds and shortens old results, all at once, down to
        // the view's low-water mark; between trims requests only grow.
        var policy = adaptiveTrimTracker?.Policy;
        var pins = adaptiveTrimTracker?.Pins;
        var dropState = new System.Collections.Concurrent.ConcurrentDictionary<string, (int Version, int Dropped)>(StringComparer.Ordinal);
        var requestView = new CacheStableRequestView((stored, target, ct) => AgentContextCompactionFilters.TrimNearBudget(
            AgentContextCompactionFilters.DropSupersededContent(stored), maxInTurnToolPairs,
            maxInTurnChars > 0 ? target : 0, triggerChars: 0, ct,
            pins: pins, byUse: policy?.Mode == fuseraft.Infrastructure.Context.ContextPolicyMode.Adaptive), policy: policy,
            cacheTtl: () => meter?.Lifetimes?.TtlFor(config.Model.ModelId) ?? fuseraft.Infrastructure.Context.ContextPolicy.DefaultCacheTtl);
        // The pre-flight checks count the tool schemas as well as the messages. With the view's budget above theirs, every
        // request in between was cut by the streaming pre-trim (or failed the context check and was retried trimmed),
        // shortening older tool results again on each one, so none of them matched the request before.
        var viewChars = maxInTurnChars > 0 ? maxInTurnChars : triggerChars;
        if (maxContextChars > 0)
            viewChars = Math.Min(viewChars, Math.Max(1, maxContextChars - toolSchemaChars));
        if (maxPayloadBytes > 0)
            viewChars = (int)Math.Min(viewChars, Math.Max(1, (maxPayloadBytes - 2048 - (long)(toolSchemaChars * 1.2)) / 1.2));

        return chatClient.AsBuilder()
            .Use(
                getResponseFunc: async (messages, options, inner, ct) =>
                {
                    // Drop superseded writes/reads/shells, truncate intermediate reasoning, then
                    // cap the sliding tool-pair window and char budget — see
                    // AgentContextCompactionFilters.ApplyInTurnFilters for the full rationale.
                    var run = SubagentPlugin.CurrentRunId;
                    messages = await FilterAsync(messages, run, ct);
                    messages = WithPlainTextToolResults(messages);
                    messages = ToolImages.WithToolImages(messages, imagesAllowed: !imagesRejected);

                    // Stop the FunctionInvokingChatClient loop immediately after handoff —
                    // no follow-up LLM call is made, so the agent cannot call more tools.
                    if (hasHandoff && HandoffWasInvoked(messages))
                        return new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty));

                    var merged  = chatOptions is not null ? MergeOptions(messages, options, chatOptions, hasHandoff) : options;
                    if (forcedToolChoiceRejected) merged = Unforced(merged);
                    if (outputCapRejected) merged = Uncapped(merged);
                    var baseMsg = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();

                    // Probe 3: emit a per-inner-call context snapshot after all trimming.
                    // Captures the exact content-type breakdown the provider will receive,
                    // making it possible to identify which content type drives token growth.
                    // Set the ambient call-seq so RawReasoningCaptureHandler can echo it into
                    // http_reasoning — enabling per-call correlation of estimated vs actual tokens.
                    // Subagent HTTP calls naturally see null here (they run in FunctionInvokingChatClient's
                    // execution context, captured before this middleware ran, so the value never flows to them).
                    var callSeq = Interlocked.Increment(ref innerCallSeq);
                    InnerCallId.Current.Value = callSeq;
                    if (emitter is not null)
                        _ = emitter.EmitAsync(EventTypes.InnerCallContext,
                            agent: config.Name, turn: null,
                            payload: BuildInnerCallContextPayload(
                                baseMsg, toolSchemaChars, callSeq, calibration.Factor));

                    // Adaptive retry: on ContextExceeded the context is progressively
                    // trimmed (tool results truncated → dropped) and the call retried.
                    // Pre-flight budget/payload checks run on each attempt so they act as
                    // early-exit guards rather than hard failures.
                    for (int attempt = 0; ; attempt++)
                    {
                        var ctx = attempt == 0
                            ? (IEnumerable<ChatMessage>)baseMsg
                            : AdaptiveTrimMessages(baseMsg, attempt);
                        try
                        {
                            if (maxContextChars > 0)
                                EnforceContextBudget(config.Name, ctx, maxContextChars, toolSchemaChars);
                            if (maxPayloadBytes > 0)
                                EnforcePayloadLimit(config.Name, ctx, toolSchemaChars, maxPayloadBytes);

                            if (emitter is not null)
                                _ = emitter.EmitAsync(EventTypes.ModelCall,
                                    agent: config.Name, turn: null,
                                    payload: new
                                    {
                                        model         = config.Model.ModelId,
                                        attempt,
                                        message_count = baseMsg.Count,
                                        call_seq      = callSeq,
                                    });

                            var change = rewrites.ObserveSent(run, ctx, merged?.Tools, attempt);
                            if (attempt == 0) meter?.ObserveSent(MeterKey(run), ctx, change.Cause);
                            var response = await inner.GetResponseAsync(ctx, merged, ct);
                            RecordSent(run, inner, ctx, merged, response.Usage.CacheReadTokens());
                            adaptiveTrimTracker?.RecordModelCall(config.Name, response.Usage);
                            meter?.ObserveUsage(response.Usage.PromptTokens(), response.Usage.CacheReadTokens(), response.Usage.CacheWriteTokens(),
                                attempt == 0 ? MeterKey(run) : null, config.Model.ModelId);
                            calibration.Record(
                                AgentContextCompactionFilters.EstimateTotalChars(ctx) + toolSchemaChars,
                                response.Usage.PromptTokens());

                            if (emitter is not null)
                                _ = emitter.EmitAsync(EventTypes.ModelResponse,
                                    agent: config.Name, turn: null,
                                    payload: ModelResponsePayload(
                                        config.Model.ModelId, response.FinishReason, response.Usage, callSeq, change, attempt, run));

                            return response;
                        }
                        catch (Exception ex) when (IsForcedToolChoiceRejection(merged, ex))
                        {
                            RecordForcedToolChoiceRejected(ex);
                            merged = Unforced(merged);
                            attempt--;
                        }
                        catch (Exception ex) when (IsDefaultOutputCapRejection(merged, ex))
                        {
                            RecordOutputCapRejected(ex);
                            merged = Uncapped(merged);
                            attempt--;
                        }
                        catch (Exception ex) when (!imagesRejected && ToolImages.AnySent(baseMsg) && IsImageRejection(ex))
                        {
                            RecordImagesRejected(ex);
                            baseMsg = ToolImages.Unsent(baseMsg);
                            attempt--;
                        }
                        catch (Exception ex) when (attempt < AdaptiveContextTrimMaxRetries
                                                   && IsContextLimitException(ex))
                        {
                            logger.LogWarning(
                                "[context-trim] {Agent} stage {Stage}/{Max}: {Error} — reducing tool results and retrying",
                                config.Name, attempt + 1, AdaptiveContextTrimMaxRetries,
                                ex.Message[..Math.Min(ex.Message.Length, 120)].Replace('\n', ' '));
                            // Surviving this call by truncating content doesn't shrink the
                            // persisted history — flag it so CompactionCoordinator forces a
                            // real compaction before the next turn hits the same wall.
                            adaptiveTrimTracker?.RecordTrim(config.Name);
                        }
                        catch (TimeoutException tex)
                        {
                            if (emitter is not null)
                                _ = emitter.EmitAsync(EventTypes.ModelTimeout,
                                    agent: config.Name, turn: null,
                                    payload: new
                                    {
                                        model    = config.Model.ModelId,
                                        attempt,
                                        call_seq = callSeq,
                                        message  = tex.Message[..Math.Min(tex.Message.Length, 200)],
                                    });
                            throw;
                        }
                        catch (Exception ex)
                        {
                            if (emitter is not null)
                                _ = emitter.EmitAsync(EventTypes.ModelError,
                                    agent: config.Name, turn: null,
                                    payload: new
                                    {
                                        model    = config.Model.ModelId,
                                        attempt,
                                        call_seq = callSeq,
                                        error    = ex.Message[..Math.Min(ex.Message.Length, 200)],
                                    });
                            throw;
                        }
                    }
                },
                getStreamingResponseFunc: (messages, options, inner, ct) =>
                    StreamWithToolPairWindowAsync(messages, options, inner, ct))
            .Build();

        // KeepLastToolPairs is async (it delegates to MAF's ToolResultCompactionStrategy),
        // so the streaming path — unlike getResponseFunc above, which is already async —
        // needs to be its own async iterator rather than a synchronous lambda that returns
        // inner.GetStreamingResponseAsync(...) directly.
        // Drops superseded content, then trims near the budget (see ApplyInTurnFilters), noting the request at each
        // step so model_response can say which one changed its prefix.
        async Task<IEnumerable<ChatMessage>> FilterAsync(IEnumerable<ChatMessage> messages, string? run, CancellationToken ct)
        {
            var stored = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
            rewrites.ObserveInputs(run, stored, stored);
            meter?.ObserveStored(MeterKey(run), stored);
            var rendered = await requestView.RenderAsync(run, stored, calibration.Scale(viewChars), ct);
            if (pins is null) return rendered;
            var now = (pins.Version, Dropped: pins.DroppedCount > 0
                ? rendered.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count(r => pins.IsDropped(r.CallId))
                : 0);
            // Only a drop (or undrop) that changed a result in this run's request is what rewrote its prefix.
            if (dropState.TryGetValue(run ?? "", out var seen) && seen.Version != now.Version && seen.Dropped != now.Dropped)
                rewrites.ObserveUserDrop(run);
            dropState[run ?? ""] = now;
            return now.Dropped > 0 ? WithoutDropped(rendered, pins) : rendered;
        }

        // A subagent's run isn't the conversation, so only the agent's own requests are kept for compaction to start from.
        void RecordSent(string? run, IChatClient inner, IEnumerable<ChatMessage> sent, ChatOptions? options, long cacheRead)
        {
            if (run is not null || adaptiveTrimTracker is null) return;
            adaptiveTrimTracker.LastRequests.Record(new(
                config.Name, inner, [.. sent], options, config.Model.ModelId,
                SeesHistory: config.Isolation is AgentIsolation.Shared or AgentIsolation.Fork && config.ContextWindow is null,
                CacheReadTokens: cacheRead));
        }

        void RecordImagesRejected(Exception ex)
        {
            imagesRejected = true;
            logger.LogInformation("{Agent}: {Model} refused an image ({Error}); sending a note in place of images from now on",
                config.Name, config.Model.ModelId, ex.Message[..Math.Min(ex.Message.Length, 120)].Replace('\n', ' '));
        }

        void RecordOutputCapRejected(Exception ex)
        {
            outputCapRejected = true;
            logger.LogInformation("{Agent}: {Model} refused the default output cap of {Cap:N0} tokens ({Error}); asking without one from now on",
                config.Name, config.Model.ModelId, DefaultMaxOutputTokens, ex.Message[..Math.Min(ex.Message.Length, 120)].Replace('\n', ' '));
        }

        void RecordForcedToolChoiceRejected(Exception ex)
        {
            if (forcedToolChoiceRejected) return;
            forcedToolChoiceRejected = true;
            logger.LogInformation("{Agent}: {Model} refused a forced tool call ({Error}); asking with tool choice auto from now on",
                config.Name, config.Model.ModelId, ex.Message[..Math.Min(ex.Message.Length, 120)].Replace('\n', ' '));
        }

        async IAsyncEnumerable<ChatResponseUpdate> StreamWithToolPairWindowAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options,
            IChatClient inner,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var run = SubagentPlugin.CurrentRunId;
            messages = await FilterAsync(messages, run, ct);
            messages = WithPlainTextToolResults(messages);
            messages = ToolImages.WithToolImages(messages, imagesAllowed: !imagesRejected);
            if (hasHandoff && HandoffWasInvoked(messages))
                yield break;

            var merged = chatOptions is not null ? MergeOptions(messages, options, chatOptions, hasHandoff) : options;
            if (forcedToolChoiceRejected) merged = Unforced(merged);
            if (outputCapRejected) merged = Uncapped(merged);

            // Pre-trim proactively when limits are known — cheap and always safe up front.
            if (maxContextChars > 0 || maxPayloadBytes > 0)
                messages = ProactivelyTrimIfNeeded(
                    config.Name, messages, maxContextChars, maxPayloadBytes, toolSchemaChars, logger);

            var baseMsg = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();

            // Same per-inner-call context snapshot as the non-streaming path above — see its
            // comment for the full rationale. One call_seq per inner call (shared across
            // retry attempts below), not per attempt — matches the non-streaming path so the
            // two are directly comparable in the event log.
            var callSeq = Interlocked.Increment(ref innerCallSeq);
            InnerCallId.Current.Value = callSeq;
            if (emitter is not null)
                _ = emitter.EmitAsync(EventTypes.InnerCallContext,
                    agent: config.Name, turn: null,
                    payload: BuildInnerCallContextPayload(baseMsg, toolSchemaChars, callSeq, calibration.Factor));

            // Reactive adaptive-trim retry — same stages as the non-streaming path above,
            // but only viable before the first update reaches the caller. A context-limit
            // rejection is a request-validation failure the provider raises before emitting
            // any tokens, so it always surfaces on the *first* MoveNextAsync — once any
            // update has already been yielded (and displayed/consumed), a later mid-stream
            // failure can no longer be retried without producing garbled duplicate output,
            // so it propagates as a normal error instead, same as the non-streaming path
            // once its own retries are exhausted.
            for (int attempt = 0; ; attempt++)
            {
                var ctxMsgs = attempt == 0 ? (IEnumerable<ChatMessage>)baseMsg : AdaptiveTrimMessages(baseMsg, attempt);

                if (emitter is not null)
                    _ = emitter.EmitAsync(EventTypes.ModelCall,
                        agent: config.Name, turn: null,
                        payload: new
                        {
                            model         = config.Model.ModelId,
                            attempt,
                            message_count = baseMsg.Count,
                            call_seq      = callSeq,
                            streaming     = true,
                        });

                var change = rewrites.ObserveSent(run, ctxMsgs, merged?.Tools, attempt);
                if (attempt == 0) meter?.ObserveSent(MeterKey(run), ctxMsgs, change.Cause);
                var enumerator = inner.GetStreamingResponseAsync(ctxMsgs, merged, ct).GetAsyncEnumerator(ct);
                try
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync();
                    }
                    catch (Exception ex) when (IsForcedToolChoiceRejection(merged, ex))
                    {
                        RecordForcedToolChoiceRejected(ex);
                        merged = Unforced(merged);
                        attempt--;
                        continue;
                    }
                    catch (Exception ex) when (IsDefaultOutputCapRejection(merged, ex))
                    {
                        RecordOutputCapRejected(ex);
                        merged = Uncapped(merged);
                        attempt--;
                        continue;
                    }
                    catch (Exception ex) when (!imagesRejected && ToolImages.AnySent(baseMsg) && IsImageRejection(ex))
                    {
                        RecordImagesRejected(ex);
                        baseMsg = ToolImages.Unsent(baseMsg);
                        attempt--;
                        continue;
                    }
                    catch (Exception ex) when (attempt < AdaptiveContextTrimMaxRetries && IsContextLimitException(ex))
                    {
                        logger.LogWarning(
                            "[context-trim] {Agent} stage {Stage}/{Max} (streaming): {Error} — reducing tool results and retrying",
                            config.Name, attempt + 1, AdaptiveContextTrimMaxRetries,
                            ex.Message[..Math.Min(ex.Message.Length, 120)].Replace('\n', ' '));
                        // Same reasoning as the non-streaming path: surviving via truncation
                        // doesn't shrink the persisted history, so flag it for a forced
                        // real compaction before the next turn.
                        adaptiveTrimTracker?.RecordTrim(config.Name);
                        continue;
                    }

                    if (!moved) yield break;

                    // Usage/finish-reason typically land only on the final update, but track
                    // "last non-null wins" across every chunk in case a provider streams them
                    // earlier or progressively — mirrors SubagentPlugin's streaming variant.
                    ChatFinishReason? finishReason = enumerator.Current.FinishReason;
                    // Usage typically lands only on the final update, but some providers report input and output on
                    // separate updates, so each field keeps the last value reported for it.
                    UsageDetails? usage = MergeUsage(enumerator.Current, null);
                    yield return enumerator.Current;

                    while (await enumerator.MoveNextAsync())
                    {
                        finishReason = enumerator.Current.FinishReason ?? finishReason;
                        usage = MergeUsage(enumerator.Current, usage);
                        yield return enumerator.Current;
                    }
                    RecordSent(run, inner, ctxMsgs, merged, usage.CacheReadTokens());
                    adaptiveTrimTracker?.RecordModelCall(config.Name, usage);
                    calibration.Record(AgentContextCompactionFilters.EstimateTotalChars(ctxMsgs) + toolSchemaChars, usage.PromptTokens());
                    meter?.ObserveUsage(usage.PromptTokens(), usage.CacheReadTokens(), usage.CacheWriteTokens(),
                        attempt == 0 ? MeterKey(run) : null, config.Model.ModelId);

                    if (emitter is not null)
                        _ = emitter.EmitAsync(EventTypes.ModelResponse,
                            agent: config.Name, turn: null,
                            payload: ModelResponsePayload(
                                config.Model.ModelId, finishReason, usage, callSeq, change, attempt, run));
                    yield break;
                }
                finally
                {
                    await enumerator.DisposeAsync();
                }
            }
        }
    }

    /// <summary>
    /// Wraps <paramref name="effectiveClient"/> with a <see cref="FunctionInvokingChatClient"/>
    /// (capped at <see cref="AgentConfig.MaxToolCallsPerTurn"/> iterations) and, when a
    /// <see cref="AgentSkillsProvider"/> is present, an outer AIContextProvider layer so
    /// skill tools are visible to the function-invoker.
    /// </summary>
    /// <param name="functionInvoker">
    /// Optional override for <see cref="FunctionInvokingChatClient.FunctionInvoker"/> — lets a
    /// caller observe/short-circuit each tool invocation (see <c>ReplToolLoopGuard</c>, the only
    /// current user). Null (the default, and the only value orchestration agents pass) leaves
    /// the framework's own invocation path untouched.
    /// </param>
    public static IChatClient BuildEventEmitMiddleware(
        IChatClient effectiveClient,
        AgentConfig config,
        AgentSkillsProvider? skillsProvider,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>>? functionInvoker = null,
        bool allowConcurrentInvocation = false,
        FileLedger? ledger = null)
    {
        // Pre-configure FunctionInvokingChatClient so ChatClientAgent reuses our instance
        // (it only adds its own when none is present in the pipeline). This lets us set
        // MaximumIterationsPerRequest per agent instead of accepting the framework default (40).
        // We always set this so the limit is explicit and visible, even when using the default.
        var maxIterations = config.MaxToolCallsPerTurn > 0 ? config.MaxToolCallsPerTurn : 40;
        var outputLimit = new OutputLimitWatcher(effectiveClient);
        var functionInvokingClient = outputLimit
            .AsBuilder()
            .UseFunctionInvocation(configure: c =>
            {
                c.MaximumIterationsPerRequest = maxIterations;
                c.AllowConcurrentInvocation   = allowConcurrentInvocation;
                c.FunctionInvoker = ClearSkillPlaceholders(CutOffCallGuard(ledger is null ? functionInvoker : ChangeReportingInvoker(functionInvoker, ledger, config.Name), outputLimit));
            })
            .Build();

        // Skills context provider wraps outside the function-invoker so that skill tools
        // (load_skill, run_skill_script, etc.) are visible to the function-invoker when
        // the model requests them. AIContextProvider must be the outermost layer.
        IChatClient agentChatClient = skillsProvider is not null
            ? functionInvokingClient.AsBuilder().UseAIContextProviders(skillsProvider).Build()
            : functionInvokingClient;

        return agentChatClient;
    }

    /// <summary>Notes whether the model's last reply stopped at its output limit, which cuts off a tool call it was writing.</summary>
    internal sealed class OutputLimitWatcher(IChatClient inner) : DelegatingChatClient(inner)
    {
        public bool CutOff { get; private set; }

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            CutOff = false;
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            CutOff = response.FinishReason == ChatFinishReason.Length;
            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CutOff = false;
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                if (update.FinishReason == ChatFinishReason.Length)
                    CutOff = true;
                yield return update;
            }
        }
    }

    /// <summary>
    /// Refuses a tool call the output limit cut off, one whose arguments didn't parse or lack a required one, with a
    /// result that says so. Run as it was, it failed with a missing-argument error that didn't say why, and a model
    /// tended to send the same oversized call again.
    /// </summary>
    internal static Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> CutOffCallGuard(
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>>? next, OutputLimitWatcher watcher) =>
        async (context, cancellationToken) =>
        {
            if (watcher.CutOff && IsIncomplete(context))
                return CutOffMessage(context.Function.Name);
            return next is not null
                ? await next(context, cancellationToken)
                : await context.Function.InvokeAsync(context.Arguments, cancellationToken);
        };

    /// <summary>A skill an agent loads gets no typed arguments, so its <c>$ARGUMENTS</c> and <c>$1</c>… are emptied, not left literal.</summary>
    internal static Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> ClearSkillPlaceholders(
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next) =>
        async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            return context.Function.Name == "load_skill" && result is not null
                ? fuseraft.Core.Skills.SkillArguments.Clear(ToolResultText.ToStringOrDefault(result))
                : result;
        };

    internal static string CutOffMessage(string tool) =>
        $"[ERROR] Your reply reached the output token limit while writing this {tool} call, so its arguments were cut off. " +
        "It did not run and nothing changed.\n" +
        "1. Make the call again with less in it.\n" +
        "2. For a large file: write_file a short first part, then add the rest in pieces with patch_file " +
        "(oldText = the file's current last lines, newText = those lines plus the next part).";

    static bool IsIncomplete(FunctionInvocationContext context)
    {
        if (context.CallContent?.Exception is not null)
            return true;
        if (!context.Function.JsonSchema.TryGetProperty("required", out var required) || required.ValueKind != System.Text.Json.JsonValueKind.Array)
            return false;
        return required.EnumerateArray().Any(name => name.GetString() is { } key && context.Arguments?.ContainsKey(key) != true);
    }

    /// <summary>
    /// Checks the files the agent has seen before and after each tool runs, and adds to the tool's result what changed:
    /// before it, outside fuseraft; during it, while that tool ran. A shell command that rewrote a
    /// file the agent has open, or a formatter, an editor or another process, is reported where the agent will read it.
    /// </summary>
    internal static Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> ChangeReportingInvoker(
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>>? next, FileLedger ledger, string? agent = null) =>
        async (context, cancellationToken) =>
        {
            // Each agent, in each parallel branch, keeps its own view of the files: another's read or write of a file
            // doesn't make this one's copy current.
            if (agent is not null && ledger.SeparateObservers)
                FileLedger.ObserveAs($"{agent}/{ledger.ToolChangeScope?.Invoke()}");
            // A subagent's tools run inside the parent's call, whose own check reports what the subagent changed.
            var report  = ReadScope.Current is null;
            var outside = report ? ledger.Sweep() : [];
            var result  = next is not null
                ? await next(context, cancellationToken)
                : await context.Function.InvokeAsync(context.Arguments, cancellationToken);
            var during  = report ? ledger.Sweep() : [];
            // Both go to the change log, tied to this call, so a change made between calls orders before it and one made
            // while it ran is its own.
            var callId  = context.CallContent?.CallId;
            ledger.NoteToolChanges([.. outside.Select(c => c with { Outside = true, CallId = callId }), .. during.Select(c => c with { CallId = callId })]);
            if (outside.Count == 0 && during.Count == 0) return result;

            var text = ToolResultText.ToStringOrDefault(result);
            if (outside.Count > 0) text += "\n\n" + FileChangeNotice.Build(outside, during: null);
            if (during.Count > 0)  text += "\n\n" + FileChangeNotice.Build(during, context.Function.Name);
            return text;
        };

    /// <summary>
    /// Applies the governance middleware ring: wraps <paramref name="baseAgent"/> with
    /// <see cref="ChangeTracker"/> (outermost, for full auditability) and then with
    /// <see cref="SandboxEnforcementFilter"/> when a filesystem sandbox is configured.
    /// </summary>
    public AIAgent BuildGovernanceMiddleware(AIAgent baseAgent, AgentConfig config)
    {
        // Wrap with middleware: ChangeTracker first (outermost), then Sandbox enforcement.
        // Ordering: ChangeTracker wraps first so it always observes the final result —
        // including [DENIED] responses from the sandbox — making every tool attempt auditable.
        AIAgent agent = baseAgent;

        // Inside ChangeTracker, so a write the guard refused is logged with the guard's error.
        if (artifactGuard is not null)
            agent = artifactGuard.WrapAgent(agent);

        if (changeTracker is not null)
            agent = changeTracker.WrapAgent(agent, config.Name);

        if (!string.IsNullOrEmpty(securityConfig?.FileSystemSandboxPath))
        {
            var ring = governanceKernel?.Rings?.ComputeRing(config.TrustScore) ?? ExecutionRing.Ring2;
            agent = new SandboxEnforcementFilter(
                    securityConfig.FileSystemSandboxPath,
                    governanceKernel?.InjectionDetector,
                    ring,
                    securityConfig.ChangeEnvelope,
                    securityConfig.FileSystemPermissions,
                    artifactWriters,
                    config.Plugins)
                .WrapAgent(agent);
        }

        return agent;
    }

    // Number of adaptive-trim stages before giving up and propagating the exception.
    // Stage 1: truncate all tool results to 4 000 chars (~1 000 tokens each)
    // Stage 2: truncate to 500 chars — still useful for agent reasoning
    // Stage 3: drop all tool messages entirely (text-only nuclear option)
    private const int AdaptiveContextTrimMaxRetries = 3;

    // Produces a trimmed copy of messages for the given retry stage.
    internal static UsageDetails? MergeUsage(ChatResponseUpdate update, UsageDetails? merged)
    {
        foreach (var details in update.Contents.OfType<UsageContent>().Select(u => u.Details))
        {
            merged ??= new UsageDetails();
            merged.InputTokenCount  = details.InputTokenCount  ?? merged.InputTokenCount;
            merged.OutputTokenCount = details.OutputTokenCount ?? merged.OutputTokenCount;
            merged.TotalTokenCount  = details.TotalTokenCount  ?? merged.TotalTokenCount;
            foreach (var (key, value) in details.AdditionalCounts ?? [])
                (merged.AdditionalCounts ??= new())[key] = value;
        }
        return merged;
    }

    /// <summary>
    /// The model_response event: the request's token counts, how much of it the provider's cache served or newly
    /// stored, and where it first differed from the request before it (null when it resent that one whole).
    /// </summary>
    internal static object ModelResponsePayload(
        string? model, ChatFinishReason? finishReason, UsageDetails? usage, int callSeq, RequestChange change, int attempt = 0,
        string? run = null) => new
    {
        model,
        finish_reason          = finishReason?.Value,
        input_tokens           = usage?.InputTokenCount,
        output_tokens          = usage?.OutputTokenCount,
        prompt_tokens          = usage is null ? (long?)null : usage.PromptTokens(),
        cached_input_tokens    = usage is null ? (long?)null : usage.CacheReadTokens(),
        cache_write_tokens     = usage is null ? (long?)null : usage.CacheWriteTokens(),
        prefix_changed_at      = change.ChangedAt,
        prefix_change_cause    = change.Cause,
        tools_changed          = change.ToolsChanged,
        previous_message_count = change.PreviousCount,
        attempt,
        run,
        call_seq               = callSeq,
    };

    internal static List<ChatMessage> AdaptiveTrimMessages(
        IReadOnlyList<ChatMessage> messages,
        int stage)
    {
        int maxResultChars = stage switch
        {
            1 => 4_000,
            2 =>   500,
            _ =>     0, // stage 3+: nuclear — drop all tool content
        };

        return maxResultChars > 0
            ? TrimToolResultsToChars(messages, maxResultChars)
            : DropAllToolContent(messages);
    }

    // Truncates FunctionResultContent strings in ChatRole.Tool messages.
    // Consumed read_file results (where a later write/patch targeted the same path) are capped
    // at ConsumedReadCapChars regardless of maxChars — their content is stale anyway.
    // All other results are capped at maxChars.
    private const int ConsumedReadCapChars = 500;

    private static List<ChatMessage> TrimToolResultsToChars(
        IReadOnlyList<ChatMessage> messages,
        int maxChars)
    {
        if (!messages.Any(m => m.Role == ChatRole.Tool))
            return messages as List<ChatMessage> ?? messages.ToList();

        var consumedReadIds = ContextWindowFilter.BuildConsumedReadCallIds(messages);

        var result = new List<ChatMessage>(messages.Count);
        foreach (var msg in messages)
        {
            if (msg.Role != ChatRole.Tool) { result.Add(msg); continue; }

            bool changed = false;
            var newContents = new List<AIContent>(msg.Contents.Count);
            foreach (var content in msg.Contents)
            {
                // ToStringOrDefault (not AsStringOrNull) deliberately — this stage's original
                // fix (see AdaptiveTrimMessagesTests) covers *any* non-string result via
                // ToString(), not just JsON string elements, so a structured/non-string result
                // still gets truncated for budget purposes rather than skipped.
                if (content is FunctionResultContent fr && ToolResultText.ToStringOrDefault(fr.Result) is { Length: > 0 } s)
                {
                    string? replacement = null;

                    if (consumedReadIds.Contains(fr.CallId ?? string.Empty) &&
                        s.Length > ConsumedReadCapChars)
                    {
                        replacement = s[..ConsumedReadCapChars] +
                            ElisionMarkers.ConsumedReadTail(s.Length - ConsumedReadCapChars);
                    }
                    else if (s.Length > maxChars)
                    {
                        replacement = s[..maxChars] +
                            $"\n[...context-trimmed — {s.Length - maxChars:N0} chars removed to fit model limit...]";
                    }

                    if (replacement is not null)
                    {
                        newContents.Add(new FunctionResultContent(fr.CallId!, replacement));
                        changed = true;
                    }
                    else
                    {
                        newContents.Add(content);
                    }
                }
                else
                {
                    newContents.Add(content);
                }
            }
            result.Add(changed ? new ChatMessage(ChatRole.Tool, newContents) : msg);
        }
        return result;
    }

    // Drops all ChatRole.Tool messages and strips FunctionCallContent from assistant messages.
    // Equivalent to ContextWindowConfig.TextOnly filtering — structurally valid for all providers.
    private static List<ChatMessage> DropAllToolContent(IReadOnlyList<ChatMessage> messages)
    {
        var result = new List<ChatMessage>(messages.Count);
        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.Tool) continue;

            if (msg.Role == ChatRole.Assistant)
            {
                var textContents = msg.Contents
                    .OfType<TextContent>()
                    .Where(t => !string.IsNullOrEmpty(t.Text))
                    .ToList<AIContent>();
                if (textContents.Count > 0)
                    result.Add(new ChatMessage(ChatRole.Assistant, textContents) { AuthorName = msg.AuthorName });
                continue;
            }

            result.Add(msg);
        }
        return result;
    }

    // Returns true when the exception should trigger an adaptive-trim retry.
    // Covers both our own pre-flight throws and provider-level ContextExceeded signals.
    /// <summary>A request refused because of an image in it: a client error whose message names images.</summary>
    internal static bool IsImageRejection(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var status = ProviderErrorClassifier.TryGetStatus(e);
            var namesImages = e.Message.Contains("image", StringComparison.OrdinalIgnoreCase)
                           || e.Message.Contains("vision", StringComparison.OrdinalIgnoreCase)
                           || e.Message.Contains("multimodal", StringComparison.OrdinalIgnoreCase);
            if (namesImages && status is null or (>= 400 and < 500 and not 401 and not 403 and not 408 and not 429))
                return true;
        }
        return false;
    }

    private static bool IsContextLimitException(Exception ex) =>
        ProviderErrorClassifier.Classify(ex) == FailoverReason.ContextExceeded ||
        (ex is InvalidOperationException &&
         (ex.Message.Contains("Context budget exceeded",   StringComparison.OrdinalIgnoreCase) ||
          ex.Message.Contains("Estimated request payload", StringComparison.OrdinalIgnoreCase)));

    // Proactively trims messages before streaming when explicit limits are configured.
    // Without limits we have no target and skip trimming entirely — the caller sees the error.
    private static IEnumerable<ChatMessage> ProactivelyTrimIfNeeded(
        string agentName,
        IEnumerable<ChatMessage> messages,
        int maxContextChars,
        long maxPayloadBytes,
        int toolSchemaChars,
        ILogger? logger = null)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();

        for (int stage = 0; stage <= AdaptiveContextTrimMaxRetries; stage++)
        {
            IReadOnlyList<ChatMessage> ctx = stage == 0
                ? list
                : AdaptiveTrimMessages(list, stage);

            int msgChars   = ctx.Sum(m => m.Contents.Sum(AgentContextCompactionFilters.EstimateContentChars));
            int totalChars = msgChars + toolSchemaChars;

            bool contextOk = maxContextChars == 0 || totalChars <= maxContextChars;
            bool payloadOk = maxPayloadBytes  == 0 || (long)(totalChars * 1.2) + 2048 <= maxPayloadBytes;

            if (contextOk && payloadOk) return ctx;

            if (stage < AdaptiveContextTrimMaxRetries)
                logger?.LogWarning(
                    "[context-trim] {Agent} streaming pre-trim stage {Stage}: ~{Tokens:N0} tokens — reducing tool results",
                    agentName, stage + 1, TokenEstimator.EstimateTokens(totalChars));
        }

        return DropAllToolContent(list);
    }

    /// <summary>
    /// Builds the payload for an <c>inner_call_context</c> event — a per-inner-API-call
    /// snapshot of the message list after all trimming. Emitted before every
    /// <c>inner.GetResponseAsync</c> call so growth across rounds is directly observable.
    /// </summary>
    private static object BuildInnerCallContextPayload(
        IReadOnlyList<ChatMessage> messages, int toolSchemaChars, int seq, double calibration)
    {
        int userMsgs = 0, assistantMsgs = 0, toolMsgs = 0;
        int textChars = 0, reasoningTextChars = 0, reasoningProtectedDataChars = 0;
        int fnCallArgChars = 0, fnResultChars = 0;
        int protectedDataBlobs = 0;

        foreach (var msg in messages)
        {
            if      (msg.Role == ChatRole.User)      userMsgs++;
            else if (msg.Role == ChatRole.Assistant) assistantMsgs++;
            else if (msg.Role == ChatRole.Tool)      toolMsgs++;

            foreach (var content in msg.Contents)
            {
                switch (content)
                {
                    case TextContent tc:
                        textChars += tc.Text?.Length ?? 0;
                        break;
                    case TextReasoningContent trc:
                        reasoningTextChars += trc.Text?.Length ?? 0;
                        var pdLen = trc.ProtectedData?.Length ?? 0;
                        reasoningProtectedDataChars += pdLen;
                        if (pdLen > 0) protectedDataBlobs++;
                        break;
                    case FunctionCallContent fc:
                        fnCallArgChars += fc.Arguments?.Values.Sum(v =>
                            v is System.Text.Json.JsonElement je
                                ? je.GetRawText().Length
                                : v?.ToString()?.Length ?? 0) ?? 0;
                        break;
                    case FunctionResultContent fr:
                        fnResultChars += ToolResultText.ToStringOrDefault(fr.Result).Length;
                        break;
                }
            }
        }

        int contentTotal = textChars + reasoningTextChars + reasoningProtectedDataChars
                         + fnCallArgChars + fnResultChars;
        int grandTotal   = contentTotal + toolSchemaChars;

        return new
        {
            seq,
            msg_counts = new { user = userMsgs, assistant = assistantMsgs, tool = toolMsgs },
            content_chars = new
            {
                text                       = textChars,
                reasoning_text             = reasoningTextChars,
                reasoning_protected_data   = reasoningProtectedDataChars,
                fn_call_args               = fnCallArgChars,
                fn_results                 = fnResultChars,
                content_total              = contentTotal,
                tool_schema_est            = toolSchemaChars,
                grand_total                = grandTotal,
            },
            protected_data_blobs = protectedDataBlobs,
            est_tokens           = TokenEstimator.EstimateTokens(grandTotal),
            // Provider tokens per estimated token on the previous request; the in-turn budgets were divided by it.
            calibration,
        };
    }

    /// <summary>The request with each result the person dropped replaced by a note; the same every time, so it breaks the cache once.</summary>
    internal static IReadOnlyList<ChatMessage> WithoutDropped(IReadOnlyList<ChatMessage> messages, fuseraft.Infrastructure.Context.ContextPins pins)
    {
        List<ChatMessage>? rewritten = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (!message.Contents.Any(c => c is FunctionResultContent r && pins.IsDropped(r.CallId)))
            {
                rewritten?.Add(message);
                continue;
            }
            rewritten ??= [.. messages.Take(i)];
            var copy = message.Clone();
            copy.Contents = [.. message.Contents.Select(c => c is FunctionResultContent r && pins.IsDropped(r.CallId)
                ? new FunctionResultContent(r.CallId, fuseraft.Infrastructure.Context.ContextPins.DroppedNote)
                : c)];
            rewritten.Add(copy);
        }
        return rewritten ?? messages;
    }

    /// <summary>
    /// Sends a tool's text result as plain text. A tool's string comes back from <c>InvokeAsync</c> as a JSON string
    /// element, and providers serialize anything that isn't a .NET string, so the model got <c>"import os\n…"</c>:
    /// escaped code, measured at 12–14% more tokens on xAI. Results that are real JSON objects are left as they are.
    /// </summary>
    internal static IEnumerable<ChatMessage> WithPlainTextToolResults(IEnumerable<ChatMessage> messages)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        List<ChatMessage>? rewritten = null;
        for (var i = 0; i < list.Count; i++)
        {
            var message = list[i];
            if (!message.Contents.Any(IsJsonStringResult))
            {
                rewritten?.Add(message);
                continue;
            }

            rewritten ??= [.. list.Take(i)];
            var copy = message.Clone();
            copy.Contents = [.. message.Contents.Select(c => c is FunctionResultContent fr && IsJsonStringResult(fr)
                ? new FunctionResultContent(fr.CallId, ((System.Text.Json.JsonElement)fr.Result!).GetString())
                {
                    Exception            = fr.Exception,
                    AdditionalProperties = fr.AdditionalProperties,
                    RawRepresentation    = fr.RawRepresentation,
                }
                : c)];
            rewritten.Add(copy);
        }
        return rewritten ?? list;

        static bool IsJsonStringResult(AIContent c) =>
            c is FunctionResultContent { Result: System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } };
    }

    /// <summary>
    /// Estimates the token count of <paramref name="messages"/> (plus tool schema overhead)
    /// using a conservative 4-chars-per-token ratio and throws if it exceeds
    /// <paramref name="maxChars"/>. Runs before every inner LLM call so the provider never
    /// sees an oversized request.
    /// </summary>
    private static void EnforceContextBudget(
        string agentName,
        IEnumerable<ChatMessage> messages,
        int maxChars,
        int toolSchemaChars = 0)
    {
        int msgChars = 0;
        foreach (var msg in messages)
            foreach (var content in msg.Contents)
                msgChars += AgentContextCompactionFilters.EstimateContentChars(content);

        var totalChars = msgChars + toolSchemaChars;
        if (totalChars <= maxChars) return;

        var estimated     = TokenEstimator.EstimateTokens(totalChars);
        var schemaTokens  = TokenEstimator.EstimateTokens(toolSchemaChars);
        var limit         = TokenEstimator.EstimateTokens(maxChars);
        throw new InvalidOperationException(
            $"[{agentName}] Context budget exceeded: ~{estimated:N0} estimated tokens in this " +
            $"request (includes ~{schemaTokens:N0} tool-schema tokens; MaxContextTokens limit: {limit:N0}). " +
            $"Reduce file read scope, lower ReadFileSizeLimit, or raise MaxContextTokens if the model " +
            $"supports a larger context window.");
    }

    /// <summary>
    /// Estimates the serialized JSON payload size for the outgoing request and throws if it
    /// exceeds <paramref name="maxBytes"/>. Prevents HTTP 413 errors from upstream proxies
    /// (e.g. nginx <c>client_max_body_size</c>) before the round-trip is attempted.
    ///
    /// <para>Estimate: content chars × 1.2 (JSON escaping/structure overhead) + tool schema
    /// chars × 1.1 + 2 KB base overhead for request envelope fields.</para>
    /// </summary>
    private static void EnforcePayloadLimit(
        string agentName,
        IEnumerable<ChatMessage> messages,
        int toolSchemaChars,
        long maxBytes)
    {
        int msgChars = 0;
        foreach (var msg in messages)
            foreach (var content in msg.Contents)
                msgChars += AgentContextCompactionFilters.EstimateContentChars(content);

        long estimatedBytes = (long)(msgChars * 1.2) + (long)(toolSchemaChars * 1.1) + 2048;
        if (estimatedBytes <= maxBytes) return;

        throw new InvalidOperationException(
            $"[{agentName}] Estimated request payload ({estimatedBytes / 1024:N0} KB) would exceed " +
            $"MaxPayloadBytes ({maxBytes / 1024:N0} KB). Reduce context size, lower MaxToolResultChars, " +
            $"or increase MaxPayloadBytes if the proxy allows larger bodies.");
    }

    /// <summary>
    /// Estimates the character footprint of all tool schemas passed with this agent's
    /// requests. Computed once at agent build time — tools are fixed for an agent's lifetime.
    /// Uses <c>JsonSchema.GetRawText()</c> for accuracy, matching how the REPL estimates
    /// tool token usage.
    /// </summary>
    public static int EstimateToolSchemaChars(IList<AITool>? tools)
    {
        if (tools is null || tools.Count == 0) return 0;
        int total = 0;
        foreach (var tool in tools)
        {
            if (tool is not AIFunction fn) continue;
            total += fn.Name?.Length ?? 0;
            total += fn.Description?.Length ?? 0;
            try { total += fn.JsonSchema.GetRawText().Length; }
            catch { total += 200; } // fallback if schema serialization fails
        }
        // Add per-tool structural overhead (field names, brackets, quotes).
        total += tools.Count * 50;
        return total;
    }

    /// <summary>
    /// Returns true when the most recently completed tool-call batch (the last assistant
    /// message before the current middleware re-entry) contains a <c>handoff</c> call.
    /// Scans backward, skipping <see cref="ChatRole.Tool"/> result messages, and stops at
    /// the first non-tool role to avoid matching handoff calls from earlier turns.
    /// </summary>
    private static bool HandoffWasInvoked(IEnumerable<ChatMessage> messages)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var msg = list[i];
            if (msg.Role == ChatRole.Tool) continue;
            if (msg.Role == ChatRole.Assistant)
                return msg.Contents.OfType<FunctionCallContent>()
                    .Any(fc => string.Equals(fc.Name, HandoffPlugin.FunctionName,
                        StringComparison.OrdinalIgnoreCase));
            break; // User message = turn boundary; no handoff in this batch.
        }
        return false;
    }

    /// <summary>Whether a provider refused the forced tool choice a request asked for, rather than the request as a whole.</summary>
    internal static bool IsToolChoiceRejection(Exception ex) =>
        ex is not OperationCanceledException &&
        $"{ex.Message} {ex.InnerException?.Message}".Contains("tool_choice", StringComparison.OrdinalIgnoreCase);

    private static bool IsForcedToolChoiceRejection(ChatOptions? options, Exception ex) =>
        options?.ToolMode is RequiredChatToolMode && IsToolChoiceRejection(ex);

    /// <summary>Output cap an orchestration agent gets when its model sets no <c>maxTokens</c>.</summary>
    // Without one a model can repeat itself to its full output limit: grok's is 128K tokens, about
    // 20 minutes of a turn nobody can use. Normal replies, tool calls included, stay far below this.
    public const int DefaultMaxOutputTokens = 32_000;

    internal static bool IsDefaultOutputCapRejection(ChatOptions? options, Exception ex)
    {
        if (options?.MaxOutputTokens != DefaultMaxOutputTokens || ex is OperationCanceledException) return false;
        var text = $"{ex.Message} {ex.InnerException?.Message}";
        return text.Contains("max_tokens", StringComparison.OrdinalIgnoreCase)
            || text.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase)
            || text.Contains("max_output_tokens", StringComparison.OrdinalIgnoreCase)
            || text.Contains("maxOutputTokens", StringComparison.OrdinalIgnoreCase);
    }

    private static ChatOptions? Uncapped(ChatOptions? options)
    {
        if (options?.MaxOutputTokens != DefaultMaxOutputTokens) return options;
        var uncapped = options.Clone();
        uncapped.MaxOutputTokens = null;
        return uncapped;
    }

    private static ChatOptions? Unforced(ChatOptions? options)
    {
        if (options?.ToolMode is not RequiredChatToolMode) return options;
        var auto = options.Clone();
        auto.ToolMode = ChatToolMode.Auto;
        return auto;
    }

    internal static ChatOptions MergeOptions(
        IEnumerable<ChatMessage> messages,
        ChatOptions? request,
        ChatOptions defaults,
        bool endsWithHandoff = false)
    {
        // ToolMode (e.g. RequireAny) must only fire on the *first* LLM call of a turn —
        // i.e. before any tool has been invoked. Once the context contains a tool-result
        // message the agent is already inside the tool loop, and forcing RequireAny again
        // would prevent it from ever emitting a final text response.
        // This mirrors SK's FunctionChoice.Required semantics.
        // An agent whose turn ends with the handoff tool needs no final text response (the loop stops at the handoff),
        // so it keeps one ToolMode for the whole turn: a tool_choice that changes mid-turn costs the provider's cache
        // of the messages on the next request.
        var lastRole = messages.LastOrDefault()?.Role;
        var effectiveToolMode = lastRole == ChatRole.Tool && !endsWithHandoff ? null : defaults.ToolMode;

        // Tools: prefer what the caller supplied; fall back to the agent's own list stored
        // in defaults. This ensures the tools array is always present in the request when
        // the agent has plugins registered, even if the inner FunctionInvokingChatClient
        // does not populate ChatOptions.Tools itself.
        var mergedTools = request?.Tools ?? defaults.Tools;

        // Only set ToolMode when there are tools to use. Sending tool_choice without a
        // tools array causes Bedrock (via LiteLLM) to reject the request with HTTP 400.
        var mergedToolMode = mergedTools?.Count > 0
            ? (request?.ToolMode ?? effectiveToolMode)
            : null;

        var merged = new ChatOptions
        {
            Temperature     = request?.Temperature     ?? defaults.Temperature,
            MaxOutputTokens = request?.MaxOutputTokens ?? defaults.MaxOutputTokens,
            TopP            = request?.TopP,
            StopSequences   = request?.StopSequences,
            Tools           = mergedTools,
            ToolMode        = mergedToolMode,
        };
        return merged;
    }

    public static ChatOptions? BuildChatOptions(AgentConfig config, ModelConfig resolved, List<AIFunction> tools)
    {
        ChatToolMode toolMode = config.FunctionChoice.ToLowerInvariant() switch
        {
            "required" => ChatToolMode.RequireAny,
            "none"     => ChatToolMode.None,
            _          => ChatToolMode.Auto,
        };

        bool hasToolMode    = toolMode != ChatToolMode.Auto;
        bool hasTemperature = resolved.Temperature is not null;
        bool hasTools       = tools.Count > 0;

        var options = new ChatOptions { MaxOutputTokens = resolved.MaxTokens > 0 ? resolved.MaxTokens : DefaultMaxOutputTokens };

        if (hasTools)
            options.Tools = tools.Cast<AITool>().ToList();

        if (hasTemperature)
            options.Temperature = (float)resolved.Temperature!.Value;

        if (hasToolMode)
            options.ToolMode = toolMode;

        return options;
    }
}
