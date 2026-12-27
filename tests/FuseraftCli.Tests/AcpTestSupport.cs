using fuseraft.Infrastructure.Acp;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using fuseraft.Cli.Acp;

namespace FuseraftCli.Tests;

/// <summary>A TextReader fed line by line; completing it is end of input.</summary>
internal sealed class LineReader : TextReader
{
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

    public void Send(string line) => _lines.Writer.TryWrite(line);
    public override void Close() => _lines.Writer.TryComplete();

    public override async Task<string?> ReadLineAsync() =>
        await _lines.Reader.WaitToReadAsync() && _lines.Reader.TryRead(out var line) ? line : null;
}

/// <summary>A TextWriter that hands each line it's written to a channel.</summary>
internal sealed class LineWriter : TextWriter
{
    public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();
    public override Encoding Encoding => Encoding.UTF8;

    public override Task WriteLineAsync(string? value)
    {
        Lines.Writer.TryWrite(value ?? string.Empty);
        return Task.CompletedTask;
    }
}

/// <summary>
/// A REPL on the JSON bridge, scripted: ready and idle once started, and answering each line it's sent with
/// <see cref="OnLine"/>'s events. Everything it's sent is kept in <see cref="Written"/>.
/// </summary>
internal sealed class FakeRepl : IReplProcess
{
    private readonly Channel<string> _out = Channel.CreateUnbounded<string>();
    private readonly List<string> _written = [];

    public FakeRepl(string sessionId = "abc12345", bool start = true)
    {
        if (!start) return;
        Emit(new { type = "ready", protocolVersion = 1, sessionId, commands = new[] { new { usage = "/help", description = "Show help" } } });
        Emit(new { type = "replay", turns = Array.Empty<object>() });
        Emit(new { type = "status" });
    }

    public Func<JsonObject, IEnumerable<object>>? OnLine { get; set; }
    public bool Closed { get; private set; }

    public IReadOnlyList<JsonObject> Written
    {
        get { lock (_written) return [.. _written.Select(l => (JsonObject)JsonNode.Parse(l)!)]; }
    }

    public void Emit(object evt) => _out.Writer.TryWrite(evt as string ?? JsonSerializer.Serialize(evt));
    public void Exit() => _out.Writer.TryComplete();

    public async Task<string?> ReadLineAsync() =>
        await _out.Reader.WaitToReadAsync() && _out.Reader.TryRead(out var line) ? line : null;

    public Task WriteLineAsync(string line)
    {
        lock (_written) _written.Add(line);
        foreach (var evt in OnLine?.Invoke((JsonObject)JsonNode.Parse(line)!) ?? []) Emit(evt);
        return Task.CompletedTask;
    }

    public Task CloseAsync(TimeSpan grace)
    {
        Closed = true;
        Exit();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>An ACP client over in-memory lines: sends requests, records notifications, answers permission requests.</summary>
internal sealed class AcpTestClient
{
    private readonly LineReader _toAgent = new();
    private readonly LineWriter _fromAgent = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonObject>> _responses = [];
    private readonly List<JsonObject> _updates = [];
    private long _nextId;

    public AcpTestClient()
    {
        Connection = new AcpConnection(_toAgent, _fromAgent);
        Running    = Connection.RunAsync();
        _          = Task.Run(ReadAsync);
    }

    public AcpConnection Connection { get; }
    public Task Running { get; }

    /// <summary>Answers each <c>session/request_permission</c>; null leaves it unanswered.</summary>
    public Func<JsonObject, JsonObject?> OnPermission { get; set; } = _ => Selected("allow_once");

    public List<JsonObject> PermissionRequests { get; } = [];

    public IReadOnlyList<JsonObject> Updates { get { lock (_updates) return [.. _updates]; } }

    public static JsonObject Selected(string optionId) =>
        new() { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId } };

    public Task<JsonObject> RequestAsync(string method, JsonObject parameters)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_responses) _responses[id] = tcs;
        _toAgent.Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString());
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public void Notify(string method, JsonObject parameters) =>
        _toAgent.Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters }.ToJsonString());

    public void SendRaw(string line) => _toAgent.Send(line);

    public void Close() => _toAgent.Close();

    public void Answer(JsonNode id, JsonObject result) =>
        _toAgent.Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString());

    /// <summary>Raw messages the agent wrote, in order.</summary>
    public List<JsonObject> Received { get; } = [];

    public async Task<JsonObject> UpdateAsync(Func<JsonObject, bool> match)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (Updates.FirstOrDefault(match) is { } found) return found;
            await Task.Delay(10);
        }
        throw new TimeoutException("No matching session/update arrived.");
    }

    private async Task ReadAsync()
    {
        await foreach (var line in _fromAgent.Lines.Reader.ReadAllAsync())
        {
            var message = (JsonObject)JsonNode.Parse(line)!;
            lock (Received) Received.Add(message);
            var method = message["method"]?.GetValue<string>();
            if (method == "session/update")
            {
                lock (_updates) _updates.Add((JsonObject)message["params"]!["update"]!);
            }
            else if (method == "session/request_permission")
            {
                var request = (JsonObject)message["params"]!;
                lock (PermissionRequests) PermissionRequests.Add(request);
                if (OnPermission(request) is { } answer) Answer(message["id"]!, answer);
            }
            else if (method is null && message["id"] is { } id)
            {
                TaskCompletionSource<JsonObject>? tcs;
                lock (_responses) _responses.Remove(id.GetValue<long>(), out tcs);
                tcs?.TrySetResult(message);
            }
        }
    }
}
