using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace fuseraft.Infrastructure.Lsp;

/// <summary>One language server on stdio: JSON-RPC with Content-Length framing, the files it has open, and the diagnostics it has published.</summary>
internal sealed class LspClient : IAsyncDisposable
{
    readonly Process? _process;
    readonly Stream _input;
    readonly Stream _output;
    volatile bool _closed;
    readonly SemaphoreSlim _writeLock = new(1, 1);
    readonly SemaphoreSlim _syncLock = new(1, 1);
    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    readonly ConcurrentDictionary<string, (string Text, int Version)> _open = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, (long Seq, JsonArray Items)> _diagnostics = new(StringComparer.Ordinal);
    readonly StringBuilder _stderr = new();
    readonly ConcurrentDictionary<string, byte> _progress = new(StringComparer.Ordinal);
    DateTime _lastProgress = DateTime.MinValue;
    DateTime _lastOpen = DateTime.MinValue;
    int _nextId;
    long _seq;
    event Action? Published;

    public string Command { get; }
    public JsonNode? Capabilities { get; private set; }
    public bool Exited => _closed || _process is { HasExited: true };

    LspClient(Stream toServer, Stream fromServer, Process? process, string command)
    {
        _process = process;
        _input = toServer;
        _output = fromServer;
        Command = command;
        _ = Task.Run(ReadLoopAsync);
        if (process is not null)
            _ = Task.Run(async () =>
            {
                var buffer = new char[4096];
                int n;
                while ((n = await process.StandardError.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                    lock (_stderr) { if (_stderr.Length < 8000) _stderr.Append(buffer, 0, n); }
            });
    }

    /// <summary>The last of what the server wrote to stderr, for an error message.</summary>
    public string StderrTail()
    {
        lock (_stderr) { var s = _stderr.ToString().Trim(); return s.Length > 400 ? s[^400..] : s; }
    }

    public static async Task<LspClient> StartAsync(IReadOnlyList<string> command, string root, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(command[0])
        {
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in command.Skip(1)) psi.ArgumentList.Add(arg);
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"couldn't start {command[0]}");
        return await InitializeAsync(new LspClient(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, process, string.Join(' ', command)), root, ct).ConfigureAwait(false);
    }

    /// <summary>A client over streams already connected to a server, for tests.</summary>
    internal static Task<LspClient> ConnectAsync(Stream toServer, Stream fromServer, string root, CancellationToken ct) =>
        InitializeAsync(new LspClient(toServer, fromServer, null, "test-server"), root, ct);

    static async Task<LspClient> InitializeAsync(LspClient client, string root, CancellationToken ct)
    {
        try
        {
            var rootUri = PathToUri(root);
            var result = await client.RequestAsync("initialize", new JsonObject
            {
                ["processId"] = Environment.ProcessId,
                ["rootUri"] = rootUri,
                ["rootPath"] = root,
                ["workspaceFolders"] = new JsonArray(new JsonObject { ["uri"] = rootUri, ["name"] = Path.GetFileName(root) }),
                ["capabilities"] = new JsonObject
                {
                    ["textDocument"] = new JsonObject
                    {
                        ["synchronization"] = new JsonObject { ["didSave"] = false },
                        ["hover"] = new JsonObject { ["contentFormat"] = new JsonArray("markdown", "plaintext") },
                        ["definition"] = new JsonObject { ["linkSupport"] = true },
                        ["references"] = new JsonObject(),
                        ["publishDiagnostics"] = new JsonObject { ["versionSupport"] = true },
                        ["diagnostic"] = new JsonObject(),
                    },
                    ["workspace"] = new JsonObject { ["workspaceFolders"] = true, ["configuration"] = true },
                    // Servers report loading a project as progress; WaitUntilReadyAsync waits it out.
                    ["window"] = new JsonObject { ["workDoneProgress"] = true },
                },
            }, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            client.Capabilities = result?["capabilities"];
            await client.NotifyAsync("initialized", new JsonObject()).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static string PathToUri(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    public static string UriToPath(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.IsFile ? u.LocalPath : uri;

    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, TimeSpan timeout, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var reg = cts.Token.Register(() => tcs.TrySetCanceled());
            try { return await tcs.Task.ConfigureAwait(false); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"{Command} didn't answer {method} within {timeout.TotalSeconds:0}s");
            }
        }
        finally { _pending.TryRemove(id, out _); }
    }

    public Task NotifyAsync(string method, JsonNode? parameters) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

    async Task SendAsync(JsonNode message)
    {
        var body = Encoding.UTF8.GetBytes(message.ToJsonString());
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _input.WriteAsync(header).ConfigureAwait(false);
            await _input.WriteAsync(body).ConfigureAwait(false);
            await _input.FlushAsync().ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    async Task ReadLoopAsync()
    {
        var stream = _output;
        try
        {
            while (true)
            {
                var length = await ReadHeadersAsync(stream).ConfigureAwait(false);
                if (length < 0) break;
                var body = new byte[length];
                var read = 0;
                while (read < length)
                {
                    var n = await stream.ReadAsync(body.AsMemory(read)).ConfigureAwait(false);
                    if (n == 0) return;
                    read += n;
                }
                JsonNode? message;
                try { message = JsonNode.Parse(body); } catch (JsonException) { continue; }
                if (message is JsonObject obj) await DispatchAsync(obj).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* the server went away */ }
        finally
        {
            _closed = true;
            foreach (var pending in _pending.Values)
                pending.TrySetException(new InvalidOperationException($"{Command} exited. {StderrTail()}".Trim()));
        }
    }

    static async Task<int> ReadHeadersAsync(Stream stream)
    {
        var length = -1;
        var line = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one).ConfigureAwait(false) == 0) return -1;
            if (one[0] == '\n')
            {
                var text = line.ToString().TrimEnd('\r');
                line.Clear();
                if (text.Length == 0)
                {
                    if (length >= 0) return length;
                    continue;
                }
                if (text.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(text["Content-Length:".Length..].Trim(), out var n))
                    length = n;
            }
            else line.Append((char)one[0]);
        }
    }

    async Task DispatchAsync(JsonObject message)
    {
        var hasId = message.TryGetPropertyValue("id", out var idNode) && idNode is not null;
        var method = message["method"]?.GetValue<string>();
        if (method is null && hasId)
        {
            if (idNode is JsonValue v && v.TryGetValue<int>(out var id) && _pending.TryGetValue(id, out var tcs))
            {
                if (message["error"] is { } error)
                    tcs.TrySetException(new InvalidOperationException(error["message"]?.GetValue<string>() ?? error.ToJsonString()));
                else
                    tcs.TrySetResult(message["result"]?.DeepClone());
            }
            return;
        }
        if (method is null) return;
        if (hasId)
        {
            // Requests from the server: answer so it doesn't wait. Settings it asks for get nulls (its defaults).
            if (method == "window/workDoneProgress/create" && message["params"]?["token"]?.ToString() is { } created)
                Track(created, begun: true);
            JsonNode? result = method == "workspace/configuration"
                ? new JsonArray([.. (message["params"]?["items"]?.AsArray() ?? []).Select(_ => (JsonNode?)null)])
                : method == "workspace/workspaceFolders" ? null
                : null;
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(), ["result"] = result }).ConfigureAwait(false);
            return;
        }
        if (method == "$/progress" && message["params"] is { } progress && progress["token"]?.ToString() is { } token)
        {
            var kind = progress["value"]?["kind"]?.GetValue<string>();
            if (kind is "begin" or "report") Track(token, begun: true);
            else if (kind == "end") Track(token, begun: false);
            return;
        }
        if (method == "textDocument/publishDiagnostics" && message["params"] is { } p && p["uri"]?.GetValue<string>() is { } uri)
        {
            _diagnostics[Normalize(uri)] = (Interlocked.Increment(ref _seq), p["diagnostics"]?.AsArray().DeepClone().AsArray() ?? []);
            Published?.Invoke();
        }
    }

