using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using fuseraft.Infrastructure.Lsp;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class LspPluginTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-lsp-").FullName;
    private readonly FakeServer _server = new();
    private LspManager _manager = null!;

    public Task InitializeAsync()
    {
        File.WriteAllText(Path.Combine(_root, "util.ts"), "export function greet(name: string) {\n  return name;\n}\n");
        File.WriteAllText(Path.Combine(_root, "app.ts"), "import { greet } from './util';\nconst n: number = greet('ada');\n");
        File.WriteAllText(Path.Combine(_root, ".env.ts"), "export const key = 'secret';\n");
        _manager = new LspManager(_root, new Dictionary<string, List<string>> { ["typescript,javascript"] = ["fake"] })
        {
            Starter = (_, root, ct) => _server.ConnectAsync(root, ct),
        };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        try { Directory.Delete(_root, true); } catch { }
    }

    private LspPlugin Plugin(params string[] deny) => new(_manager, deny);

    [Fact]
    public async Task Definition_FindsTheSymbolsColumn_AndShowsTheLine()
    {
        _server.Handle("textDocument/definition", p => new JsonArray(new JsonObject
        {
            ["targetUri"] = Uri(_root, "util.ts"),
            ["targetRange"] = Range(0, 0),
            ["targetSelectionRange"] = Range(0, 16),
        }));
        var result = await Plugin().Definition("app.ts", 2, "greet");
        Assert.Equal("util.ts:1:17  export function greet(name: string) {", result);
        var asked = _server.Last("textDocument/definition")!;
        Assert.Equal(1, asked["position"]!["line"]!.GetValue<int>());
        Assert.Equal(18, asked["position"]!["character"]!.GetValue<int>());
        Assert.Equal("initialized", _server.Methods[1]);
        Assert.Contains(_server.Methods, m => m == "textDocument/didOpen");
    }

    [Fact]
    public async Task References_HideLinesOfFilesReadFileCouldNotRead()
    {
        var outside = Path.Combine(Path.GetTempPath(), "fuseraft-lsp-outside.ts");
        _server.Handle("textDocument/references", _ => new JsonArray(
            new JsonObject { ["uri"] = Uri(_root, "util.ts"), ["range"] = Range(0, 16) },
            new JsonObject { ["uri"] = Uri(_root, ".env.ts"), ["range"] = Range(0, 13) },
            new JsonObject { ["uri"] = new Uri(outside).AbsoluteUri, ["range"] = Range(4, 2) }));
        var result = await Plugin(".env*").References("util.ts", 1, "greet");
        Assert.Contains("3 locations:", result);
        Assert.Contains("util.ts:1:17  export function greet", result);
        Assert.Contains(".env.ts:1:14\n", result + "\n");
        Assert.DoesNotContain("secret", result);
        Assert.Contains($"{outside}:5:3", result);
        Assert.True(_server.Last("textDocument/references")!["context"]!["includeDeclaration"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Diagnostics_WaitForWhatTheServerPublishes_AndResyncAfterAnEdit()
    {
        _server.OnNotification = (method, p) =>
        {
            if (method is not ("textDocument/didOpen" or "textDocument/didChange")) return null;
            var uri = p["textDocument"]!["uri"]!.GetValue<string>();
            var text = method == "textDocument/didOpen" ? p["textDocument"]!["text"]!.GetValue<string>() : p["contentChanges"]![0]!["text"]!.GetValue<string>();
            var diagnostics = text.Contains(": number") ? new JsonArray(new JsonObject
            {
                ["range"] = new JsonObject { ["start"] = new JsonObject { ["line"] = 1, ["character"] = 6 }, ["end"] = new JsonObject { ["line"] = 1, ["character"] = 7 } },
                ["severity"] = 1, ["message"] = "Type 'string' is not assignable to type 'number'.", ["source"] = "ts", ["code"] = 2322,
            }) : new JsonArray();
            return new JsonObject { ["uri"] = uri, ["diagnostics"] = diagnostics };
        };
        var plugin = Plugin();
        Assert.Equal("1 error:\napp.ts:2:7 error: Type 'string' is not assignable to type 'number'. (ts 2322)", await plugin.Diagnostics("app.ts"));

        File.WriteAllText(Path.Combine(_root, "app.ts"), "import { greet } from './util';\nconst n: string = greet('ada');\n");
        Assert.Equal("No problems reported in app.ts.", await plugin.Diagnostics("app.ts"));
        Assert.Contains(_server.Methods, m => m == "textDocument/didChange");
    }

    [Fact]
    public async Task ServerRequests_AreAnswered()
    {
        _server.Handle("textDocument/hover", _ => new JsonObject { ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = "greet(name: string): string" } });
        _server.AskClientFirst = new JsonObject { ["method"] = "workspace/configuration", ["params"] = new JsonObject { ["items"] = new JsonArray(new JsonObject(), new JsonObject()) } };
        Assert.Equal("greet(name: string): string", await Plugin().Hover("app.ts", 2, "greet"));
        Assert.Equal(2, _server.ClientAnswer!["result"]!.AsArray().Count);
    }

    [Fact]
    public async Task Queries_WaitForTheServerToFinishLoading()
    {
        var loaded = false;
        _server.Notified = method =>
        {
            if (method != "textDocument/didOpen") return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(100);
                await _server.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 901, ["method"] = "window/workDoneProgress/create", ["params"] = new JsonObject { ["token"] = "load" } });
                await _server.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "$/progress", ["params"] = new JsonObject { ["token"] = "load", ["value"] = new JsonObject { ["kind"] = "begin", ["title"] = "Loading" } } });
                await Task.Delay(600);
                loaded = true;
                await _server.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "$/progress", ["params"] = new JsonObject { ["token"] = "load", ["value"] = new JsonObject { ["kind"] = "end" } } });
            });
        };
        _server.Handle("textDocument/references", _ => loaded
            ? new JsonArray(new JsonObject { ["uri"] = Uri(_root, "util.ts"), ["range"] = Range(0, 16) }, new JsonObject { ["uri"] = Uri(_root, "app.ts"), ["range"] = Range(1, 18) })
            : new JsonArray(new JsonObject { ["uri"] = Uri(_root, "util.ts"), ["range"] = Range(0, 16) }));
        Assert.Contains("2 locations:", await Plugin().References("util.ts", 1, "greet"));
    }

    [Fact]
    public async Task BadArguments_ExplainWhatToDo()
    {
        File.WriteAllText(Path.Combine(_root, "notes.md"), "hi");
        Assert.Contains("No language server is set up for .md", await Plugin().Definition("notes.md", 1, "hi"));
        Assert.Contains("'nope' isn't on line 2", await Plugin().Definition("app.ts", 2, "nope"));
        Assert.Contains("line 9 isn't one of them", await Plugin().Hover("app.ts", 9, "greet"));
        Assert.Contains("deny", (await Plugin(".env*").Diagnostics(".env.ts")).ToLowerInvariant());
        Assert.Contains("outside", (await Plugin().Diagnostics("/etc/hostname")).ToLowerInvariant());
        Assert.Empty(_server.Methods); // none of these needed the server
    }

    [Fact]
    public async Task ServerErrors_AreReported()
    {
        _server.Fail("textDocument/definition", "no project");
        Assert.Contains("Language server: no project", await Plugin().Definition("app.ts", 2, "greet"));
    }

    [Theory]
    [InlineData("const greeting = greet(x);", "greet", 17)]
    [InlineData("greet", "greet", 0)]
    [InlineData("a.$el.x", "$el", 2)]
    [InlineData("foo_bar", "bar", 4)]
    [InlineData("nothing", "zzz", null)]
    public void Column_PrefersWholeWords(string line, string symbol, int? expected) => Assert.Equal(expected, LspPlugin.Column(line, symbol));

    [Fact]
    public void ServerFor_MapsExtensionsToServersAndLanguageIds()
    {
        var manager = new LspManager(_root, new Dictionary<string, List<string>>
        {
            ["typescript,javascript"] = ["ts-ls"], ["python"] = ["pyright"], [".kiwi"] = ["kiwi-ls"], ["go"] = [],
        });
        Assert.Equal(("typescript,javascript", "typescriptreact"), Pick(manager.ServerFor("a/b.tsx")));
        Assert.Equal(("typescript,javascript", "javascript"), Pick(manager.ServerFor("x.mjs")));
        Assert.Equal(("python", "python"), Pick(manager.ServerFor("x.py")));
        Assert.Equal((".kiwi", "kiwi"), Pick(manager.ServerFor("x.KIWI")));
        Assert.Null(manager.ServerFor("x.go"));
        Assert.Null(manager.ServerFor("Makefile"));

        static (string, string) Pick((string Key, IReadOnlyList<string>, string LanguageId)? s) => (s!.Value.Key, s.Value.LanguageId);
    }

    private static string Uri(string root, string file) => new Uri(Path.Combine(root, file)).AbsoluteUri;

    private static JsonObject Range(int line, int character) => new()
    {
        ["start"] = new JsonObject { ["line"] = line, ["character"] = character },
        ["end"] = new JsonObject { ["line"] = line, ["character"] = character + 1 },
    };

    /// <summary>An in-memory language server: records what it's sent and answers with the handlers a test sets.</summary>
    private sealed class FakeServer
    {
        private readonly Dictionary<string, Func<JsonObject, JsonNode?>> _handlers = [];
        private readonly Dictionary<string, string> _failures = [];
        private readonly List<(string Method, JsonObject Params)> _received = [];
        public Func<string, JsonObject, JsonObject?>? OnNotification;
        public Action<string>? Notified;
        private ChannelStream? _output;

        public Task SendAsync(JsonObject message) => WriteAsync(_output!, message);
        public JsonObject? AskClientFirst;
        public JsonObject? ClientAnswer;

        public List<string> Methods { get { lock (_received) return [.. _received.Select(r => r.Method)]; } }
        public JsonObject? Last(string method) { lock (_received) return _received.LastOrDefault(r => r.Method == method).Params; }
        public void Handle(string method, Func<JsonObject, JsonNode?> handler) => _handlers[method] = handler;
        public void Fail(string method, string message) => _failures[method] = message;

        public Task<LspClient> ConnectAsync(string root, CancellationToken ct)
        {
            var toServer = new ChannelStream();
            var fromServer = new ChannelStream();
            _output = fromServer;
            _ = Task.Run(() => RunAsync(toServer, fromServer));
            return LspClient.ConnectAsync(toServer, fromServer, root, ct);
        }

        private async Task RunAsync(ChannelStream input, ChannelStream output)
        {
            while (await ReadAsync(input) is { } message)
            {
                var method = message["method"]?.GetValue<string>();
                var id = message["id"];
                if (method is null) { ClientAnswer = message; continue; }
                var p = message["params"] as JsonObject ?? [];
                lock (_received) _received.Add((method, p));
                if (id is null)
                {
                    if (OnNotification?.Invoke(method, p) is { } publish)
                        await WriteAsync(output, new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "textDocument/publishDiagnostics", ["params"] = publish });
                    Notified?.Invoke(method);
                    continue;
                }
                if (method != "initialize" && method != "shutdown" && AskClientFirst is { } ask)
                {
                    AskClientFirst = null;
                    ask["jsonrpc"] = "2.0";
                    ask["id"] = 900;
                    await WriteAsync(output, ask);
                    ClientAnswer = await ReadAsync(input); // the client answers before anything else
                }
                var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
                if (_failures.TryGetValue(method, out var failure))
                    response["error"] = new JsonObject { ["code"] = -32603, ["message"] = failure };
                else
                    response["result"] = method == "initialize" ? new JsonObject { ["capabilities"] = new JsonObject() }
                        : _handlers.TryGetValue(method, out var handler) ? handler(p) : null;
                await WriteAsync(output, response);
            }
        }

        private static async Task<JsonObject?> ReadAsync(ChannelStream input)
        {
            var header = new StringBuilder();
            var one = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n"))
            {
                if (await input.ReadAsync(one) == 0) return null;
                header.Append((char)one[0]);
            }
            var length = int.Parse(header.ToString().Split(':')[1].Trim());
            var body = new byte[length];
            for (var read = 0; read < length;) read += await input.ReadAsync(body.AsMemory(read));
            return JsonNode.Parse(body) as JsonObject;
        }

        private static async Task WriteAsync(ChannelStream output, JsonObject message)
        {
            var body = Encoding.UTF8.GetBytes(message.ToJsonString());
            await output.WriteAsync((byte[])[.. Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"), .. body]); // one write: senders may race
        }
    }

    /// <summary>A one-way in-memory stream: what's written is read in order; disposing ends the reads.</summary>
    private sealed class ChannelStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private byte[] _current = [];
        private int _offset;

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => _chunks.Writer.TryWrite(buffer.AsSpan(offset, count).ToArray());

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            _chunks.Writer.TryWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (_offset >= _current.Length)
            {
                if (!await _chunks.Reader.WaitToReadAsync(ct)) return 0;
                if (_chunks.Reader.TryRead(out var next)) (_current, _offset) = (next, 0);
            }
            var n = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            _chunks.Writer.TryComplete();
            base.Dispose(disposing);
        }
    }
}
