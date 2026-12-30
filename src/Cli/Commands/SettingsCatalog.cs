using System.Globalization;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Models.Config;
using fuseraft.Core.Subagents;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Context;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Cli.Commands;

/// <summary>The kind of value a setting takes, which decides how a client edits it.</summary>
public enum SettingKind { Text, Bool, Integer, Number, Choice, List }

/// <summary>One key <c>fuseraft settings set</c> accepts: what it takes, its default and how to read it from the config.</summary>
public sealed record SettingInfo(
    string Key, SettingKind Kind, string Description, Func<UserConfig, string?> Read,
    string? Default = null, double? Min = null, double? Max = null, IReadOnlyList<string>? Choices = null)
{
    /// <summary>Whether <c>""</c> clears the value back to its default; a true/false setting is always one or the other.</summary>
    public bool Clearable { get; init; } = Kind != SettingKind.Bool;
}

/// <summary>Every global setting, in the order <c>settings set</c> lists them and clients show them.</summary>
public static class SettingsCatalog
{
    public static IReadOnlyList<SettingInfo> All { get; } =
    [
        new("provider.modelId",      SettingKind.Text, "Model ID for chats, e.g. claude-sonnet-5-5.", c => Blank(c.ModelId)) { Clearable = false },
        new("provider.endpoint",     SettingKind.Text, "Provider base URL. Detected from the model ID when empty.", c => Blank(c.Endpoint)),
        new("provider.type",         SettingKind.Text, "Provider identifier, e.g. openai, anthropic or ollama. Detected when empty.", c => Blank(c.Provider)),
        new("provider.apiKeyEnvVar", SettingKind.Text, "Environment variable to read the API key from, instead of the keychain.", c => Blank(c.ApiKeyEnvVar)),
        new("provider.requestTimeoutSeconds", SettingKind.Integer,
            "Whole-request timeout for model calls, in seconds.",
            c => Int(c.RequestTimeoutSeconds), Int(TransportOptions.DefaultRequestTimeoutSeconds),
            TransportOptions.MinRequestTimeoutSeconds, TransportOptions.MaxRequestTimeoutSeconds),
        new("provider.streamIdleTimeoutSeconds", SettingKind.Integer,
            "Seconds a streaming reply may go without content before it's treated as stalled.",
            c => Int(c.StreamIdleTimeoutSeconds), Int(TransportOptions.DefaultStreamIdleTimeoutSeconds),
            TransportOptions.MinStreamIdleTimeoutSeconds, TransportOptions.MaxStreamIdleTimeoutSeconds),
        new("provider.maxRetries", SettingKind.Integer,
            "Retries of a transient HTTP failure (429, 5xx or network) per model call. Setting it also turns off the SDK's own retries, so 0 means one attempt.",
            c => Int(c.MaxRetries), Int(TransportOptions.DefaultMaxRetries), 0, TransportOptions.MaxRetriesLimit),
        new("provider.ollamaContextLength", SettingKind.Integer,
            "Context window in tokens (num_ctx) to ask an Ollama server for. Leave empty to use the model's own num_ctx, else its trained window up to 32768.",
            c => Int(c.OllamaContextLength), Min: TransportOptions.MinOllamaContextLength, Max: TransportOptions.MaxOllamaContextLength),

        new("provider.reasoningEffort", SettingKind.Text,
            "Reasoning effort every chat starts with, e.g. low, medium, high or xhigh; which ones a model takes depends on its provider. /reasoning changes it for one chat. Empty leaves it to the provider.",
            c => Blank(c.ReasoningEffort)),

        new("sampling.temperature",     SettingKind.Number,  "Sampling temperature. Unset uses the provider's default.", c => Num(c.Sampling.Temperature), Min: 0, Max: 2),
        new("sampling.topP",            SettingKind.Number,  "Nucleus sampling cutoff. Unset uses the provider's default.", c => Num(c.Sampling.TopP), Min: 0, Max: 1),
        new("sampling.seed",            SettingKind.Integer, "Sampling seed, for providers that support one.", c => Long(c.Sampling.Seed)),
        new("sampling.maxOutputTokens", SettingKind.Integer, "Most tokens one reply may produce. Unset uses the provider's default.", c => Int(c.Sampling.MaxOutputTokens), Min: 1),

        new("repl.contextBudget", SettingKind.Integer, "Working context budget in tokens. Leave empty to use the model's input limit as its provider reports it, or an estimate from its name.", c => Int(c.Repl.ContextBudget), Min: 1),
        new("repl.theme", SettingKind.Text, "Full-screen terminal REPL color theme: default, bright, light, mono, rust, or a file in ~/.fuseraft/themes.", c => c.Repl.Theme, "default"),
        new("repl.dock",  SettingKind.Choice, "Where the full-screen terminal REPL puts the prompt.", c => c.Repl.Dock, "bottom", Choices: ["bottom", "top"]),
        new("repl.margin", SettingKind.Integer, "Blank columns the full-screen terminal REPL leaves at each side of the conversation and prompt. 0 uses the full width.",
            c => Int(c.Repl.Margin), "2", 0, Max: fuseraft.Cli.Tui.ReplTui.MaxMargin),
        new("repl.bell",  SettingKind.Bool, "Ring the terminal bell when a turn ends or a question waits while you're away.", c => Bool(c.Repl.Bell), "true"),
        new("repl.saveChats", SettingKind.Bool, "Save chats so they can be resumed and listed. Off: nothing is kept; each chat's files are deleted when it ends.", c => Bool(c.Repl.SaveChats), "true"),
        new("repl.keepChatsDays", SettingKind.Integer, "Delete saved chats, with their logs and tool output, once unused this many days; checked when the REPL starts. Empty keeps them.",
            c => Int(c.Repl.KeepChatsDays), null, 1, 3650),
        new("repl.tips", SettingKind.Bool, "Show a one-line tip the first time a feature would have helped (each tip once).", c => Bool(c.Repl.Tips), "true"),
        new("repl.showReasoning", SettingKind.Bool, "Show the model's reasoning as it streams, in the full-screen REPL and the VS Code panel.", c => Bool(c.Repl.ShowReasoning), "true"),
        new("repl.persistReasoning", SettingKind.Bool, "Keep the model's reasoning with each saved chat, so /save and exports show it after the REPL exits. It is never sent back to the model.", c => Bool(c.Repl.PersistReasoning), "true"),
        new("repl.autoTitle", SettingKind.Bool, "Name each chat from its first exchange, using memory.model if set.", c => Bool(c.Repl.AutoTitle), "true"),
        new("repl.editorMode", SettingKind.Choice, "How the full-screen prompt edits: emacs (the usual keys) or vim (Esc for normal mode, i to insert). Keys can be rebound in ~/.fuseraft/keybindings.json.",
            c => c.Repl.EditorMode, "emacs", Choices: ["emacs", "vim"]),
        new("repl.outputStyle", SettingKind.Text, "The output style new chats start with: default, concise, explanatory, learning, or one of your own in ~/.fuseraft/styles/<name>.md. /style switches the current chat.",
            c => c.Repl.OutputStyle, "default"),
        new("repl.approvalPolicy", SettingKind.Text, "With approvals on, a rule in plain words (\"read-only is fine, and writes under ./out\"), or smart for a built-in one: a small model lets through the calls it allows and asks for the rest. Empty or off: every call asks.",
            c => c.Repl.ApprovalPolicy, "off"),
        new("repl.deferTools", SettingKind.Integer, "MCP tools past this many are deferred: the model loads the ones it needs with find_tools instead of getting every schema in every request. 0 never defers.",
            c => Int(c.Repl.DeferTools), Int(fuseraft.Infrastructure.Tools.DeferredTools.DefaultThreshold), 0, 10_000),
        new("repl.noBanner",  SettingKind.Bool, "Start the terminal REPL without its banner.", c => Bool(c.Repl.NoBanner), "false"),
        new("repl.verbose",   SettingKind.Bool, "Show debug-level log output.", c => Bool(c.Repl.Verbose), "false"),
        new("repl.safeMode",  SettingKind.Bool, "Start every chat in /safe-mode.", c => Bool(c.Repl.SafeModeDefault), "false"),
        new("repl.yolo",      SettingKind.Bool, "Start every chat as if --yolo were passed: no approval prompts and no sandbox.", c => Bool(c.Repl.Yolo), "false"),
        new("repl.sandbox",   SettingKind.Choice, "Where shell commands run: path (here, confined to the launch folder), os (here, under bubblewrap or Seatbelt: writes only to the folder, no network, credential folders hidden) or container (in a podman or docker container with the folder mounted).",
            c => c.Repl.Sandbox, "path", Choices: ["path", "os", "container"]),
        new("repl.sandboxImage", SettingKind.Text, "Image for the shell container. Empty uses the image in the project's .devcontainer/devcontainer.json, or a general image without language toolchains.",
            c => c.Repl.SandboxImage),
        new("repl.sandboxNetwork", SettingKind.Bool, "Give the shell container a network, for package installs.", c => Bool(c.Repl.SandboxNetwork), "false"),
        new("repl.sandboxRuntime", SettingKind.Choice, "Container runtime for the shell container. Empty uses podman when it's installed, else docker.",
            c => c.Repl.SandboxRuntime, Choices: ["podman", "docker"]),
        new("repl.autoCompact", SettingKind.Bool, "Compact the conversation automatically at the threshold, instead of only warning.", c => Bool(c.Repl.AutoCompact), "true"),
        new("repl.resumeReplayTurns", SettingKind.Integer, "Recent turns re-displayed when a chat is resumed. 0 turns this off.",
            c => Int(c.Repl.ResumeReplayTurns), "3", 0) { Clearable = false },
        new("repl.hitlAutoApproveReadOnly", SettingKind.Bool, "With approvals on, skip the prompt for shell commands that are provably read-only.",
            c => Bool(c.Repl.HitlAutoApproveReadOnly), "false"),
        new("repl.autoCompactThreshold", SettingKind.Number, "Fraction of the context window at which the chat warns or compacts.",
            c => Num(c.Repl.AutoCompactThreshold), Num(ReplLimits.DefaultAutoCompactThreshold), ReplLimits.AutoCompactThresholdMin, ReplLimits.AutoCompactThresholdMax),
        new("repl.compactPreserveTailRatio", SettingKind.Number, "Fraction of the context window kept word for word as recent turns when compacting.",
            c => Num(c.Repl.CompactPreserveTailRatio), Num(ReplLimits.DefaultPreserveTailRatio), ReplLimits.PreserveTailRatioMin, ReplLimits.PreserveTailRatioMax),
        new("repl.maxConsecutiveToolFailures", SettingKind.Integer, "Rounds of tool calls in a row in which every call failed before a turn stops, or asks whether to keep going.",
            c => Int(c.Repl.MaxConsecutiveToolFailures), Int(ReplTurn.MaxConsecutiveToolFailures), ReplLimits.ToolFailuresMin, ReplLimits.ToolFailuresMax),
        new("repl.maxIdenticalToolCalls", SettingKind.Integer, "Identical tool calls in a row that end a turn.",
            c => Int(c.Repl.MaxIdenticalToolCalls), Int(ReplTurn.MaxConsecutiveIdenticalToolCalls), ReplLimits.IdenticalCallsMin, ReplLimits.IdenticalCallsMax),
        new("repl.warnIdenticalToolCalls", SettingKind.Integer, "Identical tool calls in a row at which the model is nudged. Must be below repl.maxIdenticalToolCalls.",
            c => Int(c.Repl.WarnIdenticalToolCalls), Int(ReplTurn.SoftRepeatedToolCallThreshold), ReplLimits.WarnIdenticalCallsMin, ReplLimits.IdenticalCallsMax - 1),
        new("repl.maxStreamRetries", SettingKind.Integer, "Automatic retries of a reply stream that dropped partway through.",
            c => Int(c.Repl.MaxStreamRetries), Int(ReplLimits.DefaultMaxStreamRetries), 0, ReplLimits.StreamRetriesMax),
        new("repl.maxTodoNudges", SettingKind.Integer, "Follow-up turns sent when the model stops with its own todo items still open. 0 turns them off.",
            c => Int(c.Repl.MaxTodoNudges), Int(ReplTurn.MaxTodoCorrectionRounds), 0, ReplLimits.TodoNudgesMax),
        new("repl.maxTurnInputTokens", SettingKind.Integer, "Uncached input tokens one turn may spend across all its model calls before it stops.",
            c => Int(c.Repl.MaxTurnInputTokens), Int(ReplLimits.DefaultMaxTurnInputTokens), ReplLimits.TurnInputTokensMin, ReplLimits.TurnInputTokensMax),
        new("repl.plugins", SettingKind.List, "Extra plugins every chat starts with, comma-separated, e.g. Scratchpad,Http.",
            c => c.Repl.Plugins.Count > 0 ? string.Join(",", c.Repl.Plugins) : null),
        new("repl.statusLine", SettingKind.List,
            "A command that prints your own status line, its words comma-separated, e.g. sh,-c,~/bin/status.sh. It reads the status as JSON on stdin. \"\" goes back to the built-in line.",
            c => c.Repl.StatusLine is { Count: > 0 } l ? string.Join(",", l) : null),
        new("repl.disabledTools", SettingKind.List,
            "Tools every chat starts with off, comma-separated: whole categories (Shell, mcp:github) or single tools (git_push). fuseraft settings tools lists them.",
            c => c.Repl.DisabledTools.Count > 0 ? string.Join(",", c.Repl.DisabledTools) : null),

        new("shell.inheritEnv", SettingKind.Choice,
            "Which of this machine's environment variables shell commands get: all, or core (only PATH, HOME, locale and temp folders, so no API keys or tokens). Variables set with shell_set_env always get through. Doesn't apply to the container sandbox, whose commands get only those.",
            c => c.Shell?.InheritEnv, ShellConfig.InheritAll, Choices: [ShellConfig.InheritAll, ShellConfig.InheritCore]),
        new("shell.excludeEnv", SettingKind.List,
            "Environment variables shell commands never get, comma-separated case-insensitive globs, e.g. AWS_*,*_TOKEN.",
            c => c.Shell?.ExcludeEnv is { Count: > 0 } e ? string.Join(",", e) : null),
        new("shell.excludeSecretEnv", SettingKind.Bool,
            "Leave every variable named like a secret (KEY, TOKEN, SECRET, PASSWORD, …) out of shell commands' environment. Tools that read a token from the environment, such as gh with GITHUB_TOKEN, then need it set another way.",
            c => Bool(c.Shell?.ExcludeSecretEnv), "false"),

        new("webSearch.provider", SettingKind.Choice,
            "Where the web_search tool searches: auto (Brave when BRAVE_API_KEY is set, else Tavily when TAVILY_API_KEY is, else webSearch.url), brave, tavily, searxng, or off.",
            c => c.WebSearch?.Provider, WebSearchConfig.Auto, Choices: WebSearchConfig.Providers),
        new("webSearch.url", SettingKind.Text, "A SearXNG server's base URL for web_search, e.g. http://localhost:8888.",
            c => c.WebSearch?.Url),
        new("browser.allowLocalhost", SettingKind.Bool, "Let the Browser tools load pages from this machine (localhost, 127.0.0.1, ::1), to test a dev server. Other private addresses stay blocked.",
            c => Bool(c.Browser?.AllowLocalhost ?? false), "false"),
        new("browser.executable", SettingKind.Text, "The Chrome, Chromium or Edge the Browser tools run. Empty: found on PATH, in the usual install folders or Playwright's cache.",
            c => c.Browser?.Executable),
        new("browser.headed", SettingKind.Bool, "Show the Browser tools' window instead of running headless.",
            c => Bool(c.Browser?.Headed ?? false), "false"),

        new("goal.maxIterations", SettingKind.Integer, "Audits a /goal gets when --max isn't given.",
            c => Int(c.Goal?.MaxIterations), Int(ReplGoal.DefaultMaxIterations), 1, ReplGoal.MaxMaxIterations),
        new("goal.maxTokenBudget", SettingKind.Integer, "Input and output tokens a /goal's turns may use before it stops. Empty sets no limit.",
            c => Int(c.Goal?.MaxTokenBudget), Min: 1_000, Max: int.MaxValue),
        new("goal.judgeModel", SettingKind.Text, "Model that audits whether a /goal is met, e.g. a cheaper one, on the chat's connection unless its name says another provider. Empty uses the chat's model.",
            c => c.Goal?.JudgeModel),
        new("instructions.fileNames", SettingKind.List, "Instruction files to read in each folder from the repository's root down to the launch folder, first found wins, e.g. AGENTS.md,CLAUDE.md. Relative .md paths only.",
            c => c.Instructions?.FileNames is { Count: > 0 } names ? string.Join(",", names) : null, InstructionsConfig.DefaultFileName),
        new("instructions.maxBytes", SettingKind.Integer, "Most bytes of project instruction files a chat reads in all; the rest is cut. Empty reads them whole.",
            c => Int(c.Instructions?.MaxBytes), null, 1024, 1_048_576),
        new("instructions.text", SettingKind.Text, "Your own standing instructions, added to every chat, e.g. 'Use British spelling.' Also read: ~/.fuseraft/AGENTS.md.",
            c => Blank(c.Instructions?.Text)),

        new("telemetry.otlpEndpoint", SettingKind.Text, "OTLP endpoint to send traces to. Empty turns telemetry off.", c => c.Telemetry?.OtlpEndpoint),
        new("telemetry.serviceName",  SettingKind.Text, "Service name on exported traces. Needs telemetry.otlpEndpoint.", c => c.Telemetry?.ServiceName),

        new("skillCuration.enabled", SettingKind.Bool, "After a successful orchestration session, save reusable procedures from it as skills.", c => Bool(c.SkillCuration?.Enabled), "false"),
        new("files.trackedFiles", SettingKind.Integer, "Recently read or written files checked for changes around each tool call. Lower it on a slow network share; 0 turns change tracking off.",
            c => Int(c.Files?.TrackedFiles), Int(FilesConfig.DefaultTrackedFiles), 0, FilesConfig.MaxTrackedFiles),
        new("context.policy", SettingKind.Choice,
            "adaptive scales limits to the model's window, trims by use and when the cache is cold, and tunes itself as the chat goes; fixed keeps the old constant limits.",
            c => c.Context?.Policy, ContextConfig.Adaptive, Choices: [ContextConfig.Adaptive, ContextConfig.Fixed]),
        new("skills.searchDepth", SettingKind.Integer, "Directory levels scanned inside each skill for resources and scripts.",
            c => Int(c.Skills?.SearchDepth), Int(SkillsConfig.DefaultSearchDepth), 1, SkillsConfig.MaxSearchDepth),

        new("memory.autoSave", SettingKind.Bool, "Save memories automatically on exit and before /clear, /switch or compaction. /memory save always works.",
            c => Bool(c.Memory?.AutoSave), "false"),
        new("memory.model",        SettingKind.Text, "Model for saving memories and titling chats, e.g. a cheaper one. Empty uses the chat model.", c => c.Memory?.Model),
        new("memory.provider",     SettingKind.Text, "Provider for memory.model. Detected when empty.", c => c.Memory?.Provider),
        new("memory.endpoint",     SettingKind.Text, "Base URL for memory.model. It reuses the main provider's API key unless memory.apiKeyEnvVar is set.", c => c.Memory?.Endpoint),
        new("memory.apiKeyEnvVar", SettingKind.Text, "Environment variable holding the API key for memory.model.", c => c.Memory?.ApiKeyEnvVar),

        new("subagent.model",        SettingKind.Text, "Model for /explore, /locate and /delegate, e.g. a cheaper one. Empty uses the chat model.", c => c.Subagent?.Model),
        new("subagent.provider",     SettingKind.Text, "Provider for subagent.model. Detected when empty.", c => c.Subagent?.Provider),
        new("subagent.endpoint",     SettingKind.Text, "Base URL for subagent.model. It reuses the main provider's API key unless subagent.apiKeyEnvVar is set.", c => c.Subagent?.Endpoint),
        new("subagent.apiKeyEnvVar", SettingKind.Text, "Environment variable holding the API key for subagent.model.", c => c.Subagent?.ApiKeyEnvVar),
        new("subagent.exploreMaxIterations",  SettingKind.Integer, "Round cap for /explore.",  c => Int(c.Subagent?.ExploreMaxIterations),  "20", 1, SubagentDefinitionLoader.MaxIterationsCeiling),
        new("subagent.delegateMaxIterations", SettingKind.Integer, "Round cap for /delegate.", c => Int(c.Subagent?.DelegateMaxIterations), "40", 1, SubagentDefinitionLoader.MaxIterationsCeiling),
        new("subagent.reasoningEffort", SettingKind.Text, "Reasoning effort for /explore, /locate, /delegate and their tools. Empty uses the chat's when they run on its model.",
            c => c.Subagent?.ReasoningEffort),
        new("subagent.maxParallelExplores", SettingKind.Integer, "Most explorations one subagent_explore_many call runs at once. Each is its own model loop, so a high number spends tokens and rate limit fast.",
            c => Int(c.Subagent?.MaxParallelExplores), Int(SubagentPlugin.DefaultParallelExplores), 1, SubagentPlugin.MaxParallelExploresLimit),
        new("subagent.exploreTimeoutMinutes",  SettingKind.Integer, "Time limit for /explore, in minutes.",  c => Int(c.Subagent?.ExploreTimeoutMinutes),  "8",  1, SubagentConfig.MaxTimeoutMinutes),
        new("subagent.locateTimeoutMinutes",   SettingKind.Integer, "Time limit for /locate, in minutes.",   c => Int(c.Subagent?.LocateTimeoutMinutes),   "2",  1, SubagentConfig.MaxTimeoutMinutes),
        new("subagent.delegateTimeoutMinutes", SettingKind.Integer, "Time limit for /delegate, in minutes.", c => Int(c.Subagent?.DelegateTimeoutMinutes), "15", 1, SubagentConfig.MaxTimeoutMinutes),
    ];