    void Track(string token, bool begun)
    {
        if (begun) _progress[token] = 0; else _progress.TryRemove(token, out _);
        _lastProgress = DateTime.UtcNow;
    }

    /// <summary>
    /// Waits, up to <paramref name="limit"/>, for the server to finish what it reports as in progress (loading the
    /// project, indexing): asked sooner, a server answers from what it has loaded so far, and finds a fraction of the
    /// references. Right after a file is opened it allows a moment for that work to start.
    /// </summary>
    public async Task WaitUntilReadyAsync(TimeSpan limit, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + limit;
        var grace = _lastOpen + TimeSpan.FromMilliseconds(1500);
        while (DateTime.UtcNow < deadline && !Exited)
        {
            var now = DateTime.UtcNow;
            var busy = !_progress.IsEmpty;
            var settling = now < grace && _lastProgress < _lastOpen; // just opened, nothing reported yet
            var justEnded = _progress.IsEmpty && now - _lastProgress < TimeSpan.FromMilliseconds(200);
            if (!busy && !settling && !justEnded) return;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    // Servers differ on escaping (file:///a%3A/ vs file:///a:/); compare by path.
    static string Normalize(string uri) => UriToPath(uri);

    /// <summary>Opens <paramref name="path"/> on the server, or sends its new text if it changed since; returns its uri.</summary>
    public async Task<string> SyncAsync(string path, string languageId)
    {
        var uri = PathToUri(path);
        var text = await File.ReadAllTextAsync(path).ConfigureAwait(false);
        await _syncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_open.TryGetValue(uri, out var open))
            {
                _open[uri] = (text, 1);
                if (_open.Count == 1) _lastOpen = DateTime.UtcNow;
                await NotifyAsync("textDocument/didOpen", new JsonObject
                {
                    ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = languageId, ["version"] = 1, ["text"] = text },
                }).ConfigureAwait(false);
            }
            else if (open.Text != text)
            {
                var version = open.Version + 1;
                _open[uri] = (text, version);
                _diagnostics.TryRemove(Normalize(uri), out _);
                await NotifyAsync("textDocument/didChange", new JsonObject
                {
                    ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = version },
                    ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text }),
                }).ConfigureAwait(false);
            }
        }
        finally { _syncLock.Release(); }
        return uri;
    }

    /// <summary>The file's diagnostics: pulled when the server offers that, else the next ones it publishes after the last sync.</summary>
    public async Task<JsonArray> DiagnosticsAsync(string uri, TimeSpan wait, CancellationToken ct)
    {
        if (Capabilities?["diagnosticProvider"] is not null)
        {
            try
            {
                var report = await RequestAsync("textDocument/diagnostic", new JsonObject
                {
                    ["textDocument"] = new JsonObject { ["uri"] = uri },
                }, wait, ct).ConfigureAwait(false);
                if (report?["items"] is JsonArray items) return items;
            }
            catch (InvalidOperationException) { /* fall back to what it publishes */ }
        }
        var key = Normalize(uri);
        var deadline = DateTime.UtcNow + wait;
        var signal = new SemaphoreSlim(0);
        void OnPublished() => signal.Release();
        Published += OnPublished;
        try
        {
            while (!_diagnostics.ContainsKey(key) && DateTime.UtcNow < deadline && !Exited)
                await signal.WaitAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            if (!_diagnostics.TryGetValue(key, out var first)) return [];
            // A server often publishes twice (syntax, then types): wait for it to go quiet.
            var seq = first.Seq;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
                if (!_diagnostics.TryGetValue(key, out var now) || now.Seq == seq) break;
                seq = now.Seq;
            }
            return _diagnostics.TryGetValue(key, out var final) ? final.Items : [];
        }
        finally { Published -= OnPublished; }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!Exited)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await RequestAsync("shutdown", null, TimeSpan.FromSeconds(2), cts.Token).ConfigureAwait(false); } catch { }
                try { await NotifyAsync("exit", null).ConfigureAwait(false); } catch { }
            }
            if (_process is { HasExited: false } && !_process.WaitForExit(1000)) _process.Kill(entireProcessTree: true);
        }
        catch { /* best effort */ }
        _process?.Dispose();
        if (_process is null) { _input.Dispose(); _output.Dispose(); }
    }
}
