using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using fuseraft.Core;
using fuseraft.Core.Models;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.KeyStore;
using fuseraft.Infrastructure.Mcp;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Infrastructure.Tools;
using fuseraft.Orchestration;

namespace fuseraft.Cli.Commands.Repl;

// Shared types used by ReplSession, ReplCommands, and ReplTurn.
internal enum CommandOutcome { Continue, Exit, SendInput }

/// <summary>
/// Mutable holder for REPL HITL mode's on/off flag, shared between the ShellPlugin approver
/// closure (built in ReplCommand.cs before a ReplSessionContext exists) and
/// <see cref="ReplSessionContext.HitlMode"/> (toggled by <c>/hitl</c>). A plain bool can't be
/// passed by reference across that gap the way this one shared instance can.
/// </summary>
internal sealed class HitlModeState
{
    // Volatile: /hitl on|off can flip these from the input thread while a turn's tool calls read them.
    public volatile bool Enabled;

    /// <summary>
    /// <c>/hitl auto</c>: while HITL is on, skip the y/N prompt for shell commands that are provably
    /// read-only (see <see cref="ReadOnlyShellCommand"/>). Everything else — including every
    /// FileSystem write, Git write, and write-ish Http call — still asks. Off by default.
    /// </summary>
    public volatile bool AutoApproveReadOnly;

    /// <summary>True when <paramref name="command"/> must be shown to the user for a y/N decision right now.</summary>
    public bool RequiresShellApproval(string command) =>
        Enabled && !(AutoApproveReadOnly && ReadOnlyShellCommand.IsReadOnly(command));
}

internal readonly record struct CommandResult(
    CommandOutcome                 Outcome,
    string?                        InputOverride = null,
    bool                           CapturePlan   = false,
    IReadOnlyList<DataContent>?    Attachments   = null)
{
    public static readonly CommandResult Continue = new(CommandOutcome.Continue);
    public static readonly CommandResult Exit     = new(CommandOutcome.Exit);
    public static CommandResult Send(string input, bool capturePlan = false, IReadOnlyList<DataContent>? attachments = null) =>
        new(CommandOutcome.SendInput, input, capturePlan, attachments);
}

/// <summary>
/// Holds all mutable state for a REPL session. Passed explicitly to command handlers
/// and turn execution so those can be static methods with no hidden state.
/// </summary>
internal sealed class ReplSessionContext
{
    // Immutable deps
    public readonly string              Cwd;
    public string SessionId
    {
        get => _sessionId;
        set { _sessionId = value; UsedSessionIds.Add(value); }
    }
    private string _sessionId = string.Empty;

    /// <summary>Every chat this process has been, so an unsaved one's files can all be deleted when it ends.</summary>
    public HashSet<string> UsedSessionIds { get; } = [];

    /// <summary>Whether chats are saved (<c>repl.saveChats</c>); off, nothing is kept.</summary>
    public bool SaveChats => UserCfg?.Repl?.SaveChats != false;
    public readonly string              EventsPath;
    public readonly EventEmitter        Emitter;
    public readonly MemoryStore         MemoryStore;
    public readonly ChatClientFactory   Factory;
    public readonly IApiKeyStore        KeyStore;
    public readonly Dictionary<string, List<AIFunction>> ToolsByCategory;
    public readonly SubagentPlugin?     Subagent;
    public readonly UndoSnapshotStore?  UndoStore;
    public readonly bool                Verbose;

    // Shared with every IChatClient this session builds via ReplFactory.BuildClient (including
    // the ones built before this ReplSessionContext existed, so the same instance is passed in
    // here rather than created fresh), so a provider call that only survived via adaptive
    // context-trim can force a real /compact before the next turn — see
    // AgentMiddlewareBuilder's adaptive-retry loop and ReplTurn's post-turn ConsumeTrim check.
    // Mirrors CompactionCoordinator's role in `fuseraft run`.
    public readonly AdaptiveTrimTracker AdaptiveTrimTracker;
    public IReadOnlyList<AgentSkill>    Skills       { get; set; } = [];

