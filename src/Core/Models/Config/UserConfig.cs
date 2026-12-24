using fuseraft.Core;
using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

public sealed class UserConfig
{
    [JsonPropertyName("modelId")]
    public string ModelId { get; set; } = string.Empty;

    [JsonPropertyName("endpoint")]
    public string Endpoint { get; set; } = string.Empty;

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = string.Empty;

    [JsonPropertyName("apiKeyEnvVar")]
    public string ApiKeyEnvVar { get; set; } = string.Empty;

    /// <summary>Whole-request HTTP timeout for model calls, in seconds. Null uses the built-in default (see <c>TransportOptions</c>).</summary>
    [JsonPropertyName("requestTimeoutSeconds")]
    public int? RequestTimeoutSeconds { get; set; }

    /// <summary>How long a streaming response may go without a content event before it is treated as stalled, in seconds. Null uses the built-in default.</summary>
    [JsonPropertyName("streamIdleTimeoutSeconds")]
    public int? StreamIdleTimeoutSeconds { get; set; }

    /// <summary>Retries of a transient HTTP failure (429/5xx/network) per model call. Null uses the built-in default.</summary>
    [JsonPropertyName("maxRetries")]
    public int? MaxRetries { get; set; }

    /// <summary>The context window (<c>num_ctx</c>) asked of an Ollama server, in tokens. Null uses the model's own <c>num_ctx</c>, else its trained window capped at 32768.</summary>
    [JsonPropertyName("ollamaContextLength")]
    public int? OllamaContextLength { get; set; }

    /// <summary>Headers sent with every request to the endpoint above, such as a gateway's <c>x-litellm-tags</c>. Values may use <c>${VAR}</c>.</summary>
    [JsonPropertyName("headers")]
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reasoning effort every chat starts with (<c>/reasoning</c> changes it for one chat). Null leaves it to the provider.</summary>
    [JsonPropertyName("reasoningEffort")]
    public string? ReasoningEffort { get; set; }

    [JsonPropertyName("skillCuration")]
    public SkillCurationConfig? SkillCuration { get; set; }

    /// <summary>Skill discovery settings (resource/script search depth).</summary>
    [JsonPropertyName("skills")]
    public SkillsConfig? Skills { get; set; }

    /// <summary>File tracking settings (how many files are checked for changes).</summary>
    [JsonPropertyName("files")]
    public FilesConfig? Files { get; set; }

    /// <summary>Context management settings (adaptive or fixed limits).</summary>
    [JsonPropertyName("context")]
    public ContextConfig? Context { get; set; }

    /// <summary>Model override for the REPL's end-of-session memory-extraction call.</summary>
    [JsonPropertyName("memory")]
    public MemoryExtractionConfig? Memory { get; set; }

    /// <summary>Model override for the REPL's Explore/Locate/Delegate subagents.</summary>
    [JsonPropertyName("subagent")]
    public SubagentConfig? Subagent { get; set; }

    /// <summary>Which environment variables the REPL's shell commands inherit.</summary>
    [JsonPropertyName("shell")]
    public ShellConfig? Shell { get; set; }

    /// <summary>Defaults for the REPL's <c>/goal</c> loop.</summary>
    [JsonPropertyName("goal")]
    public GoalConfig? Goal { get; set; }

    /// <summary>Which instruction files chats read, and the user's own standing instructions.</summary>
    [JsonPropertyName("instructions")]
    public InstructionsConfig? Instructions { get; set; }

    /// <summary>Programs the REPL runs around tool calls and turns.</summary>
    [JsonPropertyName("hooks")]
    public HooksConfig? Hooks { get; set; }

    /// <summary>Where the <c>web_search</c> tool searches. Null: <c>auto</c>.</summary>
    [JsonPropertyName("webSearch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WebSearchConfig? WebSearch { get; set; }

    /// <summary>The Browser tools' Chrome and what pages may reach.</summary>
    [JsonPropertyName("browser")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrowserConfig? Browser { get; set; }

    /// <summary>Language servers for the <c>lsp_*</c> tools.</summary>
    [JsonPropertyName("lsp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LspConfig? Lsp { get; set; }

    /// <summary>Your prices per model id (or id prefix), USD per million tokens; they win over the built-in Claude prices.</summary>
    [JsonPropertyName("prices")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ModelPrice>? Prices { get; set; }

    /// <summary>Persisted default sampling parameters for new REPL sessions.</summary>
    [JsonPropertyName("sampling")]
    public SamplingDefaultsConfig Sampling { get; set; } = new();

    /// <summary>Persisted REPL startup defaults (banner, verbosity, plugins, safe mode, context budget).</summary>
    [JsonPropertyName("repl")]
    public ReplDefaultsConfig Repl { get; set; } = new();

    /// <summary>MCP servers added via the REPL's <c>/mcp add</c> wizard.</summary>
    [JsonPropertyName("mcpServers")]
    public List<McpServerConfig> McpServers { get; set; } = [];

    /// <summary>
    /// Global default OpenTelemetry export settings, used by project orchestration configs
    /// that don't declare their own <c>Telemetry</c> section (see
    /// <c>OrchestratorConfigLoader.ApplyGlobalDefaults</c>). Null means telemetry is disabled
    /// by default.
    /// </summary>
    [JsonPropertyName("telemetry")]
    public TelemetryConfig? Telemetry { get; set; }

    /// <summary>Shallow copy — sections are shared with the original, so mutate the copy's own fields, not the sections.</summary>
    public UserConfig Clone() => (UserConfig)MemberwiseClone();

    // Never written to disk — populated at runtime from the OS keychain.
    [JsonIgnore]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Origin the keychain key in <see cref="ApiKey"/> was saved for (see <see cref="ModelConfig.ApiKeyOrigin"/>).</summary>
    [JsonIgnore]
    public string ApiKeyOrigin { get; set; } = string.Empty;

    // Ollama, and any server on this machine or the local network (the VS Code extension
    // saves Ollama and Custom as OpenAI-compatible endpoints), can run without an API key.
    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ModelId) &&
        (!string.IsNullOrWhiteSpace(ApiKey)
         || (!string.IsNullOrWhiteSpace(ApiKeyEnvVar) && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ApiKeyEnvVar.Trim())))
         || Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase)
         || LocalEndpoint.IsLocal(Endpoint));
}
