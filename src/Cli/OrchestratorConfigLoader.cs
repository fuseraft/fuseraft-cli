using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using fuseraft.Core;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration;

namespace fuseraft.Cli;

/// <summary>
/// Config loading, binding, and pre-processing: YAML/JSON load, schema-version validation,
/// env-var/session-id token expansion, agent-file resolution and merging, global-default and
/// OS-keychain API-key backfill. Extracted from <see cref="OrchestratorBuilder"/> — a config
/// pre-processing responsibility distinct from orchestrator construction, with some members
/// (<see cref="LoadConfig"/>, <see cref="LoadSecurityConfig"/>, <see cref="InterpolateSessionId"/>,
/// <see cref="VsCodeMode"/>) called from several other CLI commands beyond
/// <see cref="OrchestratorBuilder.BuildAsync"/>.
/// </summary>
public static class OrchestratorConfigLoader
{
    /// <summary>
    /// Set to <c>true</c> by <c>--vscode</c> flag. When true, <c>FUSERAFT_API_KEY</c>
    /// (injected by the VS Code extension) is preferred over the OS keychain for API
    /// key resolution. If the env var is absent the keychain is used as a fallback.
    /// </summary>
    public static bool VsCodeMode { get; set; }

    // -------------------------------------------------------------------------
    // LoadAndExpandConfig
    // -------------------------------------------------------------------------

    public static async Task<(OrchestrationConfig Config, string ProjectSlug)> LoadAndExpandConfig(
        string configPath,
        ILoggerFactory loggerFactory,
        string? sessionId,
        bool noReplan,
        CancellationToken cancellationToken)
    {
        var config = Team.TeamConfigLoader.LoadAndCompile(configPath);

        if (config.Agents.Count == 0)
            throw new InvalidOperationException("Config must define at least one agent.");


        // Expand ${ENV_VAR} tokens in security and API profile config before use.
        config = ExpandEnvVars(config);

        var projectSlug = FuseraftPaths.ProjectSlug(Directory.GetCurrentDirectory());

        // Expand {session_id} across all path-bearing and instruction fields so every
        // downstream consumer receives pre-interpolated values without needing to know
        // about the token.
        if (sessionId is { Length: > 0 })
            config = InterpolateSessionId(config, sessionId, projectSlug);
        else
            config = ExpandLogPaths(config, projectSlug);

        // --no-replan: drop every edge that leads back to the Start step, so a run never
        // returns to planning. Useful in CI, where a replan loop would just burn tokens.
        if (noReplan && config.Selection.StateMachine is { } smForReplan)
        {
            var prunedStates = smForReplan.States.ToDictionary(
                kv => kv.Key,
                kv => kv.Value with
                {
                    Transitions = kv.Value.Transitions
                        .Where(t => kv.Key == smForReplan.Initial || t.To != smForReplan.Initial)
                        .ToList()
                });
            config = config with
            {
                Selection = config.Selection with
                {
                    StateMachine = smForReplan with { States = prunedStates }
                }
            };
        }

        // Fill in Endpoint and ApiKeyEnvVar from ~/.fuseraft/settings.json for any agent
        // model that doesn't declare them explicitly.
        config = ApplyGlobalDefaults(config);

        // For models still missing both ApiKey and ApiKeyEnvVar, inject the key
        // stored in the OS keychain so users don't have to set an env var at all.
        config = await ApplyKeychainKeyAsync(config, cancellationToken);

        return (config, projectSlug);
    }

    /// <summary>
    /// Reads only the <c>Orchestration.Security</c> section from <paramref name="configPath"/>
    /// without binding or resolving agents. Used by lightweight callers (e.g. the REPL) that
    /// need security settings without paying the cost of full config loading.
    /// Returns <c>null</c> when the file does not exist or has no Security section.
    /// </summary>
    public static SecurityConfig? LoadSecurityConfig(string configPath)
    {
        if (!File.Exists(configPath)) return null;
        return Team.TeamConfigLoader.Load(configPath).Security;
    }

    /// <summary>
    /// Tries to load <paramref name="configPath"/> without constructing full services.
    /// Returns the parsed <see cref="OrchestrationConfig"/> for display purposes.
    /// </summary>
    public static OrchestrationConfig LoadConfig(string configPath)
    {
        return Team.TeamConfigLoader.LoadAndCompile(configPath);
    }

    // Fills in ModelId, Endpoint, and ApiKeyEnvVar from ~/.fuseraft/settings.json on any model
    // config that doesn't set them explicitly. This lets the global config act as a
    // default provider so agent files work without repeating connection details.
    // Per-agent explicit values always win; only empty fields are filled.
    private static OrchestrationConfig ApplyGlobalDefaults(OrchestrationConfig config) =>
        ApplyGlobalDefaults(config, UserConfigStore.Load().Item1);

