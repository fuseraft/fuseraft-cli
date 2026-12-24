using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace fuseraft.Infrastructure.Browser;

/// <summary>
/// A Chromium run over the DevTools protocol with a throwaway profile: one page, every request it makes checked by a
/// <see cref="BrowserHostPolicy"/>, and its console, errors and blocked requests kept for <c>browser_console</c>.
/// </summary>
public sealed partial class CdpBrowser : IAsyncDisposable
{
    const int MaxLog = 300;
    static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    readonly Process _process;
    readonly ClientWebSocket _socket;
    readonly string _profile;
    readonly BrowserHostPolicy _policy;
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    readonly ConcurrentQueue<string> _log = new();
    readonly CancellationTokenSource _closing = new();
    int _nextId;
    string _session = "";
    event Action<string, JsonNode?>? Event;

    /// <summary>Console lines, uncaught errors and blocked requests since the last <see cref="TakeLog"/>.</summary>
    public int PendingLogCount => _log.Count;

    public bool Exited => _process.HasExited || _socket.State != WebSocketState.Open;

    CdpBrowser(Process process, ClientWebSocket socket, string profile, BrowserHostPolicy policy)
    {
        (_process, _socket, _profile, _policy) = (process, socket, profile, policy);
        _ = Task.Run(ReceiveLoopAsync);
    }

    [GeneratedRegex(@"DevTools listening on (ws://\S+)")]
    private static partial Regex ListeningPattern();

    public static async Task<CdpBrowser> LaunchAsync(string executable, BrowserHostPolicy policy, bool headed, CancellationToken ct)
    {
        var profile = Path.Combine(Path.GetTempPath(), "fuseraft-browser-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(profile);
        var psi = new ProcessStartInfo(executable)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        string[] args =
        [
            "--remote-debugging-port=0", $"--user-data-dir={profile}", "--no-first-run", "--no-default-browser-check",
            "--disable-extensions", "--disable-background-networking", "--disable-sync", "--disable-component-update",
            "--disable-default-apps", "--mute-audio", "--window-size=1280,800", "--password-store=basic", "--use-mock-keychain",
        ];
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        if (!headed) psi.ArgumentList.Add("--headless=new");
        psi.ArgumentList.Add("about:blank");
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"couldn't start {executable}");
        _ = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = new StringBuilder();
        string? endpoint = null;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                while (endpoint is null && await process.StandardError.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
                {
                    if (stderr.Length < 4000) stderr.AppendLine(line);
                    if (ListeningPattern().Match(line) is { Success: true } m) endpoint = m.Groups[1].Value;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        if (endpoint is null)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            TryDelete(profile);
            throw new InvalidOperationException($"{Path.GetFileName(executable)} didn't start its DevTools endpoint. {stderr.ToString().Trim()}".Trim());
        }
        _ = Task.Run(async () => { while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } });

        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.Zero;
        await socket.ConnectAsync(new Uri(endpoint), ct).ConfigureAwait(false);
        var browser = new CdpBrowser(process, socket, profile, policy);
        try { await browser.AttachAsync(ct).ConfigureAwait(false); }
        catch { await browser.DisposeAsync().ConfigureAwait(false); throw; }
        return browser;
    }

    async Task AttachAsync(CancellationToken ct)
    {
        var target = await SendAsync("Target.createTarget", new JsonObject { ["url"] = "about:blank" }, ct, session: false).ConfigureAwait(false);
        var attached = await SendAsync("Target.attachToTarget", new JsonObject { ["targetId"] = target?["targetId"]?.GetValue<string>(), ["flatten"] = true }, ct, session: false).ConfigureAwait(false);
        _session = attached?["sessionId"]?.GetValue<string>() ?? throw new InvalidOperationException("couldn't attach to the page");
        Event += OnEvent;
        await SendAsync("Page.enable", null, ct).ConfigureAwait(false);
        await SendAsync("Runtime.enable", null, ct).ConfigureAwait(false);
        await SendAsync("Log.enable", null, ct).ConfigureAwait(false);
        await SendAsync("Fetch.enable", new JsonObject { ["patterns"] = new JsonArray(new JsonObject { ["urlPattern"] = "*" }) }, ct).ConfigureAwait(false);
        // Service workers fetch outside the page's interception.
        await SendAsync("Network.enable", null, ct).ConfigureAwait(false);
        await SendAsync("Network.setBypassServiceWorker", new JsonObject { ["bypass"] = true }, ct).ConfigureAwait(false);
    }

