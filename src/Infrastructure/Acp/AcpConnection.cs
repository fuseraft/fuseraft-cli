using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace fuseraft.Infrastructure.Acp;

/// <summary>An ACP request failed with a JSON-RPC error the client is sent as is.</summary>
internal sealed class AcpException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;

    public const int InvalidParams  = -32602;
    public const int MethodNotFound = -32601;
    public const int InternalError  = -32603;
    public const int NotFound       = -32002;

    public static AcpException BadParams(string message) => new(InvalidParams, message);
}

/// <summary>What a request handler answers: the result, and work to do once the response is on the wire.</summary>
internal sealed record AcpReply(JsonNode? Result, Func<Task>? After = null);

/// <summary>
/// JSON-RPC 2.0 over newline-delimited JSON, both ways: the client's requests and notifications go to the handlers,
/// each request on its own task so a long <c>session/prompt</c> never holds up a <c>session/cancel</c>; and the
/// agent's own requests (<c>session/request_permission</c>) wait for the client's matching response.
/// </summary>
internal sealed class AcpConnection(TextReader input, TextWriter output)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private long _nextId;

    public Func<string, JsonObject?, Task<AcpReply>>? OnRequest { get; set; }
    public Action<string, JsonObject?>? OnNotification { get; set; }

    /// <summary>Reads until the client closes the input; requests still running are let finish.</summary>
    public async Task RunAsync()
    {
        while (await input.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? message;
            try { message = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException)
            {
                await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = Error(-32700, "Parse error") });
                continue;
            }
            if (message is null) continue;

            var id     = message["id"];
            var method = message["method"]?.GetValue<string>();
            var param  = message["params"] as JsonObject;

            if (method is null)
            {
                if (id is not null && TryGetLong(id, out var responseId) && _pending.TryRemove(responseId, out var waiter))
                {
                    if (message["error"] is JsonObject error)
                        waiter.TrySetException(new AcpException(
                            error["code"]?.GetValue<int>() ?? AcpException.InternalError,
                            error["message"]?.GetValue<string>() ?? "The client returned an error."));
                    else
                        waiter.TrySetResult(message["result"]?.DeepClone());
                }
                continue;
            }

            if (id is null)
            {
                try { OnNotification?.Invoke(method, param); }
                catch (Exception ex) { Console.Error.WriteLine($"[acp] {method}: {ex.Message}"); }
                continue;
            }

            var task = HandleRequestAsync(id.DeepClone(), method, param);
            _inFlight[task] = 0;
            _ = task.ContinueWith(t => _inFlight.TryRemove(t, out _), TaskScheduler.Default);
        }

        foreach (var waiter in _pending.Values)
            waiter.TrySetException(new IOException("The client closed the connection."));
        _pending.Clear();
    }

    /// <summary>Waits for requests still being answered, for a clean exit.</summary>
    public Task DrainAsync(TimeSpan timeout) => Task.WhenAny(Task.WhenAll(_inFlight.Keys), Task.Delay(timeout));

    public Task NotifyAsync(string method, JsonNode? parameters) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters)
    {
        var id     = Interlocked.Increment(ref _nextId);
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
        return await waiter.Task;
    }

    private async Task HandleRequestAsync(JsonNode id, string method, JsonObject? parameters)
    {
        AcpReply? reply = null;
        JsonObject response;
        try
        {
            if (OnRequest is null) throw new AcpException(AcpException.MethodNotFound, $"Method not found: {method}");
            reply    = await OnRequest(method, parameters);
            response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = reply.Result ?? new JsonObject() };
        }
        catch (AcpException ex)
        {
            response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = Error(ex.Code, ex.Message) };
        }
        catch (Exception ex)
        {
            response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = Error(AcpException.InternalError, ex.Message) };
        }

        await SendAsync(response);
        if (reply?.After is { } after)
        {
            try { await after(); }
            catch (Exception ex) { Console.Error.WriteLine($"[acp] {method}: {ex.Message}"); }
        }
    }

    private async Task SendAsync(JsonObject message)
    {
        var line = message.ToJsonString(Json);
        await _write.WaitAsync();
        try
        {
            await output.WriteLineAsync(line);
            await output.FlushAsync();
        }
        finally { _write.Release(); }
    }

    private static JsonObject Error(int code, string message) => new() { ["code"] = code, ["message"] = message };

    private static bool TryGetLong(JsonNode id, out long value)
    {
        value = 0;
        if (id is not JsonValue v) return false;
        if (v.TryGetValue(out long l)) { value = l; return true; }
        return v.TryGetValue(out string? s) && long.TryParse(s, out value);
    }
}
