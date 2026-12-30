using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Spectre.Console;
using fuseraft.Core;
using fuseraft.Core.Models;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.KeyStore;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// Shared construction helpers used by both ReplCommand (startup) and
/// ReplCommands (/provider setup). Decouples command handlers from the
/// bootstrap entry point.
/// </summary>
internal static class ReplFactory
{
    /// <param name="connection">This session's <c>--provider</c>/<c>--endpoint</c>, which win over the config's.</param>
    internal static ModelConfig BuildModelConfig(string modelId, UserConfig? userCfg, string? reasoningEffort = null,
        ConnectionOverride? connection = null) =>
        BuildModelConfigCore(modelId, userCfg, reasoningEffort ?? NullIfBlank(userCfg?.ReasoningEffort), connection);

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static ModelConfig BuildModelConfigCore(string modelId, UserConfig? userCfg, string? reasoningEffort,
        ConnectionOverride? connection) =>
        // The config names xAI's own API, which can't serve --model claude-…: that model goes to its own vendor, with its own key.
        connection is null && userCfg is not null && MovesVendor(userCfg, modelId)
            ? new() { ModelId = modelId, ReasoningEffort = reasoningEffort }
            : new()
        {
            ModelId         = modelId,
            // Overriding one of the pair drops the config's other half, which belonged to a different connection:
            // the config's xAI endpoint must not be called as --provider anthropic.
            Endpoint        = connection is null ? userCfg?.Endpoint ?? string.Empty : connection.Endpoint ?? string.Empty,
            ApiKey          = userCfg?.ApiKey   ?? string.Empty,
            ApiKeyOrigin    = userCfg?.ApiKeyOrigin ?? string.Empty,
            // provider.apiKeyEnvVar names the config's connection's key, so it goes with that connection only.
            ApiKeyEnvVar    = connection is null ? userCfg?.ApiKeyEnvVar ?? string.Empty : string.Empty,
            Provider        = connection is null ? userCfg?.Provider ?? string.Empty : connection.Provider ?? string.Empty,
            ReasoningEffort = reasoningEffort,
        };

    /// <summary>
    /// Whether <paramref name="modelId"/> belongs to another vendor than the vendor API <paramref name="userCfg"/> names. A key a host
    /// injected stays on the host's server, so its session never moves.
    /// </summary>
    internal static bool MovesVendor(UserConfig userCfg, string modelId) =>
        !(userCfg.ApiKey.Length > 0 && string.IsNullOrEmpty(userCfg.ApiKeyOrigin))
        && ChatClientFactory.OtherVendorEndpoint(ChatClientFactory.EndpointFor(userCfg.ModelId, userCfg.Provider, userCfg.Endpoint), modelId) is not null;

    /// <summary>
    /// The config for moving a session to <paramref name="modelId"/> (<c>/model</c>, <c>/switch</c>). A session whose connection was
    /// named stays on it with its key: an endpoint or provider set in the config or by a host (--endpoint, --provider), or a key a
    /// host injected without saying whose server it's for. That's the server /models lists, and a gateway lists other vendors'
    /// models too. A session moves to the new model's provider, with that provider's own key (its keychain entry or variable),
    /// never the current one, when its connection came from its model's name, or when it names a vendor's own API (api.x.ai)
    /// and the new model is another vendor's, which that API can't serve.
    /// </summary>
    internal static async Task<ModelConfig> SwitchModelConfigAsync(ChatClientFactory factory, IApiKeyStore? keyStore,
        ModelConfig current, string modelId, string? reasoningEffort)
    {
        var next = current with { ModelId = modelId, ReasoningEffort = reasoningEffort };
        var injected = !string.IsNullOrEmpty(current.ApiKey) && string.IsNullOrEmpty(current.ApiKeyOrigin);
        var named = !string.IsNullOrEmpty(current.Endpoint) || !string.IsNullOrEmpty(current.Provider) || injected;
        if (named && !injected && ChatClientFactory.OtherVendorEndpoint(factory.EndpointOf(current), modelId) is not null)
            named = false;
        if (named)
            return string.IsNullOrEmpty(current.Endpoint) ? next with { Endpoint = factory.EndpointOf(current) } : next;

        var currentEndpoint = factory.EndpointOf(current);
        var newEndpoint     = ChatClientFactory.EndpointFor(modelId, string.Empty, string.Empty);
        if (ProviderKeys.Origin(newEndpoint) == ProviderKeys.Origin(currentEndpoint)) return next;
        // A name that doesn't say its provider stays on the current server, which it can't be found from.
        if (newEndpoint.Length == 0)
            return currentEndpoint.Length == 0 ? next : next with { Endpoint = currentEndpoint };

        string? key = null;
        if (keyStore is not null)
            try { key = await ProviderKeys.RetrieveAsync(keyStore, newEndpoint); }
            catch (KeyStoreUnavailableException) { }
        return next with
        {
            Provider     = string.Empty,
            Endpoint     = string.Empty,
            ApiKey       = key ?? string.Empty,
            ApiKeyOrigin = key is null ? string.Empty : ProviderKeys.Origin(newEndpoint),
            ApiKeyEnvVar = string.Empty,
        };
    }