    void OnEvent(string method, JsonNode? p)
    {
        switch (method)
        {
            case "Fetch.requestPaused":
                _ = Task.Run(() => DecideAsync(p));
                break;
            case "Runtime.consoleAPICalled":
                var args = p?["args"]?.AsArray().Select(a => a?["value"]?.ToString() ?? a?["description"]?.ToString() ?? a?["type"]?.ToString()) ?? [];
                var frame = p?["stackTrace"]?["callFrames"]?[0];
                Log($"console.{p?["type"]}: {string.Join(' ', args)}{Where(frame?["url"]?.ToString(), frame?["lineNumber"]?.GetValue<int>())}");
                break;
            case "Runtime.exceptionThrown":
                var details = p?["exceptionDetails"];
                Log($"uncaught: {details?["exception"]?["description"] ?? details?["text"]}{Where(details?["url"]?.ToString(), details?["lineNumber"]?.GetValue<int>())}");
                break;
            case "Log.entryAdded":
                var entry = p?["entry"];
                Log($"{entry?["level"]}: {entry?["text"]}{Where(entry?["url"]?.ToString(), entry?["lineNumber"]?.GetValue<int>())}");
                break;
        }
    }

    static string Where(string? url, int? line) => string.IsNullOrEmpty(url) ? "" : $" ({url}{(line is { } l ? $":{l + 1}" : "")})";