    internal static OrchestrationConfig ApplyGlobalDefaults(OrchestrationConfig config, UserConfig? globalCfg)
    {
        var globalModelId      = globalCfg is not null && !string.IsNullOrWhiteSpace(globalCfg.ModelId)      ? globalCfg.ModelId      : null;
        var globalEndpoint     = globalCfg is not null && !string.IsNullOrWhiteSpace(globalCfg.Endpoint)     ? globalCfg.Endpoint     : null;
        var globalApiKeyEnvVar = globalCfg is not null && !string.IsNullOrWhiteSpace(globalCfg.ApiKeyEnvVar) ? globalCfg.ApiKeyEnvVar : null;

        // A project config's own Telemetry section always wins; the global default only fills
        // in when the project declares none at all.
        var telemetry = config.Telemetry ?? globalCfg?.Telemetry;

        if (globalModelId is null && globalEndpoint is null && globalApiKeyEnvVar is null)
            return config with { Telemetry = telemetry };

        // The global endpoint and key variable belong to the global provider, so they only fill a
        // model on that provider, or one that can't name its own endpoint. A claude-* model must not
        // inherit an xAI default.
        var globalOrigin = ProviderKeys.Origin(ChatClientFactory.EndpointFor(
            globalModelId ?? string.Empty, globalCfg?.Provider ?? string.Empty, globalEndpoint ?? string.Empty));

        ModelConfig Fill(ModelConfig m)
        {
            var modelId = string.IsNullOrWhiteSpace(m.ModelId) && globalModelId is not null ? globalModelId : m.ModelId;
            var own = ProviderKeys.Origin(ChatClientFactory.EndpointFor(modelId, m.Provider, m.Endpoint));
            var onGlobalProvider = own.Length == 0 || own == globalOrigin;
            return m with
            {
                ModelId      = modelId,
                Endpoint     = string.IsNullOrWhiteSpace(m.Endpoint)     && globalEndpoint     is not null && onGlobalProvider ? globalEndpoint     : m.Endpoint,
                ApiKeyEnvVar = string.IsNullOrWhiteSpace(m.ApiKeyEnvVar) && globalApiKeyEnvVar is not null && onGlobalProvider ? globalApiKeyEnvVar : m.ApiKeyEnvVar,
            };
        }

        var agents = config.Agents.Select(a => a with { Model = Fill(a.Model) }).ToList();

        var models = config.Models.ToDictionary(kv => kv.Key, kv => Fill(kv.Value));

        return config with { Agents = agents, Models = models, Telemetry = telemetry };
    }

    // Injects an OS keychain key as a literal ApiKey on every model config that has neither
    // ApiKey nor ApiKeyEnvVar set: the key saved for that model's endpoint, so a model on one
    // provider never gets another's. Models that already have either field set are left untouched.
    private static async Task<OrchestrationConfig> ApplyKeychainKeyAsync(
        OrchestrationConfig config,
        CancellationToken cancellationToken = default)
    {
        bool NeedsKey(ModelConfig m) =>
            string.IsNullOrWhiteSpace(m.ApiKey) && string.IsNullOrWhiteSpace(m.ApiKeyEnvVar);

        var all = config.Agents.Select(a => a.Model)
            .Concat(config.Models.Values)
            .OfType<ModelConfig>()
            .Where(NeedsKey)
            .ToList();
        if (all.Count == 0) return config;

        // In VS Code mode prefer FUSERAFT_API_KEY (injected by the extension from
        // ~/.fuseraft/settings.json) but fall back to the OS keychain so that runs stay
        // functional after a legacy-key migration has removed the plaintext apiKey
        // field from the config (which causes the extension to stop injecting the
        // env var). The host chose where this run goes, so its key isn't scoped.
        var envKey = VsCodeMode ? Environment.GetEnvironmentVariable("FUSERAFT_API_KEY") : null;
        Func<ModelConfig, ModelConfig> fill;
        if (!string.IsNullOrWhiteSpace(envKey))
        {
            fill = m => NeedsKey(m) ? m with { ApiKey = envKey } : m;
        }
        else
        {
            var store = ApiKeyStoreFactory.Create();

            // A key saved before keys were scoped belongs to the endpoint the global config names.
            var (globalCfg, _) = UserConfigStore.Load();
            if (globalCfg is not null)
                await ProviderKeys.RetrieveAsync(store, ChatClientFactory.EndpointFor(globalCfg.ModelId, globalCfg.Provider, globalCfg.Endpoint), adoptLegacy: true);

            var keys = new Dictionary<string, string>();
            foreach (var origin in all.Select(OriginOf).Where(o => o.Length > 0).Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = await ProviderKeys.RetrieveAsync(store, origin);
                if (!string.IsNullOrWhiteSpace(key)) keys[origin] = key;
            }
            if (keys.Count == 0) return config;

            fill = m => NeedsKey(m) && keys.TryGetValue(OriginOf(m), out var key)
                ? m with { ApiKey = key, ApiKeyOrigin = OriginOf(m) }
                : m;
        }

        var agents = config.Agents.Select(a => a with { Model = fill(a.Model) }).ToList();
        var models  = config.Models.ToDictionary(kv => kv.Key, kv => fill(kv.Value));
        return config with { Agents = agents, Models = models };
    }

    private static string OriginOf(ModelConfig m) =>
        ProviderKeys.Origin(ChatClientFactory.EndpointFor(m.ModelId, m.Provider, m.Endpoint));