    /// <summary>Resolves the model for a REPL side-call (<c>memory.model</c>, <c>subagent.model</c>) that may not run on the main chat model.</summary>
    // An explicit endpoint makes the connection custom and reuses the main provider's key unless another is named.
    // Otherwise the ID prefix picks the provider, and an ID it doesn't recognize rides the main connection
    // instead of failing — a gateway serving models under names of its own.
    internal static ModelConfig ResolveOverrideModel(
        ChatClientFactory factory, ModelConfig main, string modelId,
        string? provider, string? endpoint, string? apiKeyEnvVar)
    {
        static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        provider    = Clean(provider);
        endpoint    = Clean(endpoint);
        apiKeyEnvVar = Clean(apiKeyEnvVar);

        var seed = new ModelConfig
        {
            ModelId      = modelId,
            Provider     = provider     ?? string.Empty,
            Endpoint     = endpoint     ?? string.Empty,
            ApiKeyEnvVar = apiKeyEnvVar ?? string.Empty,
        };

        if (endpoint is not null)
        {
            if (apiKeyEnvVar is null) seed = seed with { ApiKey = main.ApiKey, ApiKeyEnvVar = main.ApiKeyEnvVar };
            if (provider is null)     seed = seed with { Provider = main.Provider };
            return factory.Resolve(seed);
        }

        try
        {
            return factory.Resolve(seed);
        }
        catch (InvalidOperationException)
        {
            return main with
            {
                ModelId         = modelId,
                ReasoningEffort = null,
                Provider        = provider ?? main.Provider,
                ApiKeyEnvVar    = apiKeyEnvVar ?? main.ApiKeyEnvVar,
                ApiKey          = apiKeyEnvVar is null ? main.ApiKey : string.Empty,
            };
        }
    }

    /// <summary>
    /// A client for a cheap side call (naming a chat, judging a call against the approval policy): on the
    /// <c>memory.model</c> override when the user set one, otherwise the chat's own model.
    /// </summary>
    internal static IChatClient CreateSideCallClient(ReplSessionContext ctx) => ctx.Factory.Create(MemoryModel(ctx));

    /// <summary>The model for side calls and saving memories: the project's <c>memory.model</c>, the user's, or the chat's.</summary>
    internal static ModelConfig MemoryModel(ReplSessionContext ctx)
    {
        var mem   = ctx.UserCfg?.Memory;
        var model = ctx.ProjectMemoryModel ?? mem?.Model;
        return string.IsNullOrEmpty(model)
            ? ctx.ModelConfig
            : ResolveOverrideModel(ctx.Factory, ctx.ModelConfig, model, mem?.Provider, mem?.Endpoint, mem?.ApiKeyEnvVar);
    }

