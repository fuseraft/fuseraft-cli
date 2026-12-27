using fuseraft.Infrastructure.Acp;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace fuseraft.Cli.Acp;

/// <summary>
/// One ACP session: a REPL child, and the pump that turns its bridge events into <c>session/update</c>
/// notifications. The REPL says it's waiting for input with a <c>status</c> event; that is what ends a prompt.
/// </summary>
internal sealed class AcpSession : IAsyncDisposable
{
    private readonly IReplProcess _repl;
    private readonly AcpConnection _client;
    private readonly AcpTranslator _translator;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly List<string> _stray = [];
    private TaskCompletionSource<string>? _turn;
    private bool _cancelled;
    private string? _openApproval;
    private string? _lastError;
    private string? _exitReason;
    private Task? _pump;
    private JsonObject? _readyEvent;

    private AcpSession(IReplProcess repl, AcpConnection client, string cwd)
    {
        _repl       = repl;
        _client     = client;
        _translator = new AcpTranslator(cwd);
    }

    /// <summary>The REPL's own session ID: what <c>session/load</c> and <c>fuseraft repl --resume</c> take.</summary>
    public string Id { get; private set; } = string.Empty;

    /// <summary>The <c>ready</c> event's slash commands, for <c>available_commands_update</c>.</summary>
    public JsonArray? Commands { get; private set; }

    public string Cwd => _translator.Cwd;

    public AcpTranslator Translator => _translator;

    public bool Busy { get { lock (_gate) return _turn is not null; } }

    /// <summary>Raised when the REPL exits on its own.</summary>
    public event Action<AcpSession>? Exited;

    /// <summary>Starts the REPL and waits until it's ready for its first message.</summary>
    public static async Task<AcpSession> StartAsync(ReplLauncher launch, AcpConnection client, string cwd, string? resumeId,
        IReadOnlyList<fuseraft.Core.Models.Config.McpServerConfig> mcpServers)
    {
        var session = new AcpSession(launch(cwd, resumeId, mcpServers), client, cwd);
        session._pump = Task.Run(session.PumpAsync);
        await session._ready.Task;
        if (session.Id.Length == 0) session.Id = resumeId ?? Guid.NewGuid().ToString("N")[..8];
        return session;
    }

    /// <summary>Sends one message and waits for the REPL to finish with it: <c>end_turn</c>, or <c>cancelled</c>.</summary>
    public async Task<string> PromptAsync(string userInputLine)
    {
        var turn = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_exitReason is not null) throw new AcpException(AcpException.InternalError, $"The REPL exited: {_exitReason}");
            if (_turn is not null) throw new AcpException(AcpException.InternalError, $"Session {Id} is already answering a prompt.");
            _turn      = turn;
            _cancelled = false;
        }
        await _repl.WriteLineAsync(userInputLine);
        return await turn.Task;
    }

    /// <summary>Stops the running turn, as the panel's Stop does; a pending approval is denied by the REPL.</summary>
    public async Task CancelAsync()
    {
        lock (_gate)
        {
            if (_turn is null) return;
            _cancelled    = true;
            _openApproval = null;
        }
        await _repl.WriteLineAsync("""{"type":"interrupt"}""");
    }

    public Task SendUpdateAsync(JsonObject update) =>
        _client.NotifyAsync("session/update", new JsonObject { ["sessionId"] = Id, ["update"] = update });

    private async Task PumpAsync()
    {
        var idle = false;
        try
        {
            while (await _repl.ReadLineAsync() is { } line)
            {
                JsonObject? evt;
                try { evt = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { evt = null; }
                if (evt is null)
                {
                    // Not JSON: a startup failure printed for a terminal. Kept for the error if the REPL exits.
                    if (!string.IsNullOrWhiteSpace(line) && _stray.Count < 20) _stray.Add(line.Trim());
                    continue;
                }

                var type = AcpTranslator.Str(evt, "type");
                if (!idle)
                {
                    // Before the first prompt: the REPL's own replay is the transcript session/load already sent.
                    switch (type)
                    {
                        case "ready":
                            _readyEvent = evt;
                            Id          = AcpTranslator.Str(evt, "sessionId") ?? Id;
                            Commands    = evt["commands"]?.DeepClone() as JsonArray;
                            break;
                        case "status" when _readyEvent is not null:
                            idle = true;
                            _ready.TrySetResult();
                            break;
                        case "error":
                            _lastError = AcpTranslator.Str(evt, "text");
                            break;
                    }
                    continue;
                }

                switch (type)
                {
                    case "status":
                        FinishTurn();
                        continue;
                    case "cancelled":
                        lock (_gate) if (_turn is not null) _cancelled = true;
                        break;
                    case "approval_request":
                        _ = AskPermissionAsync(evt);
                        continue;
                    case "question":
                        // ACP v1 has nothing to ask it with: skip it, and say so.
                        await _repl.WriteLineAsync("""{"type":"question_response","answer":null}""");
                        await SendUpdateAsync(new JsonObject
                        {
                            ["sessionUpdate"] = "agent_message_chunk",
                            ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"\n\n> Skipped a question this editor can't show: {AcpTranslator.Str(evt, "question")}\n\n" },
                        });
                        continue;
                    case "error":
                        _lastError = AcpTranslator.Str(evt, "text");
                        break;
                }

                foreach (var update in _translator.Translate(evt))
                    await SendUpdateAsync(update);
            }
        }
        catch (Exception ex)
        {
            _lastError ??= ex.Message;
        }

        var why = _lastError ?? (_stray.Count > 0 ? string.Join(" ", _stray) : "the fuseraft REPL exited");
        _ready.TrySetException(new AcpException(AcpException.InternalError, why));
        lock (_gate)
        {
            _exitReason = why;
            _turn?.TrySetException(new AcpException(AcpException.InternalError, $"The REPL exited: {why}"));
            _turn = null;
        }
        Exited?.Invoke(this);
    }

    private void FinishTurn()
    {
        lock (_gate)
        {
            _turn?.TrySetResult(_cancelled ? "cancelled" : "end_turn");
            _turn         = null;
            _openApproval = null;
        }
    }

    private async Task AskPermissionAsync(JsonObject evt)
    {
        var request = _translator.PermissionRequest(Id, evt);
        var ticket  = request["toolCall"]!["toolCallId"]!.GetValue<string>() + "#" + Guid.NewGuid().ToString("N");
        lock (_gate) _openApproval = ticket;

        JsonNode? result;
        try { result = await _client.RequestAsync("session/request_permission", request); }
        catch (Exception) { result = null; }

        // An answer to an approval the REPL already gave up on (Stop) must never reach the next one.
        lock (_gate)
        {
            if (_openApproval != ticket) return;
            _openApproval = null;
        }
        try { await _repl.WriteLineAsync(AcpTranslator.ApprovalResponse(result)); }
        catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _repl.CloseAsync(TimeSpan.FromSeconds(10));
        if (_pump is not null) await Task.WhenAny(_pump, Task.Delay(TimeSpan.FromSeconds(2)));
        await _repl.DisposeAsync();
    }
}