    /// <summary>
    /// Expands <c>${ENV_VAR}</c> tokens in the security and API profile sections of the config.
    /// Expansion is performed at startup so that secrets stay in environment variables and
    /// never appear in agent instructions or conversation history.
    /// </summary>
    private static OrchestrationConfig ExpandEnvVars(OrchestrationConfig config)
    {
        // Expand HttpAllowedHosts so ${SNOW_INSTANCE} style entries work.
        var expandedHosts = config.Security.HttpAllowedHosts
            .Select(ProcessHelper.ExpandEnvTokens)
            .ToList();

        var expandedSecurity = config.Security with { HttpAllowedHosts = expandedHosts };

        // Expand ApiProfiles: BaseUrl and every header value.
        var expandedProfiles = config.ApiProfiles
            .ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value with
                {
                    BaseUrl        = ProcessHelper.ExpandEnvTokens(kvp.Value.BaseUrl),
                    DefaultHeaders = kvp.Value.DefaultHeaders
                        .ToDictionary(
                            h => h.Key,
                            h => ProcessHelper.ExpandEnvTokens(h.Value),
                            StringComparer.OrdinalIgnoreCase),
                },
                StringComparer.OrdinalIgnoreCase);

        return config with
        {
            Security    = expandedSecurity,
            ApiProfiles = expandedProfiles,
        };
    }

    /// <summary>
    /// Where a run with no session of its own (a <c>fuseraft serve</c> daemon) keeps the logs it opens once: unexpanded,
    /// their default paths would create a folder named <c>~</c> in the project.
    /// </summary>
    private static OrchestrationConfig ExpandLogPaths(OrchestrationConfig config, string projectSlug)
    {
        // No session yet (a serve daemon): keep {session_id}, so each component resolves its own session's file when one is
        // bound. A shared "default" file is what let one task's gates read another's evidence (docs/concurrency.md).
        string E(string s) => FuseraftPaths.ExpandSessionPaths(s, "{session_id}", projectSlug);

        return config with
        {
            Validation     = config.Validation is { ChangeLogPath: { } log } v ? v with { ChangeLogPath = E(log) } : config.Validation,
            ChangeTracking = config.ChangeTracking is { } ct ? ct with { Path = E(ct.Path), IntentLogPath = E(ct.ResolveIntentLogPath()) } : null,
            Events         = config.Events is { } ev ? ev with { Path = E(ev.Path) } : null,
            EvidenceStore  = config.EvidenceStore is { } es ? es with { Path = E(es.Path) } : null,
        };
    }

    internal static OrchestrationConfig InterpolateSessionId(OrchestrationConfig config, string sessionId, string projectSlug)
    {
        string  E(string  s) => FuseraftPaths.ExpandSessionPaths(s, sessionId, projectSlug);
        string? En(string? s) => s is null ? null : E(s);
        string  Et(string s) => FuseraftPaths.ExpandTextTokens(s, sessionId, projectSlug);

        return config with
        {
            Agents = config.Agents
                .Select(a => a with { Instructions = Et(a.Instructions) })
                .ToList(),

            Validation = config.Validation is { } v
                ? v with
                {
                    BriefPath      = E(v.BriefPath),
                    TestReportPath = E(v.TestReportPath),
                    ChangeLogPath  = En(v.ChangeLogPath),
                }
                : null,

            Contracts = config.Contracts is { Count: > 0 } contracts
                ? contracts
                    .Select(c => c with
                    {
                        Requires = c.Requires
                            .Select(p => p with
                            {
                                Path          = En(p.Path),
                                Source        = En(p.Source),
                                PatternSource = En(p.PatternSource),
                            })
                            .ToList(),
                    })
                    .ToList()
                : config.Contracts,

            Brownfield = config.Brownfield is { } bf
                ? bf with
                {
                    DiscoveryBriefPath    = E(bf.DiscoveryBriefPath),
                    ConventionProfilePath = E(bf.ConventionProfilePath),
                }
                : null,

            Chatroom = config.Chatroom is { } ch
                ? ch with { Path = E(ch.Path) }
                : null,

            ChangeTracking = config.ChangeTracking is { } ct
                ? ct with { Path = E(ct.Path), IntentLogPath = E(ct.ResolveIntentLogPath()) }
                : null,

            Events = config.Events is { } ev
                ? ev with { Path = E(ev.Path) }
                : null,

            EvidenceStore = config.EvidenceStore is { } es
                ? es with { Path = E(es.Path) }
                : null,
        };
    }

    /// <summary>
    /// Resolves <paramref name="path"/> relative to <paramref name="sandboxRoot"/> unless it is
    /// already absolute. Expands <c>~</c> home-directory tokens before the rooted check.
    /// Used to normalise validation and change-tracking paths against a configured sandbox root.
    /// </summary>
    public static string ResolveSandboxPath(string path, string sandboxRoot) =>
        Path.IsPathRooted(ProcessHelper.ExpandHome(path))
            ? path
            : Path.GetFullPath(ProcessHelper.ExpandHome(path), sandboxRoot);

}