    /// <summary>The chat's skills, found again when a skill folder changes; null with tools off.</summary>
    public ReplSkillLibrary? SkillLibrary { get; set; }

    /// <summary>The skill catalog the system prompt holds, so a new chat can swap it for the current one.</summary>
    public string? SkillsCatalogInPrompt { get; set; }

    /// <summary>The bot this chat runs as, whose tool list a skill tool added mid-chat must respect.</summary>
    public ReplBotMode? BotMode { get; set; }

    /// <summary>Skill curation of a chat /clear ended, which exit waits for.</summary>
    public Task? CurationTask { get; set; }

    /// <summary>The session's logger factory, for work a command starts (curation after /clear).</summary>
    public Microsoft.Extensions.Logging.ILoggerFactory LoggerFactory { get; init; } = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
    public TodoPlugin?                  Todo         { get; set; }
    // Todo.Version when the current user request began (see ReplTurn.ExecuteAsync): the todo
    // nudge only fires for a list the model wrote while working on this request.
    public int                          TodoVersionAtRequestStart { get; set; }

    // Owns any MCP server connections added this session via /mcp add. Created lazily on
    // first use (either loading saved servers at startup or the first /mcp add call) and
    // disposed once, on REPL exit — see ReplCommand.cs.
    public McpSessionManager? McpManager { get; set; }

    /// <summary>The user's hooks, run around tool calls and turns; null when none are set.</summary>
    public ReplHooks? Hooks { get; init; }

    /// <summary>What a sessionStart hook printed, added to the next message sent.</summary>
    public string? PendingHookContext { get; set; }

    /// <summary>The last /review's findings, added to the next message sent so it can refer to them.</summary>
    public string? PendingReview { get; set; }

    /// <summary>Tasks handed to the background with /delegate --background.</summary>
    public List<BackgroundTask> BackgroundTasks { get; } = [];

    // HITL approval for a plugin's actions, by plugin name — what an MCP server's tools are put behind when
    // /mcp add or /mcp login connects one mid-session (see ReplMcpApproval).
    public Func<string, Func<string, string, Task<bool>>>? ApproveToolAction { get; set; }

    // --yolo (or repl.yolo): the session runs unattended, so a turn that hits a limit stops rather than asking.
    public bool Yolo { get; set; }

    /// <summary>The container shell commands run in, or null when they run on this machine.</summary>
    public fuseraft.Infrastructure.Plugins.ContainerShell? ShellContainer { get; init; }

    /// <summary>The folders beyond the launch folder the tools may use (<c>--include</c> and approved grants).</summary>
    public Func<IReadOnlyList<string>> IncludedRoots { get; init; } = () => [];

    // The session's --provider/--endpoint, kept across /model and resume; null uses the config's.
    public ConnectionOverride? Connection { get; set; }

    // Where oversized tool results go instead of the conversation (see WrapTool) — kept so tools that
    // join mid-session, from /mcp add or /mcp login, are wrapped like the ones registered at startup.
    public fuseraft.Infrastructure.Tools.ToolResultArtifactStore? ToolArtifactStore { get; set; }

    /// <summary>
    /// Every REPL tool's wrapping: <see cref="ToolResultLoggingFilter"/> (inner) emits tool_call/tool_result/tool_error
    /// events with the raw result, then <see cref="ToolResultOffloadFilter"/> (outer) replaces an oversized result with a
    /// compact stub and emits artifact_created when it does.
    /// </summary>
    internal static AIFunction WrapTool(AIFunction tool, EventEmitter emitter, fuseraft.Infrastructure.Tools.ToolResultArtifactStore store, ReplHooks? hooks = null) =>
        new ToolResultOffloadFilter(new ToolResultLoggingFilter(hooks?.Wrap(tool) ?? tool, emitter), store);