    async Task DecideAsync(JsonNode? p)
    {
        var id = p?["requestId"]?.GetValue<string>();
        var url = p?["request"]?["url"]?.GetValue<string>() ?? "";
        if (id is null) return;
        try
        {
            if (await _policy.CheckAsync(url).ConfigureAwait(false) is { } denial)
            {
                Log($"blocked: {Short(url)} ({denial})");
                await SendAsync("Fetch.failRequest", new JsonObject { ["requestId"] = id, ["errorReason"] = "BlockedByClient" }, _closing.Token).ConfigureAwait(false);
            }
            else
                await SendAsync("Fetch.continueRequest", new JsonObject { ["requestId"] = id }, _closing.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* the page or browser went away */ }
    }

    static string Short(string url) => url.Length > 200 ? url[..200] + "…" : url;

    void Log(string line)
    {
        _log.Enqueue(line.Length > 1000 ? line[..1000] + "…" : line);
        while (_log.Count > MaxLog) _log.TryDequeue(out _);
    }

    public List<string> TakeLog()
    {
        var lines = new List<string>();
        while (_log.TryDequeue(out var line)) lines.Add(line);
        return lines;
    }

    public IReadOnlyList<string> PeekLog() => [.. _log];

    /// <summary>Loads <paramref name="url"/> and waits for its load event; null on success, else Chrome's error.</summary>
    public async Task<string?> NavigateAsync(string url, CancellationToken ct)
    {
        var loaded = WaitForEvent("Page.loadEventFired", TimeSpan.FromSeconds(30), ct);
        var result = await SendAsync("Page.navigate", new JsonObject { ["url"] = url }, ct).ConfigureAwait(false);
        if (result?["errorText"]?.GetValue<string>() is { Length: > 0 } error) return error;
        await loaded.ConfigureAwait(false);
        await SettleAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Gives the page a moment to react (a navigation, a re-render) and waits for it to finish loading.</summary>
    public async Task SettleAsync(CancellationToken ct)
    {
        await Task.Delay(300, ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (await EvaluateAsync("document.readyState", ct).ConfigureAwait(false) is JsonValue v && v.ToString() == "complete") return;
            }
            catch (InvalidOperationException) { /* mid-navigation: the context went away */ }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Runs <paramref name="expression"/> in the page and returns its value (awaiting a promise).</summary>
    public async Task<JsonNode?> EvaluateAsync(string expression, CancellationToken ct)
    {
        var result = await SendAsync("Runtime.evaluate", new JsonObject
        {
            ["expression"] = expression, ["returnByValue"] = true, ["awaitPromise"] = true,
        }, ct).ConfigureAwait(false);
        if (result?["exceptionDetails"] is { } ex)
            throw new InvalidOperationException(ex["exception"]?["description"]?.ToString() ?? ex["text"]?.ToString() ?? "script failed");
        return result?["result"]?["value"];
    }

    public async Task ClickAsync(double x, double y, CancellationToken ct)
    {
        foreach (var type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
            await SendAsync("Input.dispatchMouseEvent", new JsonObject
            {
                ["type"] = type, ["x"] = x, ["y"] = y, ["button"] = "left", ["clickCount"] = type == "mouseMoved" ? 0 : 1,
            }, ct).ConfigureAwait(false);
    }

    public Task InsertTextAsync(string text, CancellationToken ct) =>
        SendAsync("Input.insertText", new JsonObject { ["text"] = text }, ct);

    public async Task PressEnterAsync(CancellationToken ct)
    {
        await SendAsync("Input.dispatchKeyEvent", new JsonObject { ["type"] = "keyDown", ["key"] = "Enter", ["code"] = "Enter", ["windowsVirtualKeyCode"] = 13, ["text"] = "\r" }, ct).ConfigureAwait(false);
        await SendAsync("Input.dispatchKeyEvent", new JsonObject { ["type"] = "keyUp", ["key"] = "Enter", ["code"] = "Enter", ["windowsVirtualKeyCode"] = 13 }, ct).ConfigureAwait(false);
    }

    public async Task<byte[]> ScreenshotAsync(bool fullPage, string format, CancellationToken ct)
    {
        var parameters = new JsonObject { ["format"] = format };
        if (format == "jpeg") parameters["quality"] = 70;
        if (fullPage)
        {
            var metrics = await SendAsync("Page.getLayoutMetrics", null, ct).ConfigureAwait(false);
            var size = metrics?["cssContentSize"] ?? metrics?["contentSize"];
            var width = Math.Min(size?["width"]?.GetValue<double>() ?? 1280, 4000);
            var height = Math.Min(size?["height"]?.GetValue<double>() ?? 800, 12000);
            parameters["captureBeyondViewport"] = true;
            parameters["clip"] = new JsonObject { ["x"] = 0, ["y"] = 0, ["width"] = width, ["height"] = height, ["scale"] = 1 };
        }
        var shot = await SendAsync("Page.captureScreenshot", parameters, ct).ConfigureAwait(false);
        return Convert.FromBase64String(shot?["data"]?.GetValue<string>() ?? "");
    }

    async Task WaitForEvent(string name, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(string method, JsonNode? _) { if (method == name) tcs.TrySetResult(); }
        Event += Handler;
        try { await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false); }
        catch (TimeoutException) { /* a page that never finishes loading still has something to show */ }
        finally { Event -= Handler; }
    }

    async Task<JsonNode?> SendAsync(string method, JsonNode? parameters, CancellationToken ct, bool session = true)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
        if (session) message["sessionId"] = _session;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try { await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
            try { return await tcs.Task.WaitAsync(CommandTimeout, ct).ConfigureAwait(false); }
            catch (TimeoutException) { throw new TimeoutException($"the browser didn't answer {method} within {CommandTimeout.TotalSeconds:0}s"); }
        }
        finally { _pending.TryRemove(id, out _); }
    }

    async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                var result = await _socket.ReceiveAsync(buffer, _closing.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                JsonNode? node;
                try { node = JsonNode.Parse(message.GetBuffer().AsSpan(0, (int)message.Length)); }
                catch (JsonException) { node = null; }
                message.SetLength(0);
                if (node is not JsonObject obj) continue;
                if (obj["id"] is JsonValue idValue && idValue.TryGetValue<int>(out var id))
                {
                    if (!_pending.TryGetValue(id, out var tcs)) continue;
                    if (obj["error"] is { } error) tcs.TrySetException(new InvalidOperationException(error["message"]?.ToString() ?? error.ToJsonString()));
                    else tcs.TrySetResult(obj["result"]);
                }
                else if (obj["method"]?.GetValue<string>() is { } method)
                    Event?.Invoke(method, obj["params"]);
            }
        }
        catch (Exception) { /* closed */ }
        finally
        {
            foreach (var pending in _pending.Values) pending.TrySetException(new InvalidOperationException("the browser closed"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _closing.Cancel();
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await SendAsync("Browser.close", null, cts.Token, session: false).ConfigureAwait(false); } catch { }
            }
        }
        catch { }
        _socket.Dispose();
        try { if (!_process.WaitForExit(2000)) _process.Kill(entireProcessTree: true); } catch { }
        _process.Dispose();
        TryDelete(_profile);
    }

    static void TryDelete(string dir)
    {
        for (var i = 0; i < 5; i++)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); return; }
            catch (IOException) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}