    /// <summary>The prefix of a header sent with requests to <c>provider.endpoint</c>: <c>provider.headers.x-litellm-tags</c>.</summary>
    public const string HeaderPrefix = "provider.headers.";

    public static SettingInfo? Find(string key)
    {
        key = key.Trim();
        if (HeaderName(key) is { } name)
            return Header(name);
        if (McpKey(key) is { } mcp)
            return McpSetting(mcp.Server, mcp.Field);
        return All.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The header a <c>provider.headers.&lt;name&gt;</c> key names, or null for any other key.</summary>
    public static string? HeaderName(string key) =>
        key.StartsWith(HeaderPrefix, StringComparison.OrdinalIgnoreCase) && key.Length > HeaderPrefix.Length
            ? key[HeaderPrefix.Length..]
            : null;

    /// <summary>The setting for one header: any name, so it's not in <see cref="All"/>.</summary>
    public static SettingInfo Header(string name) =>
        new(HeaderPrefix + name, SettingKind.Text,
            $"The {name} header, sent with every request to provider.endpoint. ${{VAR}} reads an environment variable. \"\" removes it.",
            c => c.Headers.GetValueOrDefault(name));

    /// <summary>The prefix of a saved MCP server's settings: <c>mcp.github.enabled</c>.</summary>
    public const string McpPrefix = "mcp.";

    /// <summary>The fields an MCP server's settings take, in listing order.</summary>
    public static readonly IReadOnlyList<string> McpFields = ["enabled", "enabledTools", "disabledTools", "startupTimeoutSeconds", "toolTimeoutSeconds"];

    /// <summary>The server and field an <c>mcp.&lt;server&gt;.&lt;field&gt;</c> key names, or null for any other key.</summary>
    public static (string Server, string Field)? McpKey(string key)
    {
        if (!key.StartsWith(McpPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var dot = key.LastIndexOf('.');
        if (dot <= McpPrefix.Length) return null;
        var field = McpFields.FirstOrDefault(f => f.Equals(key[(dot + 1)..], StringComparison.OrdinalIgnoreCase));
        return field is null ? null : (key[McpPrefix.Length..dot], field);
    }

    /// <summary>The setting for one field of one saved MCP server: any server, so it's not in <see cref="All"/>.</summary>
    public static SettingInfo McpSetting(string server, string field)
    {
        McpServerConfig? Of(UserConfig c) => c.McpServers.FirstOrDefault(s => s.Name.Equals(server, StringComparison.OrdinalIgnoreCase));
        static string? List(List<string>? items) => items is { Count: > 0 } ? string.Join(",", items) : null;
        var key = McpPrefix + server + "." + field;
        return field switch
        {
            "enabled" => new(key, SettingKind.Bool, $"Whether the {server} MCP server starts and offers its tools.", c => Bool(Of(c)?.Enabled), "true"),
            "enabledTools" => new(key, SettingKind.List, $"Only these {server} tools are offered, by the server's names; \"\" offers them all.", c => List(Of(c)?.EnabledTools)),
            "disabledTools" => new(key, SettingKind.List, $"{server} tools that are never offered, by the server's names.", c => List(Of(c)?.DisabledTools)),
            "startupTimeoutSeconds" => new(key, SettingKind.Integer, $"Seconds {server} gets to start.", c => Int(Of(c)?.StartupTimeoutSeconds), "60", 1, McpServerConfig.MaxTimeoutSeconds),
            _ => new(key, SettingKind.Integer, $"Seconds one {server} tool call may take; \"\" for no limit.", c => Int(Of(c)?.ToolTimeoutSeconds), null, 1, McpServerConfig.MaxTimeoutSeconds),
        };
    }

    /// <summary>Every setting with the headers and saved MCP servers <paramref name="config"/> has, for listing.</summary>
    public static IEnumerable<SettingInfo> AllFor(UserConfig config) =>
        All.Concat(config.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase).Select(Header))
           .Concat(config.McpServers.SelectMany(s => McpFields.Select(f => McpSetting(s.Name, f))));

    static string? Blank(string? v) => string.IsNullOrEmpty(v) ? null : v;
    static string? Int(int? v) => v?.ToString(CultureInfo.InvariantCulture);
    static string? Long(long? v) => v?.ToString(CultureInfo.InvariantCulture);
    static string? Num(double? v) => v?.ToString(CultureInfo.InvariantCulture);
    static string? Bool(bool? v) => v is { } b ? (b ? "true" : "false") : null;
}