    // addFunctionInvocation controls whether the FunctionInvokingChatClient middleware is
    // attached. The actual tool list is supplied via ChatOptions at call time — this flag
    // only decides whether the invocation loop exists at all.
    //
    // adaptiveTrimTracker is required (not optional) whenever addFunctionInvocation is true:
    // without it, a provider ContextExceeded rejection has no way to signal ReplTurn that a
    // real /compact is needed afterward, which is exactly the gap that let REPL turns die
    // on context-overflow with no recovery path while `fuseraft run` self-healed (see
    // AgentMiddlewareBuilder.BuildMiddlewareChain and ReplTurn's post-turn ConsumeTrim check).
    internal static IChatClient BuildClient(
        ModelConfig config, ChatClientFactory factory, bool addFunctionInvocation,
        AdaptiveTrimTracker adaptiveTrimTracker, EventEmitter? emitter = null,
        int maxIterations = ReplTurn.ChatIterationLimit,
        IReadOnlyList<AIFunction>? tools = null,
        ReplLimits? limits = null)
    {
        var client = factory.Create(config);
        LearnInputLimit(config, emitter);
        if (addFunctionInvocation)
        {
            var resolved = factory.Resolve(config);

            // Matches AgentFactory's fallback tier for agents with no explicit MaxContextTokens:
            // 0 disables pre-flight budget enforcement and proactive trim entirely (rare for
            // REPL, where users typically type a model ID with no Models-registry alias), but
            // the reactive adaptive-trim retry below fires unconditionally either way — it
            // reacts to the provider's own rejection rather than a configured estimate.
            var maxContextChars = resolved.MaxContextTokens > 0
                ? TokenEstimator.EstimateChars(resolved.MaxContextTokens)
                : 0;

            var agentConfig = new AgentConfig
            {
                Name = ReplAgentName,
                Model = resolved,
                MaxToolCallsPerTurn = maxIterations,
                // The REPL's one agent sees the whole conversation, so its requests can start a compaction summary.
                Isolation = AgentIsolation.Shared,
            };

            // Routes through the same context-trim/adaptive-retry middleware AgentFactory wraps
            // every orchestration agent with. chatOptions is null because the REPL's tool list
            // is supplied per-call via ChatOptions, not fixed at construction like an agent's —
            // toolSchemaChars is instead estimated from the caller's current tool set (whatever
            // is active at the moment this client is (re)built by /tools, /safe-mode, /model,
            // /mcp, etc.) so pre-flight budget checks and the inner_call_context/model_call
            // telemetry account for schema overhead instead of treating it as zero.
            var middleware = new AgentMiddlewareBuilder(
                logger: NullLogger.Instance, changeTracker: null, securityConfig: null,
                governanceKernel: null, adaptiveTrimTracker: adaptiveTrimTracker);
            var toolSchemaChars = AgentMiddlewareBuilder.EstimateToolSchemaChars(
                tools?.Cast<AITool>().ToList());

            // Mirrors AgentFactory's fallback tier (3/4) for orchestration agents with no
            // explicit per-agent/session override: fall back to the model's own context
            // window, or DefaultMaxInTurnChars when that isn't known either (e.g. a
            // manually typed model ID with no Models-registry entry, leaving maxContextChars
            // at 0). Without this, a single oversized tool result — a directory-wide search
            // that returns hundreds of KB, say — rides along unbounded for the rest of the
            // turn instead of being caught by TrimInTurnContext's Phase 2 (which truncates
            // even the most recent trimmable result once the turn is over budget).
            var (maxInTurnChars, triggerChars) = InTurnLimits(maxContextChars, config.ModelId, limits?.ContextBudget);

            client = middleware.BuildMiddlewareChain(
                chatClient: client, config: agentConfig, chatOptions: null,
                maxContextChars: maxContextChars, maxInTurnChars: maxInTurnChars, maxInTurnToolPairs: InTurnToolPairLimit,
                toolSchemaChars: toolSchemaChars, maxPayloadBytes: resolved.MaxPayloadBytes,
                hasHandoff: false, emitter: emitter, triggerChars: triggerChars);

            // Directly under the function-invocation loop, so each of its rounds is counted once —
            // and above the adaptive-trim retry, which re-sends one round rather than starting another.
            client = new ModelCallCountingChatClient(client);

            // Also directly under the loop: what the user sends mid-turn joins the turn after its tool results.
            client = new ReplInterjectingChatClient(client);

            // ReplToolLoopGuard's soft repeated-call nudge only makes sense for free-form turns
            // (isStepRequest: false) — StepIterationLimit (5) already bounds a step turn tightly
            // enough that the extra mechanism isn't worth the complexity there. maxIterations
            // still carries that distinction here (ChatIterationLimit for free-form vs.
            // StepIterationLimit for steps — see ReplTurn.ChatIterationLimit's own comment on
            // why this parameter and that constant can't drift apart). Free-form turns also run
            // read-only calls side by side (ReplToolScheduler).
            var freeForm = maxIterations == ReplTurn.ChatIterationLimit;
            Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>>? functionInvoker =
                freeForm ? new ReplToolLoopGuard(limits, new ReplToolScheduler().InvokeAsync).InvokeAsync : null;
            client = AgentMiddlewareBuilder.BuildEventEmitMiddleware(
                client, agentConfig, skillsProvider: null, functionInvoker, allowConcurrentInvocation: freeForm, ledger: FileLedger.Shared);
        }
        return client;
    }

    // Agent name used for AdaptiveTrimTracker.RecordTrim/ConsumeTrim correlation — the REPL
    // has exactly one agent identity, unlike orchestration's per-config agent names.
    internal const string ReplAgentName = "repl";

    // Matches AgentFactory.DefaultToolPairsWhenBudgeted — keeps at most this many
    // tool-call/result groups in full per inner LLM call within a single REPL turn.
    private const int InTurnToolPairLimit = 12;

