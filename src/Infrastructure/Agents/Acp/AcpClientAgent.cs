using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using fuseraft.Core.Exceptions;
using fuseraft.Core.Models.Agents;
using fuseraft.Infrastructure.Acp;
using fuseraft.Infrastructure.Chat;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace fuseraft.Infrastructure.Agents.Acp;

/// <summary>
/// An agent that is another program speaking the Agent Client Protocol, with fuseraft as its client. The program is
/// started on the first turn and kept for the run, so it remembers its own work between turns. Each turn sends what it
/// hasn't seen yet as one prompt; its permission requests, file requests and terminals go through <see cref="AcpGovernor"/>.
/// </summary>
public sealed class AcpClientAgent : AIAgent, IAsyncDisposable
{
    public const int ProtocolVersion = 1;

    private readonly AcpAgentConfig _config;
    private readonly string _name;
    private readonly string _cwd;
    private readonly AcpGovernor _governor;
    private readonly Func<AcpTransport> _connect;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _turnLock = new(1, 1);

    private AcpTransport? _transport;
    private AcpConnection? _connection;
    private Task? _reading;
    private string? _sessionId;
    private Turn? _turn;
    private AcpTerminals? _terminals;

    private sealed class Turn
    {
        public readonly StringBuilder Text = new();
        public readonly List<AcpToolUse> Uses = [];
        public readonly List<string> Violations = [];
        public readonly object Gate = new();
        // The running total the agent's last usage_update reported this turn, for agents that report no usage per prompt.
        public long? CumulativeTokens;
        // The running cost the agent's last usage_update reported (Claude Code's: its session's total so far).
        public decimal? CumulativeCost;
    }

    private readonly Dictionary<string, JsonObject> _toolCalls = [];
    private long? _cumulativeTokens;
    private decimal? _cumulativeCost;

    // The policy fuseraft's PreToolUse hook enforces in a Claude Code session, and where the hook reports refusals.
    private readonly SecurityConfig? _security;
    private string? _policyDir;
    private long _decisionsRead;

    public AcpClientAgent(AcpAgentConfig config, string name, string cwd, AcpGovernor governor,
        Func<AcpTransport>? connect = null, ILogger? logger = null, SecurityConfig? security = null,
        Func<IReadOnlyList<string>>? artifactWrites = null)
    {
        _config   = config;
        _name     = name;
        _cwd      = cwd;
        _governor = governor;
        _logger   = logger;
        _security = security;
        if (connect is null)
        {
            _sandboxFor = () => AcpSandbox.For(config, name, cwd, security, logger, artifacts: artifactWrites?.Invoke());
            _checkHook  = !OperatingSystem.IsWindows();
        }
        _connect  = connect ?? (() => AcpTransport.Start(config, name, cwd, logger, Sandbox()));
    }

    // The OS sandbox the agent runs in, made once, so the hook check runs in the same one.
    private readonly Func<Plugins.OsSandbox?>? _sandboxFor;
    private Plugins.OsSandbox? _sandbox;
    private bool _sandboxMade;
    private readonly bool _checkHook;
    private string? _policyPath;

    private Plugins.OsSandbox? Sandbox()
    {
        if (!_sandboxMade) { _sandbox = _sandboxFor?.Invoke(); _sandboxMade = true; }
        return _sandbox;
    }

    private string? DecisionsPath => _policyDir is null ? null : Path.Combine(_policyDir, "decisions.jsonl");

