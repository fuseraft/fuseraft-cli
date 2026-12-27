using fuseraft.Infrastructure.Acp;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Nodes;
using fuseraft.Core.Models.Session;

namespace fuseraft.Cli.Acp;

/// <summary>
/// The ACP methods fuseraft answers (<c>initialize</c>, <c>session/new</c>, <c>session/load</c>, <c>session/prompt</c>,
/// <c>session/cancel</c>), each session a REPL of its own.
/// </summary>
internal sealed class AcpAgent : IAsyncDisposable
{
    public const int ProtocolVersion = 1;

    private readonly AcpConnection _client;
    private readonly ReplLauncher _launch;
    private readonly Func<string, Task<ReplSessionSnapshot?>> _loadSnapshot;
    private readonly ConcurrentDictionary<string, AcpSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<AcpSession>> _opening = new(StringComparer.Ordinal);

    public AcpAgent(AcpConnection client, ReplLauncher launch, Func<string, Task<ReplSessionSnapshot?>>? loadSnapshot = null)
    {
        _client       = client;
        _launch       = launch;
        _loadSnapshot = loadSnapshot ?? (id => ReplSessionSnapshot.LoadAsync(id));
        client.OnRequest      = HandleAsync;
        client.OnNotification = (method, p) =>
        {
            if (method == "session/cancel" && Session(p) is { } session) _ = session.CancelAsync();
        };
    }

    private Task<AcpReply> HandleAsync(string method, JsonObject? p) => method switch
    {
        "initialize"     => Task.FromResult(Initialize(p)),
        "authenticate"   => Task.FromResult(new AcpReply(new JsonObject())),
        "session/new"    => NewSessionAsync(p),
        "session/load"   => LoadSessionAsync(p),
        "session/prompt" => PromptAsync(p),
        _ => throw new AcpException(AcpException.MethodNotFound, $"Method not found: {method}"),
    };

    private static AcpReply Initialize(JsonObject? p)
    {
        var asked = p?["protocolVersion"] is JsonValue v && v.TryGetValue(out int version) ? version : ProtocolVersion;
        return new AcpReply(new JsonObject
        {
            ["protocolVersion"] = Math.Min(asked, ProtocolVersion),
            ["agentCapabilities"] = new JsonObject
            {
                ["loadSession"]        = true,
                ["promptCapabilities"] = new JsonObject { ["image"] = true, ["audio"] = false, ["embeddedContext"] = true },
                ["mcpCapabilities"]    = new JsonObject { ["http"] = true, ["sse"] = true },
            },
            ["agentInfo"] = new JsonObject
            {
                ["name"]    = "fuseraft",
                ["title"]   = "fuseraft",
                ["version"] = typeof(AcpAgent).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
            },
            ["authMethods"] = new JsonArray(),
        });
    }

    private async Task<AcpReply> NewSessionAsync(JsonObject? p)
    {
        var cwd     = Cwd(p);
        var mcp     = AcpTranslator.McpServers(p?["mcpServers"] as JsonArray);
        var session = await AcpSession.StartAsync(_launch, _client, cwd, resumeId: null, mcp);
        Track(session);
        return new AcpReply(new JsonObject { ["sessionId"] = session.Id }, () => session.SendUpdateAsync(AcpTranslator.AvailableCommands(session.Commands)));
    }

    // The whole chat goes back to the client as updates before the response, as ACP asks. It comes from the saved
    // snapshot rather than the REPL's own replay, which shows only the last few turns.
    private async Task<AcpReply> LoadSessionAsync(JsonObject? p)
    {
        var id = AcpTranslator.Str(p, "sessionId");
        if (string.IsNullOrWhiteSpace(id) || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw AcpException.BadParams("sessionId is missing or isn't a fuseraft session ID.");
        var cwd = Cwd(p);

        var snapshot = await _loadSnapshot(id) ?? throw new AcpException(AcpException.NotFound, $"No saved fuseraft session {id}.");

        if (!_sessions.TryGetValue(id, out var session))
        {
            var opening = _opening.GetOrAdd(id, _ => AcpSession.StartAsync(_launch, _client, cwd, id, AcpTranslator.McpServers(p?["mcpServers"] as JsonArray)));
            try { session = await opening; }
            finally { _opening.TryRemove(id, out _); }
            Track(session);
        }
        else if (session.Busy)
            throw new AcpException(AcpException.InternalError, $"Session {id} is answering a prompt; load it again once it's done.");

        // The REPL moves into the directory a chat ran in, so paths are shown relative to that one.
        if (!string.IsNullOrWhiteSpace(snapshot.Cwd)) session.Translator.Cwd = snapshot.Cwd;
        foreach (var update in session.Translator.Replay(snapshot.RestoreHistory()))
            await session.SendUpdateAsync(update);
        await session.SendUpdateAsync(AcpTranslator.AvailableCommands(session.Commands));
        return new AcpReply(new JsonObject());
    }

    private async Task<AcpReply> PromptAsync(JsonObject? p)
    {
        var session = Session(p) ?? throw new AcpException(AcpException.NotFound, $"Unknown session {AcpTranslator.Str(p, "sessionId")}.");
        var prompt  = p?["prompt"] as JsonArray ?? throw AcpException.BadParams("prompt is required.");
        var line    = session.Translator.UserInput(prompt);

        if (AcpTranslator.BlockedCommand(JsonNode.Parse(line)?["text"]?.GetValue<string>() ?? string.Empty) is { } blocked)
        {
            await session.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"`{blocked}` isn't available here: each editor thread is one fuseraft chat. Start a new thread instead.",
                },
            });
            return new AcpReply(new JsonObject { ["stopReason"] = "end_turn" });
        }

        var stopReason = await session.PromptAsync(line);
        return new AcpReply(new JsonObject { ["stopReason"] = stopReason });
    }

    private AcpSession? Session(JsonObject? p) =>
        AcpTranslator.Str(p, "sessionId") is { } id && _sessions.TryGetValue(id, out var session) ? session : null;

    private void Track(AcpSession session)
    {
        _sessions[session.Id] = session;
        session.Exited += s => _sessions.TryRemove(new KeyValuePair<string, AcpSession>(s.Id, s));
    }

    private static string Cwd(JsonObject? p)
    {
        var cwd = AcpTranslator.Str(p, "cwd");
        if (string.IsNullOrWhiteSpace(cwd) || !Path.IsPathFullyQualified(cwd))
            throw AcpException.BadParams("cwd must be an absolute path.");
        if (!Directory.Exists(cwd)) throw AcpException.BadParams($"cwd doesn't exist: {cwd}");
        return cwd;
    }

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(_sessions.Values.Select(s => s.DisposeAsync().AsTask()));
        _sessions.Clear();
    }
}