    // Mutable provider state (may be replaced by /provider setup)
    private string _modelId = string.Empty;
    public string ModelId
    {
        get => _modelId;
        set
        {
            _modelId = value;
        }
    }

    // Working token budget for history trimming (TrimHistory) and the /context, /compact,
    // and context-warning displays — derived from ModelId (and UserCfg.Repl.ContextBudget, if set)
    // so a large-context model isn't held to the same ceiling as a small-context local model.
    // Recomputed automatically whenever ModelId is (re)assigned, including on /provider setup,
    // /model switch, and session resume. Relies on UserCfg already being current at that point
    // — the constructor below sets UserCfg before ModelId for this reason, and every later
    // reassignment site that changes both (e.g. /provider setup) must preserve that order.
    public int ContextTokenBudget => ModelContextWindow.GetBudget(_modelId, UserCfg?.Repl?.ContextBudget);

    /// <summary>Per-turn read_file budget in chars, derived from <see cref="ContextTokenBudget"/>.</summary>
    public int ReadBudgetChars => ModelContextWindow.GetReadBudgetChars(ContextTokenBudget);

    public ModelConfig ModelConfig { get; set; }
    public UserConfig? UserCfg     { get; set; }
    public IChatClient Client      { get; set; }

    // Low-iteration client used during /execute steps. Initialized on first use so the
    // extra factory.Create() call is skipped in sessions that never run /execute.
    private IChatClient? _stepClient;
    public  IChatClient  StepClient
    {
        get => _stepClient ??= ReplFactory.BuildClient(
                   ModelConfig, Factory, ToolsByCategory.Count > 0,
                   AdaptiveTrimTracker, Emitter, ReplTurn.StepIterationLimit, GetRequestTools());
        set => _stepClient = value;
    }