    /// <summary>
    /// The session/new <c>_meta</c>: the configured one, plus fuseraft's hook in Claude Code's settings so that the tool calls
    /// it makes without asking (reads, read-only commands) are checked too. Other agents ignore <c>claudeCode</c>.
    /// </summary>
    private JsonObject? SessionMeta()
    {
        var configured = _config.SessionMeta is { ValueKind: JsonValueKind.Object } meta ? JsonNode.Parse(meta.GetRawText()) as JsonObject : null;
        if (_security is null) return configured;

        configured = WithSettingsFileRead(configured);
        // Under the temp folder the OS sandbox keeps, so the hook can read the policy and record refusals from inside it.
        _policyDir = Path.Combine(Core.FuseraftPaths.SystemTempRoot, "govern-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_policyDir);
        var policyPath = _policyPath = Path.Combine(_policyDir, "policy.json");
        Directory.CreateDirectory(ClaudeCodeHook.UnpackFolder);
        var security   = _security with { FileSystemSandboxPath = _cwd };
        File.WriteAllText(policyPath, JsonSerializer.Serialize(new GovernPolicy { Security = security, Agent = _name, DecisionsPath = DecisionsPath }, GovernPolicy.Json));

        return ClaudeCodeHook.WithHook(configured, policyPath)
            ?? throw new AgentSetupException($"Agent '{_name}': couldn't add fuseraft's hook to claudeCode.options.settings.");
    }

    /// <summary>
    /// <paramref name="meta"/> with Claude Code's settings given as a file (<c>claudeCode.options.settings: "path.json"</c>) read in,
    /// so the hook can be added to them. A file that can't be read stops the agent: it would otherwise run unhooked.
    /// </summary>
    internal JsonObject? WithSettingsFileRead(JsonObject? meta)
    {
        if (meta?["claudeCode"]?["options"] is not JsonObject options || options["settings"] is not JsonValue value
            || !value.TryGetValue<string>(out var file)) return meta;
        var path = Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(_cwd, file));
        try
        {
            options["settings"] = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                ?? throw new JsonException("the file doesn't hold a JSON object");
            return meta;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new AgentSetupException(
                $"Agent '{_name}': couldn't read claudeCode.options.settings file '{path}' ({ex.Message}); fuseraft adds its hook to those settings, so the agent doesn't start without them.", ex);
        }
    }

    // Folds the hook's refusals since the last turn into the run's events and audit chain.
    private void ReadHookDecisions()
    {
        if (DecisionsPath is not { } path || !File.Exists(path)) return;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Seek(_decisionsRead, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            var complete = text.LastIndexOf('\n') + 1;
            _decisionsRead += System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(0, complete));
            foreach (var line in text[..complete].Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (JsonSerializer.Deserialize<GovernDecision>(line, GovernPolicy.Json) is { } d)
                    _governor.RecordRefusal(d.Tool, d.Target, d.Reason);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger?.LogWarning(ex, "Couldn't read the refusals fuseraft's hook recorded for agent '{Agent}'.", _name);
        }
    }

    public override string? Name => _name;

    /// <summary>The ACP session id the agent gave, once started.</summary>
    public string? SessionId => _sessionId;

    protected override async Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages, AgentSession? session = null,
        AgentRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        await _turnLock.WaitAsync(cancellationToken);
        try
        {
            var firstTurn = _connection is null;
            if (firstTurn) await StartAsync(cancellationToken);

            var turn = new Turn();
            _turn = turn;
            var prompt = BuildPrompt(messages.ToList(), _name, firstTurn);
            // The agent writes with its own tools too, so what it changed is found on disk; see WorkspaceSnapshot.
            var before = _governor.TracksChanges ? await WorkspaceSnapshot.TakeAsync(_cwd, _logger, cancellationToken) : null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(_config.TimeoutSeconds));