    /// <summary>
    /// The in-turn char cap and the size at which older tool results start being elided. With the model's window
    /// known, both are that window. Without it, both follow the REPL's own working budget for the model
    /// (repl.contextBudget, or the family estimate), as compaction and the context warning do. A fixed 200K-char
    /// fallback used to apply here: with grok-4.7 (no registry size, a 150K-token REPL budget) it elided every read but
    /// the last 12 rounds at about 45K tokens, and the model spent its turn reading the same files again.
    /// </summary>
    // Asks the provider for the model's input limit (once a week per model, see ModelLimitStore) before the budgets
    // below are set from it, and logs the budget that results.
    private static void LearnInputLimit(ModelConfig config, EventEmitter? emitter)
    {
        var known = fuseraft.Infrastructure.Storage.ModelLimitStore.Known(config.ModelId) is not null;
        if (fuseraft.Infrastructure.Storage.ModelLimitStore.Learn(config) is not { } limit || known || emitter is null)
            return;
        _ = emitter.EmitAsync(EventTypes.ModelLimit, payload: new
        {
            model        = config.ModelId,
            input_tokens = limit.Tokens,
            source       = limit.Source,
        });
    }

    internal static (int MaxInTurnChars, int TriggerChars) InTurnLimits(int maxContextChars, string? modelId, int? contextBudget)
    {
        if (maxContextChars > 0) return (maxContextChars, maxContextChars);
        var budgetChars = TokenEstimator.EstimateChars(ModelContextWindow.GetBudget(modelId, contextBudget));
        return (budgetChars, budgetChars);
    }

    /// <summary>The model the setup list starts on: the saved one, else the one recommended for this provider, else the first.</summary>
    internal static string DefaultModel(IReadOnlyList<string> available, string endpoint, string? savedModel, string? detectedModel)
    {
        var origin      = fuseraft.Infrastructure.KeyStore.ProviderKeys.Origin(endpoint);
        var recommended = fuseraft.Cli.EnvironmentKey.Recommended
            .Select(r => r.ModelId)
            .FirstOrDefault(m => fuseraft.Infrastructure.KeyStore.ProviderKeys.Origin(
                fuseraft.Infrastructure.Chat.ChatClientFactory.DefaultEndpointFor(m)) == origin);
        return new[] { savedModel, recommended, detectedModel }
            .FirstOrDefault(m => !string.IsNullOrEmpty(m) && available.Contains(m)) ?? available[0];
    }

    internal static async Task<(UserConfig? Config, string? ApiKey, bool SelectedFromList)> RunSetupWizardAsync(
        string? currentModelId, UserConfig? currentCfg)
    {
        AnsiConsole.MarkupLine("[bold]Provider setup[/]");
        AnsiConsole.MarkupLine("[dim]Configure your provider and API key, then pick a model. " +
                               "Picking from a live model list saves immediately; a manually typed " +
                               "model ID is saved after your first successful reply.[/]");
        AnsiConsole.WriteLine();

        var defaultEndpoint = !string.IsNullOrEmpty(currentCfg?.Endpoint)
            ? currentCfg.Endpoint
            : "http://localhost:11434";
        var endpointInput = ReplInput.Ask("[dim]Provider URL[/]", defaultValue: defaultEndpoint);
        if (endpointInput is null) return (null, null, false);
        var endpoint = endpointInput.Trim().TrimEnd('/');

        if (string.IsNullOrWhiteSpace(endpoint))
        {
            AnsiConsole.MarkupLine("[red]✗ Provider URL is required.[/]");
            return (null, null, false);
        }

        bool hasExistingKey = !string.IsNullOrEmpty(currentCfg?.ApiKey);
        var apiKeyInput = ReplInput.Ask("[dim]API Key (leave blank for Ollama)[/]",
            defaultValue: hasExistingKey ? new string('•', 8) : null, secret: true, allowEmpty: true);
        if (apiKeyInput is null) return (null, null, false);

        var apiKey = string.IsNullOrEmpty(apiKeyInput) || apiKeyInput == new string('•', 8)
            ? (currentCfg?.ApiKey ?? string.Empty)
            : apiKeyInput.Trim();

        AnsiConsole.WriteLine();

        string modelId;
        string provider;
        bool selectedFromList;

        var (modelIds, detectedProvider) = await TryFetchModelsAsync(endpoint, apiKey);
        if (modelIds is { Count: > 0 })
        {
            provider = detectedProvider;
            var defaultModel = DefaultModel(modelIds, endpoint, currentCfg?.ModelId, currentModelId);

            var chosen = ReplInput.Select(
                $"[dim]Model[/] [dim]({modelIds.Count} available from {Markup.Escape(endpoint)})[/]",
                [.. modelIds.OrderBy(m => m == defaultModel ? 0 : 1).ThenBy(m => m)]);
            if (chosen is null) return (null, null, false);
            AnsiConsole.MarkupLine($"[dim]Model:[/] {Markup.Escape(chosen)}");
            modelId = chosen;
            selectedFromList = true;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(apiKey) && !LocalEndpoint.IsLocal(endpoint))
            {
                AnsiConsole.MarkupLine("[red]✗ API key is required.[/]");
                return (null, null, false);
            }

            var fallbackDefault = !string.IsNullOrEmpty(currentCfg?.ModelId)
                ? currentCfg.ModelId
                : (currentModelId ?? "claude-sonnet-5-5");
            var modelIdInput = ReplInput.Ask("[dim]Model ID[/]", defaultValue: fallbackDefault);
            if (string.IsNullOrWhiteSpace(modelIdInput))
            {
                AnsiConsole.MarkupLine("[red]✗ Model ID is required.[/]");
                return (null, null, false);
            }
            modelId  = modelIdInput.Trim();
            provider = string.Empty; // let ChatClientFactory.Resolve auto-detect from the model ID
            selectedFromList = false;
        }