    // Tool state
    public readonly HashSet<string> DisabledCategories = new(StringComparer.OrdinalIgnoreCase);
    // Single tools turned off (/tools disable git_push, the panel's tools menu, repl.disabledTools).
    public readonly HashSet<string> DisabledTools = new(StringComparer.OrdinalIgnoreCase);
    // Optional plugins --plugins turned on for this run: /tools reset keeps them on, as the chat started with them.
    public IReadOnlySet<string> FlagPlugins { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    // The project's repl.disabledTools: chats here start with them off, /tools reset keeps them off, /tools save leaves them out.
    public IReadOnlyList<string> ProjectDisabledTools { get; set; } = [];
    // The project's approved repl.plugins: on like --plugins, but /tools save leaves them out.
    public IReadOnlyList<string> ProjectPlugins { get; init; } = [];
    // The project's repl.maxTurnInputTokens, which only lowers the user's cap, and its approved memory.model.
    public int? ProjectMaxTurnInputTokens { get; set; }
    public string? ProjectMemoryModel { get; set; }
    // The project's approved mcpServers, for /mcp to say where one came from and to reconnect it.
    public IReadOnlyList<McpServerConfig> ProjectMcpServers { get; init; } = [];
    public ChatOptions? ChatOptions;

    // Per-plugin capability restrictions set via /tools restrict, using the same
    // PluginCapabilityMap vocabulary (read/write/delete/run/...) and the same enforcement
    // function (PluginCapabilityMap.IsAllowed) as AgentConfig.Capabilities in orchestration.
    // Keys are plugin names ("FileSystem", "Shell", "Git", "Http", ...); values are the
    // capability tags still allowed for that plugin. Filtering is done per-tool by
    // PluginCapabilityMap.GetPlugin(toolName) rather than by which REPL category dictionary
    // key currently holds the tool — so restricting "Git" also covers Git tools sitting in
    // the "Extended" category bucket. /safe-mode uses the same GetPlugin ownership check
    // (see PassesSafeMode) in addition to disabling the Shell/Git/Http category keys.
    public readonly Dictionary<string, List<string>> CapabilityRestrictions =
        new(StringComparer.OrdinalIgnoreCase);

    // Plugin names closed off by /safe-mode. Category-key disable covers the curated Core
    // buckets; PassesSafeMode covers the same plugins' tools wherever they sit — including
    // the Extended bucket — via PluginCapabilityMap.GetPlugin, without touching
    // CapabilityRestrictions (so a prior /tools restrict on Shell/Git/Http is preserved
    // across safe-mode on/off rather than wiped and needing restore).
    public static readonly string[] SafeModePlugins = ["Shell", "Git", "Http"];

    // Conversation
    public readonly List<ChatMessage> History;
    public readonly ConversationCompactor? Compactor;

    // Plan/execution
    public PlanStep[]?                                CurrentPlan;
    // The raw text passed to /plan <task> — kept alongside CurrentPlan/ExecutionQueue so the
    // adversarial-mode critic can judge each step against what the user actually asked for,
    // not just the plan's own (possibly drifted) per-step description.
    public string?                                    CurrentPlanRequest;
    public readonly Queue<(PlanStep Step, int Total)> ExecutionQueue = new();

    // Halted plan state — set when a step fails, cleared by /recover or /resume
    public (PlanStep Step, int Total)?                HaltedAt;
    public readonly Queue<(PlanStep Step, int Total)> HaltedRemaining = new();
    public List<string>                               HaltedToolCalls = [];
    public string?                                    RecoveryHint;

    // The most recent finished /goal run, so /goal resume can pick up where it stopped. Cleared
    // alongside the conversation it belongs to (/clear, /rewind, session restore).
    public GoalRecord? LastGoal;

    // Non-fatal problems from loading user-defined subagent files, shown by /agents.
    public IReadOnlyList<string> AgentProblems { get; set; } = [];

    // JSON bridge mode (set when running inside VS Code webview panel)
    public bool JsonMode;

    /// <summary>Set under <c>fuseraft exec</c>: the one task to run, and where its result goes.</summary>
    public ExecRun? Exec;

    // Startup display options, captured once so /clear can redraw the same header
    // (see MessageRenderer.RenderReplHeader) it printed at launch.
    public bool NoBanner;
    public int  MemoryCount;

    // Safe mode
    public bool             SafeMode;

    /// <summary>
    /// Messages the user sent while the REPL works (full-screen REPL or VS Code panel); a turn reads them after its next
    /// tool results, or when it starts if they came between turns.
    /// </summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Interjections { get; } = new();

    /// <summary>"Always" answers to approvals, for /approvals; null in a session built without them (tests).</summary>
    public ReplApprovals? Approvals { get; init; }

    /// <summary>What the user sent during the last turn that it ended before reading; it starts the next turn.</summary>
    public string? CarriedInput;

    /// <summary>How many tokens the last turn added to the context, for the status line's guess at whether the next one compacts.</summary>
    public int LastTurnGrowth;

    /// <summary>Lines each pending file write adds and removes, by full path, from its approval check; for the full-screen REPL's ✎ lines.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, (int Added, int Removed)> FileWriteStats { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Each pending file write's before and after text, by full path; kept only for a bridge client that asked for diffs.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, (string Old, string New)> FileWriteDiffs { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string>? PreSafeDisabled;

    // HITL (human-in-the-loop) mode — when on, every shell command, FileSystem write/delete,
    // Git write, and write-ish Http call asks for y/N approval via the same
    // IHumanApprovalService.PromptShellCommandAsync/PromptToolActionAsync gates
    // `fuseraft run --hitl` already uses (see OrchestratorBuilder.ResolveSecurityConfig). The
    // flag lives in a separate shared object rather than a plain bool here because
    // ShellPlugin/FileSystemPlugin/GitPlugin/HttpPlugin are constructed before this
    // ReplSessionContext exists (see ReplCommand.cs) — their approver closures capture Hitl
    // directly, and this property just proxies to the same storage so /hitl can toggle it live.
    public readonly HitlModeState Hitl;
    public bool HitlMode
    {
        get => Hitl.Enabled;
        set => Hitl.Enabled = value;
    }

    // Adversarial mode — critic agent reviews each /execute step result
    public bool AdversarialMode;

    // Set by HandleStepResult when a step passed using only inspect (read-only) tools.
    // RunLoopAsync uses these to inject tool outputs into history so subsequent steps can see them.
    public bool LastStepWasInspectOnly;
    public List<(string ToolName, string Output)>? LastStepInspectResults;

    // Max output tokens (0 = provider default)
    public int MaxOutputTokens;

    // Sampling knobs (null = provider default). Set via /temperature, /top-p, /seed.
    public double? Temperature;
    public double? TopP;
    public long?   Seed;

    // Context growth tracking
    public int              PrevCtxEstimate;
    public readonly List<int> TurnTokenDeltas = [];
    public int              PrevTurnTokenEstimate;

    // Actual provider-reported token usage, summed across every LLM round trip since this chat
    // started here (including tool-call continuations within a turn). Reflects real billed
    // usage, so unlike the estimates above it is never reset by /rewind or /compact; /clear
    // starts a new chat, so it starts these again too.
    public long CumulativeInputTokens;
    public long CumulativeOutputTokens;

    // Prompt tokens served from cache, summed the same way as the two counters above. See
    // AnthropicPromptCachingChatClient and CacheUsageBackfillChatClient for how each provider
    // family reports this into UsageDetails.AdditionalCounts.
    public long CumulativeCacheReadTokens;
    /// <summary>What this session's model calls cost, in dollars; null until a call with a known price.</summary>
    /// <summary>The session's language servers, when <c>lsp.servers</c> names any.</summary>
    public fuseraft.Infrastructure.Lsp.LspManager? Lsp { get; set; }

    /// <summary>The Browser tools, whose Chrome is closed when the session ends.</summary>
    public BrowserPlugin? Browser { get; set; }

    public decimal? CumulativeCostUsd;
    public long CumulativeCacheWriteTokens;
    /// <summary>Model calls whose model had no price, so the cost leaves them out.</summary>
    public int UnpricedCalls;

    // Real input-token count reported by the provider for the *first* LLM call of the most
    // recently completed turn (i.e. before that turn's own tool round trips inflated the
    // request) — the exact size of everything sent to the model as that turn began. Set to
    // null whenever a turn completes without any UsageContent (provider doesn't report usage,
    // e.g. Ollama), so /context falls back cleanly to the char-based estimate rather than
    // showing a stale number from an earlier turn.
    public int? LastActualContextTokens;

    // Session lifecycle
    public DateTime StartedAt { get; set; }
    public string?  Title;
    // Set when /title changes the title; it may have run mid-turn, after the turn's last save.
    public volatile bool TitleUnsaved;
    // Generated from the first exchange (see ReplAutoTitle); shown when Title is null.
    public string? AutoTitle;
    // Set by repl --bot: the bot whose session this is (ReplSessionSnapshot.Bot).
    public string? Bot;
    // Set by repl --profile, or kept from the resumed chat: null for coding, "work" for work (ReplProfile).
    public string? Profile { get; init; }
    public bool    AutoTitleStarted;
    // Bumped by /clear and /switch, so a title still being generated for the old conversation is dropped.
    public volatile int AutoTitleGeneration;
    // True while the REPL waits for the user's next message.
    public volatile bool AwaitingInput;
    public int  TurnIndex              = 0;
    public int  LastExtractedTurnIndex = -1;
    public bool PendingSave;

    // Whether the current API key was actually persisted to an OS keychain (true unless the
    // wizard ran with no keychain available, in which case the key is memory-only for this
    // process and ReplTurn's deferred-save message must not claim otherwise).
    public bool KeyStored = true;

    // One-time context-warning flag; reset by /clear and /compact so the hint
    // fires once again if the user compacts and then fills context again.
    public bool ContextWarningShown;

    // Ctrl+C interception for in-flight requests only
    public CancellationTokenSource? ActiveCts;

    // JsonMode only — see ReplStdinPump for why this exists (Windows has no way to deliver a
    // real SIGINT to a child process, so "Stop" arrives as an in-band stdin message instead).
    public ReplStdinPump? StdinPump;

    // History-aware line reader (shared across turns so history persists)
    public readonly ReplLineReader LineReader = new();

    // State for the `!<command>` shell escape (see ReplShellEscape). Starts at the REPL's
    // launch directory and is tracked independently of Directory.GetCurrentDirectory() (which
    // this process never changes) so a `!cd <dir>` persists across later `!` invocations the
    // way a real shell's cwd would, even though each command still runs in its own process.
    public string  ShellCwd         { get; set; }
    public string? PrevShellCwd     { get; set; }
    public string? LastShellCommand { get; set; }
    
    // Turn-scoped plugin state that must be cleared before each new REPL turn.
    public readonly List<ITurnResettable> TurnResettables = [];

    /// <summary>Tunable thresholds from the global config's <c>repl</c> section; re-read after <c>/provider setup</c> swaps <see cref="UserCfg"/>.</summary>
    internal ReplLimits Limits => ReplLimits.From(UserCfg?.Repl).CappedAt(ProjectMaxTurnInputTokens);

    public ReplSessionContext(
        string cwd, string sessionId, DateTime startedAt, string modelId, ModelConfig modelConfig,
        UserConfig? userCfg, IChatClient client, ChatClientFactory factory,
        IApiKeyStore keyStore, EventEmitter emitter, string eventsPath,
        MemoryStore memoryStore, Dictionary<string, List<AIFunction>> toolsByCategory,
        string systemPrompt, bool pendingSave, AdaptiveTrimTracker adaptiveTrimTracker,
        bool verbose = false,
        SubagentPlugin? subagent = null, ConversationCompactor? compactor = null,
        UndoSnapshotStore? undoStore = null, HitlModeState? hitlState = null)
    {
        Hitl            = hitlState ?? new HitlModeState();
        Cwd             = cwd;
        ShellCwd        = cwd;
        SessionId       = sessionId;
        StartedAt       = startedAt;
        UserCfg         = userCfg;
        DeferredTools   = new DeferredTools(finder => new ToolResultLoggingFilter(finder, emitter))
        {
            Threshold = userCfg?.Repl?.DeferTools ?? DeferredTools.DefaultThreshold,
        };
        DeferredTools.OnLoaded = () => ChatOptions = BuildChatOptions();
        Temperature     = userCfg?.Sampling?.Temperature;
        TopP            = userCfg?.Sampling?.TopP;
        Seed            = userCfg?.Sampling?.Seed;
        MaxOutputTokens = userCfg?.Sampling?.MaxOutputTokens ?? 0;
        ModelId         = modelId;
        ModelConfig     = modelConfig;
        Client          = client;
        Factory         = factory;
        KeyStore        = keyStore;
        Emitter         = emitter;
        EventsPath      = eventsPath;
        MemoryStore     = memoryStore;
        ToolsByCategory = toolsByCategory;
        Subagent        = subagent;
        UndoStore       = undoStore;
        PendingSave     = pendingSave;
        Verbose         = verbose;
        History         = [new ChatMessage(ChatRole.System, systemPrompt)];
        ChatOptions     = BuildChatOptions();
        Compactor       = compactor;
        AdaptiveTrimTracker = adaptiveTrimTracker;
    }

    public void ResetPlanState()
    {
        ExecutionQueue.Clear();
        CurrentPlan = null;
        CurrentPlanRequest = null;
        HaltedAt = null;
        HaltedRemaining.Clear();
        HaltedToolCalls.Clear();
        RecoveryHint = null;
    }

    /// <summary>Every tool the model may use now, whether or not its schema is sent (see <see cref="GetRequestTools"/>).</summary>
    public List<AIFunction> GetActiveTools() => [.. GetActiveToolsWithServer().Select(t => t.Tool)];

    /// <summary>The tools a request sends: the active ones, less the MCP tools <see cref="DeferredTools"/> holds back.</summary>
    public List<AIFunction> GetRequestTools() => DeferredTools.Select(GetActiveToolsWithServer());

    /// <summary>Holds back MCP tool schemas past <c>repl.deferTools</c> until the model loads them with find_tools.</summary>
    public DeferredTools DeferredTools { get; }

    /// <summary>
    /// Starts a restored conversation with the deferred tools it already called loaded, so their calls in its history
    /// still name tools the request sends.
    /// </summary>
    public void RestoreLoadedTools()
    {
        DeferredTools.Reset();
        DeferredTools.MarkLoaded(History.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.Name));
        ChatOptions = BuildChatOptions();
    }