                var request = _connection!.RequestAsync("session/prompt", new JsonObject
                {
                    ["sessionId"] = _sessionId,
                    ["prompt"]    = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt }),
                });

                JsonNode? result;
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (timeout.Token.Register(() => cancelled.TrySetResult()))
                {
                    if (await Task.WhenAny(request, cancelled.Task) != request)
                    {
                        await _connection.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = _sessionId });
                        _terminals?.StopAll();
                        var settled = await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None));
                        cancellationToken.ThrowIfCancellationRequested();
                        if (settled != request)
                            throw new TimeoutException($"Agent '{_name}' didn't answer a cancel within 10 seconds of its {_config.TimeoutSeconds}s turn limit.");
                        throw new TimeoutException($"Agent '{_name}' ran past its {_config.TimeoutSeconds}s turn limit (acpAgent.timeoutSeconds) and was cancelled.");
                    }
                    result = await request;
                }

                var stopReason = result?["stopReason"]?.GetValue<string>() ?? "end_turn";
                var response = Respond(turn, stopReason);
                response.Usage = UsageOf(result, turn.CumulativeTokens, _cumulativeTokens);
                if (CostOf(turn.CumulativeCost, _cumulativeCost) is { } cost)
                    (response.Usage ??= new UsageDetails { InputTokenCount = 0, OutputTokenCount = 0, TotalTokenCount = 0 }).SetCost(cost, reported: true);
                if (turn.CumulativeTokens is { } total) _cumulativeTokens = total;
                if (turn.CumulativeCost is { } spent) _cumulativeCost = spent;
                return response;
            }
            finally
            {
                ReadHookDecisions();
                // Also after a timeout or failure: what the agent changed before it stopped is still on disk.
                if (before is not null && await WorkspaceSnapshot.TakeAsync(_cwd, _logger, CancellationToken.None) is { } after)
                {
                    List<string> written;
                    lock (turn.Gate)
                        written = [.. turn.Uses.Where(u => u.Name == "write_file").Select(u => u.Arguments.TryGetValue("path", out var p) ? p?.ToString() : null).OfType<string>()];
                    _governor.RecordFileChanges(after.ChangesSince(before), written);
                }
            }
        }
        catch (AcpException ex)
        {
            throw new AgentSetupException($"Agent '{_name}' (acpAgent '{_config.Command}') failed its turn: {ex.Message}", ex);
        }
        finally
        {
            _turn = null;
            _turnLock.Release();
        }
    }

    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(IEnumerable<ChatMessage> messages,
        AgentSession? session = null, AgentRunOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await RunCoreAsync(messages, session, options, cancellationToken);
        foreach (var update in response.ToAgentResponseUpdates())
            yield return update;
    }

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<AgentSession>(new AcpAgentSession());

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(AgentSession session, JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(JsonSerializer.SerializeToElement(new { }));

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(JsonElement serializedState, JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<AgentSession>(new AcpAgentSession());

    private sealed class AcpAgentSession : AgentSession;

    private async Task StartAsync(CancellationToken ct)
    {
        _transport  = _connect();
        _connection = new AcpConnection(_transport.FromAgent, _transport.ToAgent)
        {
            OnRequest      = HandleRequestAsync,
            OnNotification = HandleNotification,
        };
        _reading   = Task.Run(_connection.RunAsync, CancellationToken.None);
        _terminals = new AcpTerminals(_governor, _config.TimeoutSeconds, NoteUse);

        var init = await WithStartupTimeout(_connection.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"]    = ProtocolVersion,
            ["clientCapabilities"] = _governor.ClientCapabilities(),
            ["clientInfo"]         = new JsonObject { ["name"] = "fuseraft", ["version"] = typeof(AcpClientAgent).Assembly.GetName().Version?.ToString(3) },
        }), "initialize", ct);
        var version = init?["protocolVersion"] is JsonValue v && v.TryGetValue(out int pv) ? pv : ProtocolVersion;
        if (version != ProtocolVersion)
            throw new AgentSetupException($"Agent '{_name}' speaks ACP version {version}; fuseraft speaks version {ProtocolVersion}.");

        var newSession = new JsonObject { ["cwd"] = _cwd, ["mcpServers"] = new JsonArray() };
        if (SessionMeta() is { } meta) newSession["_meta"] = meta;
        if (_checkHook && _policyPath is { } policy
            && await HookProblemAsync(ClaudeCodeHook.Command(policy), _cwd, Sandbox(), _config.Env, ct) is { } problem)
            throw new AgentSetupException($"Agent '{_name}': fuseraft's policy hook doesn't work in the agent's sandbox, so its tool calls " +
                $"wouldn't be checked. The hook {problem}");
        var created = await WithStartupTimeout(_connection.RequestAsync("session/new", newSession), "session/new", ct);
        _sessionId = created?["sessionId"]?.GetValue<string>()
            ?? throw new AgentSetupException($"Agent '{_name}' answered session/new without a sessionId.");

        var modes   = created?["modes"] as JsonObject;
        var current = modes?["currentModeId"]?.GetValue<string>();
        var target  = ChooseMode(_config.Mode, current, (modes?["availableModes"] as JsonArray ?? [])
            .Select(m => m?["id"]?.GetValue<string>()).OfType<string>().ToList());
        if (target is not null && target != current)
            await WithStartupTimeout(_connection.RequestAsync("session/set_mode", new JsonObject { ["sessionId"] = _sessionId, ["modeId"] = target }), "session/set_mode", ct);
        else if (target is null && current is not null && AutoApproving.Contains(current))
            _logger?.LogWarning("Agent '{Agent}' runs in mode '{Mode}', which approves actions without asking, and offers no mode that asks; fuseraft's policy sees only what it still asks about.", _name, current);
    }

    // Modes in which an agent approves its own actions, so its permission requests (fuseraft's say) mostly stop.
    private static readonly HashSet<string> AutoApproving = new(StringComparer.OrdinalIgnoreCase)
        { "auto", "bypassPermissions", "acceptEdits", "dontAsk", "yolo", "auto-edit", "autoEdit", "full-access" };

    private static readonly string[] AskingModes = ["default", "ask", "manual"];

    /// <summary>The mode to switch to: the configured one, else an asking mode when the current one approves on its own.</summary>
    internal static string? ChooseMode(string? configured, string? current, IReadOnlyList<string> available)
    {
        if (configured is not null) return configured;
        if (current is null || !AutoApproving.Contains(current)) return null;
        return AskingModes.FirstOrDefault(m => available.Contains(m, StringComparer.OrdinalIgnoreCase));
    }

    private async Task<JsonNode?> WithStartupTimeout(Task<JsonNode?> request, string step, CancellationToken ct)
    {
        var done = await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(60), ct));
        ct.ThrowIfCancellationRequested();
        if (done != request)
            throw new AgentSetupException($"Agent '{_name}' (acpAgent '{_config.Command}') didn't answer {step} within 60 seconds. Is it an ACP agent?");
        try { return await request; }
        catch (AcpException ex) { throw new AgentSetupException($"Agent '{_name}' refused {step}: {ex.Message}", ex); }
        catch (IOException ex)
        {
            var said = _transport is null ? null : await _transport.ErrorTailAsync();
            throw new AgentSetupException($"Agent '{_name}' (acpAgent '{_config.Command}') exited during {step}."
                + (said is null ? "" : $" Its last output:\n{said}"), ex);
        }
    }

    private async Task<AcpReply> HandleRequestAsync(string method, JsonObject? request)
    {
        switch (method)
        {
            case "session/request_permission":
                return new AcpReply(await _governor.DecidePermissionAsync(request));
            case "fs/read_text_file":
                return new AcpReply(await _governor.ReadAsync(request));
            case "fs/write_text_file":
                try
                {
                    var (reply, use) = await _governor.WriteAsync(request, CancellationToken.None);
                    NoteUse(use);
                    return new AcpReply(reply);
                }
                catch (AcpToolException ex)
                {
                    NoteUse(ex.Use);
                    throw new AcpException(AcpException.InternalError, ex.Message);
                }
            default:
                if (method.StartsWith("terminal/", StringComparison.Ordinal) && _terminals is not null)
                    return new AcpReply(await _terminals.HandleAsync(method, request));
                throw new AcpException(AcpException.MethodNotFound, $"Method not found: {method}");
        }
    }

    private void HandleNotification(string method, JsonObject? parameters)
    {
        if (method != "session/update" || parameters?["update"] is not JsonObject update) return;
        switch (update["sessionUpdate"]?.GetValue<string>())
        {
            case "agent_message_chunk" when update["content"] is JsonObject { } content && content["type"]?.GetValue<string>() == "text":
                if (_turn is { } turn) lock (turn.Gate) turn.Text.Append(content["text"]?.GetValue<string>());
                break;
            case "usage_update":
                long? total = update["cumulativeUsage"]?["totalTokens"] is JsonValue t && t.TryGetValue(out long n) ? n : null;
                decimal? spent = update["cost"] is JsonObject cost && cost["currency"]?.GetValue<string>() is "USD"
                    && cost["amount"] is JsonValue a && a.TryGetValue(out decimal amount) ? amount : null;
                if (_turn is { } usageTurn)
                    lock (usageTurn.Gate)
                    {
                        usageTurn.CumulativeTokens = total ?? usageTurn.CumulativeTokens;
                        usageTurn.CumulativeCost   = spent ?? usageTurn.CumulativeCost;
                    }
                else
                {
                    _cumulativeTokens = total ?? _cumulativeTokens;
                    _cumulativeCost   = spent ?? _cumulativeCost;
                }
                break;
            case "tool_call" or "tool_call_update" when update["toolCallId"]?.GetValue<string>() is { } id:
                // An update carries only what changed, so the call is merged across them and noted once it ends.
                JsonObject call;
                lock (_toolCalls)
                {
                    if (!_toolCalls.TryGetValue(id, out var known)) _toolCalls[id] = known = new JsonObject();
                    foreach (var (key, value) in update)
                        if (value is not null && key != "sessionUpdate") known[key] = value.DeepClone();
                    if (known["status"]?.GetValue<string>() is not ("completed" or "failed")) break;
                    _toolCalls.Remove(id);
                    call = known;
                }
                var violation = _governor.NoteAgentToolCall(call);
                if (violation is not null)
                    _logger?.LogWarning("Agent '{Agent}' ran {Tool} without asking, which fuseraft's policy refuses: {Reason}", _name, call["title"]?.GetValue<string>(), violation);
                if (_turn is { } current)
                    lock (current.Gate)
                    {
                        if (violation is not null) current.Violations.Add(violation);
                        current.Uses.Add(OwnToolUse(id, call));
                    }
                break;
        }
    }

    /// <summary>
    /// A tool call the agent made with its own tools, shown in the turn like fuseraft's (run output, the bridge, Command)
    /// under an <c>agent_</c> name, so it never passes for the evidence fuseraft's own tools record.
    /// </summary>
    internal static AcpToolUse OwnToolUse(string id, JsonObject call)
    {
        var kind    = call["kind"]?.GetValue<string>() is { Length: > 0 } k ? k : "other";
        var args    = new Dictionary<string, object?> { ["title"] = call["title"]?.GetValue<string>() ?? kind };
        if (AcpGovernor.CommandOf(call) is { } command) args["command"] = command;
        else if (AcpGovernor.PathsOf(call).FirstOrDefault() is { } path) args["path"] = path;

        var text = string.Join("\n", (call["content"] as JsonArray ?? [])
            .Select(c => c?["content"]?["text"]?.GetValue<string>() ?? (c?["type"]?.GetValue<string>() == "diff" ? $"(diff of {c["path"]?.GetValue<string>()})" : null))
            .OfType<string>());
        if (text.Length > 500) text = text[..500] + "…";
        var failed = call["status"]?.GetValue<string>() == "failed";
        var result = failed ? "[ERROR] " + (text.Length > 0 ? text : "the tool call failed") : text.Length > 0 ? text : "done";
        return new AcpToolUse("agent_" + id, "agent_" + kind, args, result);
    }

    private void NoteUse(AcpToolUse use)
    {
        if (_turn is { } turn) lock (turn.Gate) turn.Uses.Add(use);
    }

    private AgentResponse Respond(Turn turn, string stopReason)
    {
        var messages = new List<ChatMessage>();
        lock (turn.Gate)
        {
            foreach (var use in turn.Uses)
            {
                messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(use.CallId, use.Name, use.Arguments)]) { AuthorName = _name });
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(use.CallId, use.Result)]));
            }
            var text = turn.Text.ToString().Trim();
            if (stopReason is "refusal" or "max_tokens" or "max_turn_requests" or "cancelled")
                text = (text.Length > 0 ? text + "\n\n" : "") + $"[{_name} stopped: {stopReason}]";
            // The next agent, and the person reading the run, should know what slipped past the policy.
            if (turn.Violations.Count > 0)
                text = (text.Length > 0 ? text + "\n\n" : "") + $"[fuseraft: {_name} ran {turn.Violations.Count} tool call(s) without asking that policy refuses: "
                    + string.Join("; ", turn.Violations.Distinct()) + "]";
            messages.Add(new ChatMessage(ChatRole.Assistant, text) { AuthorName = _name });
        }
        return new AgentResponse(messages);
    }

    /// <summary>
    /// The turn's tokens: the prompt response's <c>usage</c> (ACP), else its <c>_meta.quota.token_count</c> (Claude Code's and
    /// Codex's adapters), else how far the running total in the turn's <c>usage_update</c> moved. Null when the agent reports none.
    /// </summary>
    internal static UsageDetails? UsageOf(JsonNode? result, long? cumulativeNow, long? cumulativeBefore)
    {
        static long? Count(JsonNode? node, string key) => node?[key] is JsonValue v && v.TryGetValue(out long n) ? n : null;

        var usage = result?["usage"] as JsonObject ?? result?["_meta"]?["quota"]?["token_count"] as JsonObject;
        if (usage is not null && Count(usage, "totalTokens") is { } total)
        {
            var output = Count(usage, "outputTokens") ?? 0;
            // ACP counts cached tokens inside inputTokens, Claude Code's own tally beside it; the total settles which.
            var input  = Math.Max(total - output - (Count(usage, "thoughtTokens") ?? 0), Count(usage, "inputTokens") ?? 0);
            var details = new UsageDetails
            {
                InputTokenCount       = input,
                OutputTokenCount      = output,
                TotalTokenCount       = input + output,
                CachedInputTokenCount = Count(usage, "cachedReadTokens"),
            };
            // Under the keys fuseraft's own model calls use, so a turn's cache use reads the same for every agent.
            if (Count(usage, "cachedReadTokens") is > 0 and var read)
                (details.AdditionalCounts ??= new())[CacheUsageBackfillChatClient.CacheReadInputTokensKey] = read;
            if (Count(usage, "cachedWriteTokens") is > 0 and var written)
                (details.AdditionalCounts ??= new())[CacheUsageBackfillChatClient.CacheWriteInputTokensKey] = written;
            return details;
        }
        if (cumulativeNow is { } now && now > (cumulativeBefore ?? 0))
            return new UsageDetails { InputTokenCount = now - (cumulativeBefore ?? 0), OutputTokenCount = 0, TotalTokenCount = now - (cumulativeBefore ?? 0) };
        return null;
    }

    /// <summary>
    /// Runs the hook <paramref name="command"/> as Claude Code would, inside <paramref name="sandbox"/>, on a read of a file in
    /// <paramref name="cwd"/>. Null when it answers (nothing, or a JSON decision); otherwise what went wrong, with its stderr.
    /// </summary>
    internal static async Task<string?> HookProblemAsync(string command, string cwd, Plugins.OsSandbox? sandbox,
        IReadOnlyDictionary<string, string>? env, CancellationToken ct)
    {
        var (program, args) = sandbox is null ? ("/bin/sh", ["-c", command]) : sandbox.Wrap("/bin/sh", ["-c", command], cwd);
        var info = new System.Diagnostics.ProcessStartInfo(program)
        {
            WorkingDirectory = cwd, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        foreach (var (name, value) in env ?? new Dictionary<string, string>()) info.Environment[name] = AcpTransport.ExpandEnv(value);

        using var process = System.Diagnostics.Process.Start(info) ?? throw new InvalidOperationException("the hook check didn't start");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.StandardInput.WriteAsync(new JsonObject
        {
            ["hook_event_name"] = "PreToolUse", ["tool_name"] = "Read", ["cwd"] = cwd,
            ["tool_input"]      = new JsonObject { ["file_path"] = Path.Combine(cwd, ".fuseraft-hook-check") },
        }.ToJsonString());
        process.StandardInput.Close();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* exited meanwhile */ }
            return "didn't answer within 30 seconds.";
        }

        var said = (await errors).Trim();
        var stderr = said.Length == 0 ? "" : $" Its output:\n{(said.Length > 1500 ? said[..1500] + "…" : said)}";
        if (process.ExitCode != 0) return $"exited with code {process.ExitCode}.{stderr}";
        var answer = (await output).Trim();
        if (answer.Length == 0) return null;
        try { return JsonNode.Parse(answer) is JsonObject ? null : $"printed something that isn't a decision.{stderr}"; }
        catch (JsonException) { return $"printed something that isn't a decision.{stderr}"; }
    }

    /// <summary>
    /// What the turn cost, in dollars: how far the agent's reported running cost moved since the last turn, or the whole of
    /// it when it went down (a new agent session starts again from zero). Null when the agent reported no cost.
    /// </summary>
    internal static decimal? CostOf(decimal? now, decimal? before) =>
        now is not { } spent ? null : spent >= (before ?? 0) ? spent - (before ?? 0) : spent;

    /// <summary>
    /// The turn's prompt. The first turn carries the instructions and everything in context; later turns carry only
    /// what came after this agent's last reply, since the agent keeps its own session.
    /// </summary>
    internal static string BuildPrompt(IReadOnlyList<ChatMessage> messages, string agentName, bool firstTurn)
    {
        var start = 0;
        if (!firstTurn)
            for (var i = messages.Count - 1; i >= 0; i--)
                if (messages[i].Role == ChatRole.Assistant && messages[i].AuthorName == agentName) { start = i + 1; break; }

        var sb = new StringBuilder();
        foreach (var message in messages.Skip(start))
        {
            if (message.Role == ChatRole.Tool) continue;
            if (message.Role == ChatRole.System && !firstTurn) continue;
            var text = message.Text?.Trim();
            if (string.IsNullOrEmpty(text)) continue;
            if (sb.Length > 0) sb.Append("\n\n");
            if (message.Role == ChatRole.System) sb.Append(text);
            else sb.Append('[').Append(message.AuthorName ?? message.Role.Value).Append("]\n").Append(text);
        }
        return sb.Length > 0 ? sb.ToString() : "Continue.";
    }

    public async ValueTask DisposeAsync()
    {
        _terminals?.StopAll();
        if (_transport is not null) await _transport.DisposeAsync();
        if (_reading is not null) await Task.WhenAny(_reading, Task.Delay(TimeSpan.FromSeconds(3)));
        _turnLock.Dispose();
        if (_policyDir is not null)
            try { Directory.Delete(_policyDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
