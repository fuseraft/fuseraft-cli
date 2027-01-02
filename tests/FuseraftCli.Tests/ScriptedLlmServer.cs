using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FuseraftCli.Tests;

/// <summary>
/// A fake OpenAI-compatible chat-completions endpoint for driving a real orchestration end to end.
/// <see cref="Reply"/> sees each request and returns either text or a list of tool calls; the
/// server answers in the shape the request asked for (streamed or not).
/// </summary>
internal sealed class ScriptedLlmServer : IAsyncDisposable
{
    /// <summary>What the model says next: plain text, or tool calls (name, JSON arguments).</summary>
    internal sealed record Turn(string? Text, IReadOnlyList<(string Name, string Args)> Calls)
    {
        public static Turn Say(string text) => new(text, []);
        public static Turn Call(string name, object args) => new(null, [(name, JsonSerializer.Serialize(args))]);

        /// <summary>A tool call with a fixed id, as providers that number calls per conversation send.</summary>
        public static Turn CallAs(string id, string name, object args) => Call(name, args) with { Id = id };

        /// <summary>The first call's id; random when null.</summary>
        public string? Id { get; init; }
    }

    /// <summary>A parsed request: the system prompt and the messages after it.</summary>
    internal sealed record Request(string System, JsonArray Messages)
    {
        /// <summary>The whole request body, as sent.</summary>
        public JsonObject Body { get; init; } = [];

        /// <summary>The request's HTTP headers.</summary>
        public System.Collections.Specialized.NameValueCollection Headers { get; init; } = [];

        /// <summary>Results of tool calls already made in this request's conversation.</summary>
        public int ToolResults => Messages.Count(m => m?["role"]?.GetValue<string>() == "tool");

        public bool SystemMentions(string text) => System.Contains(text, StringComparison.Ordinal);

        /// <summary>True once the conversation holds <paramref name="text"/> anywhere, a tool call's arguments included.</summary>
        public bool Saw(string text) => Messages.ToJsonString().Contains(text, StringComparison.Ordinal);
    }

    private readonly LoopbackHttpServer _server;
    private int _calls;

    public ScriptedLlmServer(Func<Request, Turn> reply)
    {
        _server = new LoopbackHttpServer(async (req, res, body) =>
        {
            var json = JsonNode.Parse(body)!.AsObject();
            var messages = json["messages"]!.AsArray();
            var system = string.Join("\n", messages
                .Where(m => m?["role"]?.GetValue<string>() == "system")
                .Select(m => m!["content"] is JsonValue v ? v.GetValue<string>() : m["content"]!.ToJsonString()));
            var request = new Request(system, messages) { Body = json, Headers = req.Headers };
            _requests.Enqueue(request);
            var turn = reply(request);
            Interlocked.Increment(ref _calls);

            if (json["stream"]?.GetValue<bool>() == true)
                await StreamAsync(res, turn);
            else
                await LoopbackHttpServer.Respond(res, 200, Completion(turn));
        });
    }

    public string Endpoint => _server.BaseUrl + "/v1";

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Every request received, in order.</summary>
    public IReadOnlyList<Request> Requests => [.. _requests];

    private readonly System.Collections.Concurrent.ConcurrentQueue<Request> _requests = new();

    private static string Completion(Turn turn)
    {
        var message = new JsonObject { ["role"] = "assistant", ["content"] = turn.Text };
        if (turn.Calls.Count > 0)
            message["tool_calls"] = ToolCalls(turn);
        return new JsonObject
        {
            ["id"] = "chatcmpl-test",
            ["object"] = "chat.completion",
            ["created"] = 0,
            ["model"] = "scripted",
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["message"] = message,
                ["finish_reason"] = turn.Calls.Count > 0 ? "tool_calls" : "stop",
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 5, ["total_tokens"] = 15 },
        }.ToJsonString();
    }

    private static JsonArray ToolCalls(Turn turn)
    {
        var calls = new JsonArray();
        var i = 0;
        foreach (var (name, args) in turn.Calls)
            calls.Add(new JsonObject
            {
                ["index"] = i,
                ["id"] = i == 0 && turn.Id is { } id ? id : $"call_{Guid.NewGuid():N}",
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = name, ["arguments"] = args },
            }.Also(_ => i++));
        return calls;
    }

    private static async Task StreamAsync(HttpListenerResponse res, Turn turn)
    {
        res.StatusCode = 200;
        res.ContentType = "text/event-stream";
        var delta = new JsonObject { ["role"] = "assistant" };
        if (turn.Text is not null) delta["content"] = turn.Text;
        if (turn.Calls.Count > 0) delta["tool_calls"] = ToolCalls(turn);
        var chunk = new JsonObject
        {
            ["id"] = "chatcmpl-test",
            ["object"] = "chat.completion.chunk",
            ["created"] = 0,
            ["model"] = "scripted",
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["delta"] = delta,
                ["finish_reason"] = turn.Calls.Count > 0 ? "tool_calls" : "stop",
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 5, ["total_tokens"] = 15 },
        };
        var bytes = Encoding.UTF8.GetBytes($"data: {chunk.ToJsonString()}\n\ndata: [DONE]\n\n");
        await res.OutputStream.WriteAsync(bytes);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}

internal static class JsonNodeExtensions
{
    public static T Also<T>(this T node, Action<T> action) { action(node); return node; }
}
