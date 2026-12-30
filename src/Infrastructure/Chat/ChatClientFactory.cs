using fuseraft.Core;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Anthropic.SDK;
using Azure.AI.OpenAI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OllamaSharp;
using OpenAI;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Http;
using fuseraft.Infrastructure.KeyStore;

namespace fuseraft.Infrastructure.Chat;

/// <summary>
/// Creates configured <see cref="IChatClient"/> instances from <see cref="ModelConfig"/>.
///
/// <para>
/// When <see cref="ModelConfig.Provider"/>, <see cref="ModelConfig.Endpoint"/>, or
/// <see cref="ModelConfig.ApiKeyEnvVar"/> are left empty, <see cref="Resolve"/> fills
/// them in by (1) checking the named model registry supplied at construction time, then
/// (2) pattern-matching <see cref="ModelConfig.ModelId"/> against known provider prefixes.
/// </para>
///
/// <para>Supported providers:</para>
/// <list type="bullet">
///   <item><b>openai</b> — OpenAI and any OpenAI-compatible API (xAI, DeepSeek, OpenRouter, …)</item>
///   <item><b>anthropic</b> — Claude via the native Messages API (required for prompt caching — Anthropic's OpenAI-compatible endpoint doesn't support it)</item>
///   <item><b>azure</b> — Azure OpenAI Service</item>
///   <item><b>google</b> — Google AI Gemini (via OpenAI-compatible endpoint)</item>
///   <item><b>mistral</b> — Mistral AI (via OpenAI-compatible endpoint)</item>
///   <item><b>ollama</b> — local Ollama server (no API key required)</item>
/// </list>
///
/// <para>
/// All chat clients share a single <see cref="HttpClient"/> backed by
/// <see cref="TransientRetryHandler"/> so transient API errors (429, 503, 504) are
/// retried with exponential back-off before surfacing to the orchestration layer.
/// </para>
/// </summary>
public sealed class ChatClientFactory(
    IReadOnlyDictionary<string, ModelConfig>? models = null,
    string? errorLogPath = null,
    EventEmitter? eventEmitter = null,
    ILoggerFactory? loggerFactory = null,
    TransportOptions? transport = null,
    IReadOnlyDictionary<string, ModelPrice>? prices = null) : IDisposable
{
    private readonly TransportOptions _transport = transport ?? TransportOptions.Default;

    // Created together so ReasoningEffortInjectHandler gets a reference to the shared dictionary.
    private static (ConcurrentDictionary<string, string> Efforts, HttpClient Client, HttpMessageHandler Handler) CreateComponents(
        string? errorLogPath, EventEmitter? eventEmitter, ILogger? logger, TransportOptions transport)
    {
        var efforts = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var handler = BuildResilientHandler(errorLogPath, eventEmitter, logger, efforts, transport);
        return (efforts, new HttpClient(new UserAgentHandler(handler)) { Timeout = transport.RequestTimeout }, handler);
    }

    private readonly (ConcurrentDictionary<string, string> Efforts, HttpClient Client, HttpMessageHandler Handler) _components =
        CreateComponents(errorLogPath, eventEmitter, loggerFactory?.CreateLogger<TransientRetryHandler>(),
            transport ?? TransportOptions.Default);

    // OllamaSharp does not dispose an HttpClient it was handed, so the factory owns these.
    private readonly ConcurrentBag<HttpClient> _ollamaClients = [];

    internal IReadOnlyCollection<HttpClient> OllamaHttpClients => _ollamaClients;

    public void Dispose()
    {
        _components.Client.Dispose();
        foreach (var c in _ollamaClients) c.Dispose();
    }

    // Provider presets:
    // Each entry maps a model-ID prefix (lower-cased) to the defaults used when the
    // caller has not explicitly specified Provider / Endpoint / ApiKeyEnvVar.

    private readonly record struct ProviderPreset(
        string Provider, string Endpoint, string ApiKeyEnvVar);

    // Native Anthropic Messages API base — talking to this directly (rather than Anthropic's
    // OpenAI-compatible endpoint) is what makes prompt caching available at all. See
    // AnthropicPromptCachingChatClient for why.
    private const string AnthropicDefaultEndpoint = "https://api.anthropic.com";
    private const string OpenAiEndpoint   = "https://api.openai.com/v1";
    private const string XaiEndpoint      = "https://api.x.ai/v1";
    private const string GoogleEndpoint   = "https://generativelanguage.googleapis.com/v1beta/openai";
    private const string MistralEndpoint  = "https://api.mistral.ai/v1";
    private const string DeepSeekEndpoint = "https://api.deepseek.com/v1";
    private const string OllamaEndpoint   = "http://localhost:11434";

    /// <summary>A provider name's public endpoint, or null for one without a default (azure, a custom server).</summary>
    public static string? DefaultEndpoint(string provider) => provider.Trim().ToLowerInvariant() switch
    {
        "openai"    => OpenAiEndpoint,
        "anthropic" => AnthropicDefaultEndpoint,
        "xai"       => XaiEndpoint,
        "google"    => GoogleEndpoint,
        "mistral"   => MistralEndpoint,
        "deepseek"  => DeepSeekEndpoint,
        "ollama"    => OllamaEndpoint,
        _           => null,
    };

    internal const string LocalServerPlaceholderKey = "no-key";

    // Checked in order — put more-specific prefixes first.
    private static readonly (string Prefix, ProviderPreset Defaults)[] ModelPrefixes =
    [
        ("gpt-",        new("openai",    OpenAiEndpoint,            "OPENAI_API_KEY")),
        ("o1",          new("openai",    OpenAiEndpoint,            "OPENAI_API_KEY")),
        ("o3",          new("openai",    OpenAiEndpoint,            "OPENAI_API_KEY")),
        ("o4",          new("openai",    OpenAiEndpoint,            "OPENAI_API_KEY")),
        ("grok-",       new("openai",    XaiEndpoint,               "XAI_API_KEY")),
        ("claude-",     new("anthropic", AnthropicDefaultEndpoint,  "ANTHROPIC_API_KEY")),
        ("gemini-",     new("google",    GoogleEndpoint,            "GOOGLE_AI_API_KEY")),
        ("learnlm-",    new("google",    GoogleEndpoint,            "GOOGLE_AI_API_KEY")),
        ("mistral-",    new("mistral",   MistralEndpoint,           "MISTRAL_API_KEY")),
        ("mixtral-",    new("mistral",   MistralEndpoint,           "MISTRAL_API_KEY")),
        ("codestral-",  new("mistral",   MistralEndpoint,           "MISTRAL_API_KEY")),
        ("pixtral-",    new("mistral",   MistralEndpoint,           "MISTRAL_API_KEY")),
        ("deepseek-",   new("openai",    DeepSeekEndpoint,          "DEEPSEEK_API_KEY")),
        ("llama",       new("ollama",    OllamaEndpoint,            "")),
        ("phi",         new("ollama",    OllamaEndpoint,            "")),
        ("qwen",        new("ollama",    OllamaEndpoint,            "")),
        ("gemma",       new("ollama",    OllamaEndpoint,            "")),
        ("codellama",   new("ollama",    OllamaEndpoint,            "")),
        ("smollm",      new("ollama",    OllamaEndpoint,            "")),
    ];

    // Public API

    /// <summary>
    /// Returns a fully-resolved copy of <paramref name="config"/> with all empty fields
    /// filled in from the model registry or provider auto-detection.
    /// </summary>
    public ModelConfig Resolve(ModelConfig config)
    {
        // 1. Registry lookup — replace with alias config, then fall through so any
        //    fields still empty on the alias get filled in by auto-detection below.
        if (models?.TryGetValue(config.ModelId, out var alias) == true)
        {
            var registryKey = config.ModelId;
            // Per-agent Temperature / MaxTokens / ReasoningEffort always override the alias values.
            config = alias with
            {
                Temperature     = config.Temperature ?? alias.Temperature,
                MaxTokens       = config.MaxTokens > 0 ? config.MaxTokens : alias.MaxTokens,
                ReasoningEffort = config.ReasoningEffort ?? alias.ReasoningEffort,
            };
            // When an alias omits ModelId the user intends the registry key itself
            // to be the model name sent to the provider (e.g. a custom server that
            // knows the model by the same string the user uses in their config).
            if (string.IsNullOrEmpty(config.ModelId))
                config = config with { ModelId = registryKey };
        }

        // 2. Short-circuit — all connection fields already set.
        if (!string.IsNullOrEmpty(config.Provider)
            && !string.IsNullOrEmpty(config.Endpoint)
            && (!string.IsNullOrEmpty(config.ApiKeyEnvVar) || !string.IsNullOrEmpty(config.ApiKey)))
            return config;

        // 2b. Explicit endpoint + any form of auth (literal key or env-var reference).
        // Skip auto-detection and treat as OpenAI-compatible — the user supplied all necessary
        // connection info and auto-detection would only misidentify unusual model ID formats
        // (e.g. AWS Bedrock "anthropic.claude-...:0" being wrongly treated as an Ollama tag).
        if (!string.IsNullOrEmpty(config.Endpoint)
            && (!string.IsNullOrEmpty(config.ApiKey) || !string.IsNullOrEmpty(config.ApiKeyEnvVar)))
            return config with { Provider = string.IsNullOrEmpty(config.Provider) ? "openai" : config.Provider };

        // Ollama tag format: "modelname:tag" where the tag contains at least one letter
        // (e.g. "llama3:latest", "phi3:3.8b"). Purely numeric suffixes like ":0" or ":1"
        // are AWS Bedrock version specifiers, not Ollama tags.
        bool isOllamaTag = config.ModelId.Contains(':')
                           && !config.ModelId.Contains("://")
                           && HasOllamaStyleTag(config.ModelId);

        ProviderPreset? detected = isOllamaTag
            ? new ProviderPreset("ollama", OllamaEndpoint, "")
            : DetectFromPrefix(config.ModelId);

        if (detected is null)
        {
            // A custom Endpoint is an unambiguous signal that the caller knows which
            // provider to use — treat as OpenAI-compatible and skip the prefix check.
            // This covers non-standard model IDs (e.g. AWS Bedrock "anthropic.claude-...:0",
            // Open WebUI deployments) where the endpoint is set via global config or inline.
            if (!string.IsNullOrEmpty(config.Endpoint))
                return config with { Provider = string.IsNullOrEmpty(config.Provider) ? "openai" : config.Provider };

            // No endpoint and no detectable prefix — fail fast with a helpful message
            // rather than a cryptic missing-env-var error later.
            if (string.IsNullOrEmpty(config.Provider))
                throw new InvalidOperationException(
                    $"Cannot determine the LLM provider for model '{config.ModelId}'. " +
                    $"Specify 'Provider', 'Endpoint', and 'ApiKeyEnvVar' explicitly, " +
                    $"or add the model to the 'Models' registry in orchestration.yaml.");

            return config;
        }

        var preset   = detected.Value;
        var endpoint = string.IsNullOrEmpty(config.Endpoint) ? preset.Endpoint : config.Endpoint;
        // A preset's variable holds that provider's key, so it goes only to that provider's server: a claude-
        // model behind a gateway must not send ANTHROPIC_API_KEY to the gateway.
        var keyVar = !string.IsNullOrEmpty(config.ApiKeyEnvVar) ? config.ApiKeyEnvVar
            : ProviderKeys.Origin(endpoint) == ProviderKeys.Origin(preset.Endpoint) ? preset.ApiKeyEnvVar
            : string.Empty;
        return config with
        {
            Provider     = string.IsNullOrEmpty(config.Provider) ? preset.Provider : config.Provider,
            Endpoint     = endpoint,
            ApiKeyEnvVar = keyVar,
        };
    }

    /// <summary>
    /// Builds an <see cref="IChatClient"/> from the supplied model config.
    /// Any empty fields are resolved first via <see cref="Resolve"/>.
    /// When multiple API keys are configured (via <c>ApiKeys</c> / <c>ApiKeyEnvVars</c>),
    /// returns a <see cref="KeyPoolChatClient"/> that rotates keys on 429.
    /// </summary>
    public IChatClient Create(ModelConfig config)
    {
        (config, var primaryKey) = ResolveForRequest(config);

        // Build a key pool when multiple keys are configured
        IChatClient primary = new PricedChatClient(BuildPool(config, primaryKey) ?? CreateCore(config, primaryKey), config.ModelId, prices);

        // Wrap with a fallover chain when one or more fallover models are configured.
        // Each fallover entry goes through the full Create() pipeline (including its own
        // key pool), so per-entry ApiKeys and ApiKeyEnvVars are fully supported.
        if (config.FalloverModels is { Count: > 0 })
        {
            var chain = new IChatClient[config.FalloverModels.Count + 1];
            chain[0] = primary;
            for (int i = 0; i < config.FalloverModels.Count; i++)
                chain[i + 1] = Create(config.FalloverModels[i]);
            var falloverOn = ProviderErrorClassifier.ParseFalloverOn(config.FalloverOn);
            return new FalloverChatClient(chain, falloverOn, loggerFactory?.CreateLogger<FalloverChatClient>());
        }

        return primary;
    }

    /// <summary>The resolved config and the primary API key a request to it carries (empty for none).</summary>
    private (ModelConfig Config, string Key) ResolveForRequest(ModelConfig config)
    {
        config = Resolve(config);

        // A keychain key belongs to the server it was saved for; a session pointed elsewhere
        // (--endpoint, /model, another provider) must not carry it there.
        if (!string.IsNullOrEmpty(config.ApiKey) && !string.IsNullOrEmpty(config.ApiKeyOrigin)
            && ProviderKeys.Origin(EndpointFor(config.ModelId, config.Provider, config.Endpoint)) != config.ApiKeyOrigin)
            config = config with { ApiKey = string.Empty };

        // Primary API key — optional for Ollama. Literal ApiKey takes precedence over env-var lookup.
        var key = !string.IsNullOrEmpty(config.ApiKey)
            ? config.ApiKey
            : string.IsNullOrEmpty(config.ApiKeyEnvVar)
                ? string.Empty
                : Environment.GetEnvironmentVariable(config.ApiKeyEnvVar)
                  ?? throw new InvalidOperationException(
                      $"API key environment variable '{config.ApiKeyEnvVar}' is not set " +
                      $"(model: '{config.ModelId}', provider: '{config.Provider}').");
        return (config, key);
    }

    /// <summary>The endpoint <paramref name="config"/>'s requests go to, or empty when it can't be resolved.</summary>
    public string EndpointOf(ModelConfig config)
    {
        try
        {
            var resolved = Resolve(config);
            return EndpointFor(resolved.ModelId, resolved.Provider, resolved.Endpoint);
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// The model's input limit from its provider's metadata (see <see cref="ModelLimitsClient"/>), asked with the same
    /// endpoint and key its chat requests use; null when the provider doesn't report one or can't be reached.
    /// </summary>
    public async Task<ModelInputLimit?> LookupInputLimitAsync(ModelConfig config, CancellationToken cancellationToken = default)
    {
        ModelConfig resolved;
        string key;
        try
        {
            (resolved, key) = ResolveForRequest(config);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        var endpoint = EndpointFor(resolved.ModelId, resolved.Provider, resolved.Endpoint);
        return string.IsNullOrEmpty(endpoint)
            ? null
            : await ModelLimitsClient.FetchAsync(
                resolved.Provider, endpoint, resolved.ModelId, key, cancellationToken, ollamaContextLength: _transport.OllamaContextLength);
    }

    // Collects all unique API keys from the config (primary + ApiKeys list + ApiKeyEnvVars list).
    // Returns a KeyPoolChatClient when >1 distinct key is available; null otherwise.
    private KeyPoolChatClient? BuildPool(ModelConfig config, string primaryKey)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<string>();

        void Add(string? k)
        {
            if (!string.IsNullOrWhiteSpace(k) && seen.Add(k!))
                keys.Add(k!);
        }

        Add(primaryKey);
        if (config.ApiKeys is not null)
            foreach (var k in config.ApiKeys) Add(k);
        if (config.ApiKeyEnvVars is not null)
            foreach (var varName in config.ApiKeyEnvVars)
                Add(Environment.GetEnvironmentVariable(varName));

        if (keys.Count <= 1) return null;

        var slots = keys.Select(k => CreateCore(config, k)).ToArray();
        return new KeyPoolChatClient(slots);
    }

    // Builds a single IChatClient for a resolved config + explicit apiKey string.
    private IChatClient CreateCore(ModelConfig config, string apiKey)
    {
        // Register reasoning effort so ReasoningEffortInjectHandler can inject it at request time.
        if (!string.IsNullOrEmpty(config.ReasoningEffort))
            _components.Efforts[config.ModelId] = config.ReasoningEffort.ToLowerInvariant();

        var provider = config.Provider.Trim().ToLowerInvariant();
        var headers = HeadersFor(config);
        var client = headers is null ? _components.Client : WithHeaders(headers.Value.Origin, headers.Value.Headers);
        var transport = new HttpClientPipelineTransport(client);

        switch (provider)
        {
            case "azure":
                if (string.IsNullOrEmpty(config.Endpoint))
                    throw new InvalidOperationException(
                        $"Provider 'azure' requires Endpoint to be set (deployment: '{config.ModelId}').");
                if (string.IsNullOrEmpty(apiKey))
                    throw new InvalidOperationException(
                        $"No API key available for Azure deployment '{config.ModelId}' at '{config.Endpoint}'. " +
                        $"Run 'fuseraft repl' and complete the setup wizard, or add \"apiKeyEnvVar\": \"<VAR>\" to ~/.fuseraft/settings.json.");
                var azureOptions = new AzureOpenAIClientOptions { Transport = transport, NetworkTimeout = _transport.RequestTimeout, RetryPolicy = NoSdkRetries };
                return new CacheUsageBackfillChatClient(new AzureOpenAIClient(
                    new Uri(config.Endpoint),
                    new ApiKeyCredential(apiKey),
                    azureOptions)
                    .GetChatClient(config.ModelId)
                    .AsIChatClient());

            case "ollama":
                return CreateOllama(string.IsNullOrEmpty(config.Endpoint) ? OllamaEndpoint : config.Endpoint, config.ModelId, headers);

            case "anthropic":
                if (string.IsNullOrEmpty(apiKey))
                    throw new InvalidOperationException(
                        $"No API key available for model '{config.ModelId}' (provider 'anthropic'). " +
                        $"Run 'fuseraft repl' and complete the setup wizard, or add \"apiKeyEnvVar\": \"<VAR>\" to ~/.fuseraft/settings.json.");
                var anthropicClient = new AnthropicClient(apiKey, client);
                if (!string.IsNullOrEmpty(config.Endpoint) && config.Endpoint != AnthropicDefaultEndpoint)
                    anthropicClient.ApiUrlFormat = config.Endpoint.TrimEnd('/') + "/{0}/{1}";
                return new AnthropicPromptCachingChatClient(anthropicClient, config.ModelId);

            default: // "openai", "google", "mistral" + every other OpenAI-compatible endpoint
                if (string.IsNullOrEmpty(config.Endpoint))
                    throw new InvalidOperationException(
                        $"Provider '{provider}' requires Endpoint to be set (model: '{config.ModelId}'). " +
                        $"This should have been filled in by auto-detection — check the model ID prefix.");
                // Ollama's /v1 takes no num_ctx, so a keyless local server that turns out to be Ollama is asked natively.
                var mayBeOllama = OllamaServer.MayBeOllama(config.Endpoint, apiKey);
                // A server on this machine or the local network (Ollama's /v1, llama.cpp) usually needs no key, but the SDK insists on one.
                if (string.IsNullOrEmpty(apiKey) && LocalEndpoint.IsLocal(config.Endpoint))
                    apiKey = LocalServerPlaceholderKey;
                if (string.IsNullOrEmpty(apiKey))
                    throw new InvalidOperationException(
                        $"No API key available for model '{config.ModelId}' at '{config.Endpoint}'. " +
                        $"Run 'fuseraft repl' and complete the setup wizard, or add \"apiKeyEnvVar\": \"<VAR>\" to ~/.fuseraft/settings.json.");
                var openAiOptions = new OpenAIClientOptions { Transport = transport, Endpoint = new Uri(config.Endpoint), NetworkTimeout = _transport.RequestTimeout, RetryPolicy = NoSdkRetries };
                IChatClient openAiClient = new CacheUsageBackfillChatClient(new OpenAIClient(
                    new ApiKeyCredential(apiKey),
                    openAiOptions)
                    .GetChatClient(config.ModelId)
                    .AsIChatClient());
                if (!mayBeOllama) return openAiClient;
                var root    = OllamaServer.RootOf(config.Endpoint);
                var modelId = config.ModelId;
                return new LocalOllamaRoutingChatClient(
                    openAiClient, () => CreateOllama(root, modelId), ct => OllamaServer.IsOllamaAsync(null, root, ct));
        }
    }

    /// <summary>The endpoint a model is called at: <paramref name="endpoint"/> if set, else what <see cref="Resolve"/> and the client pick.</summary>
    private static readonly HashSet<string> VendorOrigins = new(
        new[] { OpenAiEndpoint, AnthropicDefaultEndpoint, XaiEndpoint, GoogleEndpoint, MistralEndpoint, DeepSeekEndpoint }
            .Select(ProviderKeys.Origin), StringComparer.Ordinal);

    /// <summary>
    /// The endpoint <paramref name="modelId"/>'s name says it is served at, when <paramref name="currentEndpoint"/> is a different
    /// vendor's own API, which serves only that vendor's models; otherwise null. A gateway, a custom server or a local Ollama can
    /// serve any name, so a model there stays there.
    /// </summary>
    public static string? OtherVendorEndpoint(string? currentEndpoint, string modelId)
    {
        var current = ProviderKeys.Origin(currentEndpoint);
        if (!VendorOrigins.Contains(current)) return null;
        var next = DetectFromPrefix(modelId)?.Endpoint;
        var origin = ProviderKeys.Origin(next);
        return VendorOrigins.Contains(origin) && origin != current ? next : null;
    }

    public static string EndpointFor(string modelId, string provider, string endpoint)
    {
        if (!string.IsNullOrWhiteSpace(endpoint)) return endpoint.Trim();
        bool isOllamaTag = modelId.Contains(':') && !modelId.Contains("://") && HasOllamaStyleTag(modelId);
        if (isOllamaTag) return OllamaEndpoint;
        if (DetectFromPrefix(modelId) is { } preset) return preset.Endpoint;
        if (provider.Equals("ollama", StringComparison.OrdinalIgnoreCase)) return OllamaEndpoint;
        if (provider.Equals("anthropic", StringComparison.OrdinalIgnoreCase)) return AnthropicDefaultEndpoint;
        return string.Empty;
    }

    // Helpers

    /// <summary>The variable a model's key is read from when its config names none (<c>ANTHROPIC_API_KEY</c> for claude-…); null when unknown or keyless.</summary>
    internal static string? DefaultKeyEnvVar(string modelId) =>
        DetectFromPrefix(modelId)?.ApiKeyEnvVar is { Length: > 0 } name ? name : null;

    /// <summary>The endpoint a model goes to when its config names none (xAI's API for grok-…); null when unknown.</summary>
    internal static string? DefaultEndpointFor(string modelId) => DetectFromPrefix(modelId)?.Endpoint;

    private static ProviderPreset? DetectFromPrefix(string modelId)
    {
        var lower = modelId.ToLowerInvariant();
        foreach (var (prefix, defaults) in ModelPrefixes)
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
                return defaults;
        return null;
    }

    // Returns true only when the colon-suffix looks like an Ollama tag (contains at least one
    // letter). AWS Bedrock appends purely numeric version suffixes (":0", ":1") that should not
    // be mistaken for Ollama tags.
    private static bool HasOllamaStyleTag(string modelId)
    {
        var colon = modelId.LastIndexOf(':');
        if (colon < 0 || colon == modelId.Length - 1) return false;
        var tag = modelId.AsSpan(colon + 1);
        foreach (var c in tag)
            if (char.IsLetter(c)) return true;
        return false;
    }

    // The OpenAI/Azure SDKs would otherwise stack their own retry policy (3 retries) on top of
    // TransientRetryHandler's, so one hard failure could take 4 x 4 = 16 attempts — and behind a gateway that
    // times out (504) after the model behind it has already answered, every one of those attempts can be
    // billed. TransientRetryHandler is the only retry layer, so provider.maxRetries is always exact.
    private static readonly System.ClientModel.Primitives.ClientRetryPolicy NoSdkRetries = new(maxRetries: 0);

    // A native Ollama client that requests the model's context window (see OllamaContextChatClient).
    private IChatClient CreateOllama(string endpoint, string modelId,
        (string Origin, IReadOnlyDictionary<string, string> Headers)? headers = null)
    {
        var root = OllamaServer.RootOf(endpoint);
        return new OllamaContextChatClient(
            new OllamaApiClient(BuildOllamaHttpClient(new Uri(root), headers), modelId),
            root, modelId, _transport.OllamaContextLength);
    }

    /// <summary>
    /// The headers <paramref name="config"/>'s requests carry, and the origin they're for: the session's (global and
    /// project) when the model is on the global endpoint, then its own, which win. Null when there are none.
    /// </summary>
    internal (string Origin, IReadOnlyDictionary<string, string> Headers)? HeadersFor(ModelConfig config)
    {
        var origin = KeyStore.ProviderKeys.Origin(EndpointFor(config.ModelId, config.Provider, config.Endpoint));
        if (origin.Length == 0) return null;
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (origin == _transport.HeadersOrigin)
            foreach (var (name, value) in _transport.Headers) all[name] = value;
        foreach (var (name, value) in config.Headers ?? []) all[name] = value;
        return all.Count == 0 ? null : (origin, ModelHeaders.Expand(all, config.ModelId));
    }

    // The shared pipeline, with a model's headers on top; the pipeline stays the factory's to dispose.
    // The model's headers go on after fuseraft's User-Agent, so one set there replaces it.
    private HttpClient WithHeaders(string origin, IReadOnlyDictionary<string, string> headers) =>
        new(new UserAgentHandler(new ModelHeadersHandler(origin, headers) { InnerHandler = _components.Handler }), disposeHandler: false)
        {
            Timeout = _transport.RequestTimeout,
        };

    // Deliberately a plain HttpClient, not the resilient one: Ollama streams NDJSON rather than SSE,
    // so TransientRetryHandler's SSE idle-timeout wrapper would mistake every stream for a stalled one.
    // It takes the same request timeout as every other provider rather than OllamaSharp's 100 s: Ollama may send
    // nothing until it has read the whole prompt, which on a CPU with a full context window can take minutes.
    internal HttpClient BuildOllamaHttpClient(Uri endpoint, (string Origin, IReadOnlyDictionary<string, string> Headers)? headers = null)
    {
        var client = headers is { } h
            ? new HttpClient(new UserAgentHandler(new ModelHeadersHandler(h.Origin, h.Headers) { InnerHandler = KeyGatewayHandler.Wrap(new SocketsHttpHandler()) }))
                { BaseAddress = endpoint, Timeout = _transport.RequestTimeout }
            : new HttpClient(new UserAgentHandler(new SocketsHttpHandler())) { BaseAddress = endpoint, Timeout = _transport.RequestTimeout };
        _ollamaClients.Add(client);
        return client;
    }

    // The request timeout (default 20 min) is applied to both HttpClient and the OpenAI SDK's
    // per-request NetworkTimeout so the two layers stay in sync. The SDK default is 100 s, which
    // is too short for long-running reasoning turns. Raised so that reasoning models
    // with large contexts (1 M+ token requests) can complete without hitting the timeout and
    // triggering the retry chain unnecessarily.
    private static HttpMessageHandler BuildResilientHandler(
        string? errorLogPath,
        EventEmitter? eventEmitter,
        ILogger? retryLogger,
        ConcurrentDictionary<string, string> reasoningEfforts,
        TransportOptions transport)
    {
        var handler = new ToolsRequiredRetryHandler
        {
            InnerHandler = new MessageNameStripHandler
            {
                InnerHandler = new FunctionStrictStripHandler
                {
                    InnerHandler = new AnthropicCacheControlInjectHandler
                    {
                        InnerHandler = new SessionAffinityHandler
                        {
                            InnerHandler = new ReasoningEffortInjectHandler(reasoningEfforts)
                            {
                                InnerHandler = new FinishReasonNormalizerHandler
                                {
                                    InnerHandler = new RawReasoningCaptureHandler(eventEmitter)
                                    {
                                        InnerHandler = new TransientRetryHandler(errorLogPath, retryLogger, transport) { InnerHandler = KeyGatewayHandler.Wrap(new SocketsHttpHandler()) }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        };
        return handler;
    }
}

// Handler classes extracted to src/Infrastructure/Http/:
//   TransientRetryHandler            — retry + SSE idle-timeout wrapping
//   FunctionStrictStripHandler       — strips "strict" from tool definitions
//   AnthropicCacheControlInjectHandler — adds cache_control breakpoints for claude-* over an
//                                       OpenAI-compatible gateway (e.g. LiteLLM/Bedrock)
//   SessionAffinityHandler           — names the session so a gateway/provider keeps it on one cache
//   ReasoningEffortInjectHandler     — injects reasoning effort for xAI grok-4.3+
//   RawReasoningCaptureHandler       — captures xAI reasoning_content field
//   FinishReasonNormalizerHandler    — normalizes empty finish_reason values
//   MessageNameStripHandler          — strips name field from non-user messages
//   ToolsRequiredRetryHandler        — injects no-op tool for Bedrock/LiteLLM
//   SseEventIdleTimeoutStream        — ping-aware SSE content idle timer