    private List<(AIFunction Tool, string? Server)> GetActiveToolsWithServer()
    {
        var tools = ToolsByCategory
            .Where(kv => !DisabledCategories.Contains(kv.Key))
            .SelectMany(kv => kv.Value
                .Where(f => !DisabledTools.Contains(f.Name) && IsToolAllowed(f.Name) && PassesSafeMode(kv.Key, f))
                // Anthropic's own search only exists on Anthropic's API: after /model to another provider it's gone.
                .Where(f => !HostedWebSearchFunction.Is(f) || HostedWebSearchFunction.Supports(ModelConfig.Provider))
                .Select(f => (Server: McpServerOf(kv.Key), Tool: f)))
            .ToList();
        // Disambiguate keeps one tool per input, in order.
        var named = McpToolNames.Disambiguate([.. tools.Select(t => (t.Server, t.Tool))]);
        return [.. named.Select((tool, i) => (tool, tools[i].Server))];
    }

    // An MCP server's tools sit under "mcp:<server>"; every other category is built in.
    private static string? McpServerOf(string category) =>
        category.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase) ? category["mcp:".Length..] : null;

    /// <summary>
    /// Safe mode's check for an MCP server's tools, which no capability map names: like Http, a server can reach
    /// anything, so only the tools it marks read-only (MCP's <c>readOnlyHint</c>) stay, as read-only built-in tools do.
    /// </summary>
    public bool PassesSafeMode(string category, AIFunction tool) =>
        !SafeMode || !category.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase) || ReplMcpApproval.IsReadOnly(tool);

    /// <summary>True when the tool passes both safe-mode and capability-restriction gates.</summary>
    public bool IsToolAllowed(string toolName) =>
        PassesSafeMode(toolName) && PassesCapabilityRestriction(toolName);

    /// <summary>
    /// When safe mode is on, reject tools owned by Shell/Git/Http regardless of which
    /// <see cref="ToolsByCategory"/> bucket holds them — same GetPlugin ownership check
    /// <c>/tools restrict</c> uses, so Extended-bucket tools like <c>git_push</c> and
    /// <c>shell_run_background</c> are covered. FileSystem-owned tools are never blocked
    /// here; safe-mode has never claimed to touch FileSystem.
    /// </summary>
    public bool PassesSafeMode(string toolName)
    {
        if (!SafeMode) return true;
        var plugin = PluginCapabilityMap.GetPlugin(toolName);
        // No capability-map entry (MCP tools, …) — not a Shell/Git/Http built-in.
        if (plugin is null) return true;
        return !SafeModePlugins.Contains(plugin, StringComparer.OrdinalIgnoreCase);
    }

    public bool PassesCapabilityRestriction(string toolName)
    {
        if (CapabilityRestrictions.Count == 0) return true;
        var plugin = PluginCapabilityMap.GetPlugin(toolName);
        // No capability-map entry (MCP tools, plugins with no fine-grained tags) — not
        // restrictable, so it's unaffected by any /tools restrict declared so far.
        if (plugin is null) return true;
        // This tool's owning plugin has no restriction declared — pass through.
        if (!CapabilityRestrictions.TryGetValue(plugin, out var allowed)) return true;
        return PluginCapabilityMap.IsAllowed(toolName, allowed);
    }

    public void BeginTurn()
    {
        foreach (var resettable in TurnResettables)
            resettable.BeginTurn();
    }

    public ChatOptions? BuildChatOptions()
    {
        var active = GetRequestTools();
        var hasTools = active.Count > 0;
        var hasMax   = MaxOutputTokens > 0;
        var hasTemp  = Temperature is not null;
        var hasTopP  = TopP is not null;
        var hasSeed  = Seed is not null;
        if (!hasTools && !hasMax && !hasTemp && !hasTopP && !hasSeed) return null;
        var opts = new ChatOptions();
        if (hasTools) opts.Tools = active.Cast<AITool>().ToList();
        if (hasMax)   opts.MaxOutputTokens = MaxOutputTokens;
        if (hasTemp)  opts.Temperature = (float)Temperature!.Value;
        if (hasTopP)  opts.TopP = (float)TopP!.Value;
        if (hasSeed)  opts.Seed = Seed!.Value;
        return opts;
    }

    /// <summary>Scans the skill folders again if one changed, and brings the chat up to date. True when one changed.</summary>
    public async Task<bool> RefreshSkillsAsync(CancellationToken cancellationToken, bool force = false)
    {
        if (SkillLibrary is not { } library) return false;
        bool changed;
        try { changed = await library.RefreshAsync(cancellationToken, force); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
        SyncSkills();
        return changed;
    }

    /// <summary>
    /// Takes the library's latest scan, which a skill tool may have made mid-turn: the skill list, the $ completions,
    /// and the skill tools, added once the first skill appears in a chat that started with none.
    /// </summary>
    public void SyncSkills()
    {
        if (SkillLibrary is not { } library) return;
        Skills = library.Skills;
        LineReader.SetSkillSlugs([.. library.Skills.Select(s => s.Frontmatter.Name)]);
        if (library.Tools.Count == 0 || ToolsByCategory.ContainsKey("Skills")) return;
        ToolsByCategory["Skills"] = [.. library.Tools];
        BotMode?.ApplyTools(ToolsByCategory, DisabledCategories, DisabledTools);
        ChatOptions = BuildChatOptions();
    }

    /// <summary>
    /// Puts the current skill catalog in the system prompt, for a chat starting afresh (/clear, /switch), whose
    /// request prefix is new anyway. The model then knows every skill without a change note.
    /// </summary>
    public async Task UpdateSkillCatalogAsync(CancellationToken cancellationToken)
    {
        if (SkillLibrary is not { } library) return;
        await RefreshSkillsAsync(cancellationToken);
        var catalog = library.Catalog;
        var index   = History.FindIndex(m => m.Role == ChatRole.System);
        if (catalog != SkillsCatalogInPrompt && index >= 0 && History[index].Text is { } text)
        {
            var updated = SkillsCatalogInPrompt is { } old && text.Contains("\n\n" + old, StringComparison.Ordinal)
                ? text.Replace("\n\n" + old, catalog is null ? string.Empty : "\n\n" + catalog, StringComparison.Ordinal)
                : catalog is null ? text : text + "\n\n" + catalog;
            History[index] = new ChatMessage(ChatRole.System, updated);
            SkillsCatalogInPrompt = catalog;
        }
        library.MarkModelTold();
    }

    public int EstimateTokens() =>
        History.Sum(m => TokenEstimator.EstimateTokens(m.Contents.Sum(AgentContextCompactionFilters.EstimateContentChars))) +
        GetRequestTools().Sum(t => TokenEstimator.EstimateTokens(t.JsonSchema.GetRawText().Length));
}