        AnsiConsole.WriteLine();

        return (ApplyWizardResult(currentCfg, modelId, endpoint, provider), apiKey, selectedFromList);
    }

    /// <summary>Applies the wizard's provider/model choice to the current config; the result is saved over <c>~/.fuseraft/settings.json</c>, so every other section must survive.</summary>
    // The API-key env var is reset because it named the previous provider's key.
    internal static UserConfig ApplyWizardResult(UserConfig? current, string modelId, string endpoint, string provider)
    {
        var config = current?.Clone() ?? new UserConfig();
        config.ModelId      = modelId;
        config.Endpoint     = endpoint;
        config.Provider     = provider;
        config.ApiKeyEnvVar = string.Empty;
        return config;
    }

    // Tries the OpenAI-compatible /models endpoint first, then Ollama's /api/tags, then
    // Anthropic's native /v1/models — so typing Anthropic's bare endpoint (no /v1) here
    // still lands on the "anthropic" provider and gets prompt caching, not "openai".
    // Returns a null model list (and prints a warning) when nothing responds, so the
    // caller can fall back to manual model-ID entry.
    private static async Task<(List<string>? ModelIds, string Provider)> TryFetchModelsAsync(string endpoint, string apiKey)
    {
        try
        {
            return (await ProviderModelsClient.FetchAsync(endpoint, apiKey, isOllama: false), "openai");
        }
        catch (ProviderConnectException ex)
        {
            // The host/port itself is unreachable — retrying a different path on the same
            // host would fail the same way, so don't bother and don't mask this error.
            ReportFetchFailure(endpoint, ex);
            return (null, "openai");
        }
        catch (Exception firstEx)
        {
            try
            {
                return (await ProviderModelsClient.FetchAsync(endpoint, apiKey, isOllama: true), "ollama");
            }
            catch
            {
                try
                {
                    return (await ProviderModelsClient.FetchAnthropicAsync(endpoint, apiKey), "anthropic");
                }
                catch
                {
                    // Nothing worked — report the /models failure since that's the
                    // standard endpoint; the other two retries were just guesses.
                    ReportFetchFailure(endpoint, firstEx);
                    return (null, "openai");
                }
            }
        }
    }

    private static void ReportFetchFailure(string endpoint, Exception ex)
    {
        AnsiConsole.MarkupLine($"[yellow]⚠ Could not fetch a model list from {Markup.Escape(endpoint)}:[/] [dim]{Markup.Escape(ex.Message)}[/]");
        AnsiConsole.MarkupLine("[dim]You can enter a model ID manually instead.[/]");
        AnsiConsole.WriteLine();
    }
}

/// <summary>A session's <c>--provider</c> and <c>--endpoint</c>: used for every model it talks to, never saved.</summary>
internal sealed record ConnectionOverride(string? Provider, string? Endpoint)
{
    /// <summary>Null when neither flag was given, so the config's connection applies.</summary>
    public static ConnectionOverride? From(string? provider, string? endpoint)
    {
        provider = string.IsNullOrWhiteSpace(provider) ? null : provider.Trim();
        endpoint = string.IsNullOrWhiteSpace(endpoint) ? null : endpoint.Trim();
        return provider is null && endpoint is null ? null : new ConnectionOverride(provider, endpoint);
    }
}
