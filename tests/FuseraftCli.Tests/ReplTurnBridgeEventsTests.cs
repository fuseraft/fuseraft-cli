using System.Runtime.CompilerServices;
using System.Text.Json;
using fuseraft.Infrastructure.Plugins;
using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;

namespace FuseraftCli.Tests;

/// <summary>
/// The VS Code panel draws a turn the way the full-screen REPL does — thinking, each tool call with its result, each
/// changed file with its line counts, messages sent mid-turn — from bridge events the turn emits in JSON mode.
/// </summary>
[Collection("FuseraftHomeEnv")]
public sealed class ReplTurnBridgeEventsTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"fuseraft-bridge-{Guid.NewGuid():N}");
    private readonly List<ReplSessionContext> _contexts = [];
    private readonly TextWriter _originalWriter = ReplJsonBridge.Writer;
    private readonly StringWriter _events = new();

    public ReplTurnBridgeEventsTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
        ReplJsonBridge.Writer = _events;
    }

    public void Dispose()
    {
        ReplJsonBridge.Writer = _originalWriter;
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        foreach (var c in _contexts) { c.Emitter.Dispose(); c.Factory.Dispose(); }
        try { Directory.Delete(_home, recursive: true); } catch { /* best effort */ }
    }

    // Streams the given updates as one model call, running `during` partway through, the way the
    // function-invocation loop would surface a call and its result.
    private sealed class ScriptedChatClient(IReadOnlyList<ChatResponseUpdate> updates, Action? during = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (var i = 0; i < updates.Count; i++)
            {
                if (i == updates.Count / 2) during?.Invoke();
                await Task.Yield();
                yield return updates[i];
            }
        }

        public object? GetService(Type serviceType, object? key = null) => serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }

    private static ChatResponseUpdate Update(params AIContent[] contents) => new(ChatRole.Assistant, [.. contents]);

    private ReplSessionContext NewContext(IChatClient client, ReplStdinPump? pump = null)
    {
        var eventsPath = Path.Combine(_home, $"events-{Guid.NewGuid():N}.jsonl");
        var ctx = new ReplSessionContext(
            cwd: _home, sessionId: "bridge-session", startedAt: DateTime.UtcNow,
            modelId: "test-model", modelConfig: new() { ModelId = "test-model" },
            userCfg: null, client: client, factory: new ChatClientFactory(),
            keyStore: new UnavailableKeyStore(),
            emitter: new EventEmitter(eventsPath), eventsPath: eventsPath,
            memoryStore: MemoryStore.CreateForTest(Path.Combine(_home, $"mem-{Guid.NewGuid():N}")),
            toolsByCategory: new(StringComparer.OrdinalIgnoreCase), systemPrompt: "test system prompt", pendingSave: false,
            adaptiveTrimTracker: new())
        {
            StdinPump = pump,
        };
        ctx.JsonMode = true;
        _contexts.Add(ctx);
        return ctx;
    }

    private List<JsonElement> Events(string type) =>
        [.. _events.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Where(e => e.GetProperty("type").GetString() == type)];

    private static Task RunTurnAsync(ReplSessionContext ctx, string input = "go") =>
        ReplTurn.ExecuteAsync(ctx, input, isStepRequest: false, capturePlan: false, activeStep: null, CancellationToken.None);

    [Fact]
    public async Task Turn_EmitsThinking_ToolCall_ToolResult_AndFileChange()
    {
        var args = new Dictionary<string, object?> { ["path"] = "notes.txt", ["content"] = "hello" };
        var ctx = NewContext(new ScriptedChatClient(
        [
            Update(new TextReasoningContent("weighing it up")),
            Update(new FunctionCallContent("call-1", "write_file", args)),
            Update(new FunctionResultContent("call-1", "Wrote notes.txt")),
            Update(new TextContent("Done.")),
        ]));
        ctx.FileWriteStats[Path.GetFullPath(Path.Combine(_home, "notes.txt"))] = (3, 1);

        await RunTurnAsync(ctx);

        Assert.Equal("weighing it up", Assert.Single(Events("thinking")).GetProperty("text").GetString());

        var call = Assert.Single(Events("tool_call"));
        Assert.Equal("call-1", call.GetProperty("id").GetString());
        Assert.Equal("write_file", call.GetProperty("name").GetString());
        Assert.Contains("notes.txt", call.GetProperty("summary").GetString());

        var result = Assert.Single(Events("tool_result"));
        Assert.Equal("call-1", result.GetProperty("id").GetString());
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Contains("Wrote notes.txt", result.GetProperty("output").GetString());

        var change = Assert.Single(Events("file_changed"));
        Assert.Equal("notes.txt", change.GetProperty("path").GetString());
        Assert.Equal("A", change.GetProperty("sigil").GetString());
        Assert.Equal(3, change.GetProperty("added").GetInt32());
        Assert.Equal(1, change.GetProperty("removed").GetInt32());
        Assert.Equal("call-1", change.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, change.GetProperty("newText").ValueKind);
    }

    [Fact]
    public async Task TodoWrite_SendsTheWholeList()
    {
        var ctx = NewContext(new ScriptedChatClient(
        [
            Update(new FunctionCallContent("call-1", "todo_write", new Dictionary<string, object?>())),
            Update(new FunctionResultContent("call-1", "Todo list updated.")),
            Update(new TextContent("Planned.")),
        ]));
        ctx.Todo = new TodoPlugin();
        ctx.Todo.Restore([new TodoItem { Content = "Read the receipts", Status = "in_progress" }, new TodoItem { Content = "Build the sheet" }]);

        await RunTurnAsync(ctx);

        var items = Assert.Single(Events("todo")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("Read the receipts", items[0].GetProperty("content").GetString());
        Assert.Equal("in_progress", items[0].GetProperty("status").GetString());
        Assert.Equal("pending", items[1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task AFailedTodoWrite_SendsNoList()
    {
        var ctx = NewContext(new ScriptedChatClient(
        [
            Update(new FunctionCallContent("call-1", "todo_write", new Dictionary<string, object?>())),
            Update(new FunctionResultContent("call-1", "x") { Exception = new InvalidOperationException("bad list") }),
            Update(new TextContent("Oops.")),
        ]));
        ctx.Todo = new TodoPlugin();

        await RunTurnAsync(ctx);

        Assert.Empty(Events("todo"));
    }

    [Fact]
    public async Task FileChanged_CarriesTheTexts_WhenTheWriteKeptThem()
    {
        var args = new Dictionary<string, object?> { ["path"] = "notes.txt", ["content"] = "new" };
        var ctx = NewContext(new ScriptedChatClient(
        [
            Update(new FunctionCallContent("call-1", "write_file", args)),
            Update(new FunctionResultContent("call-1", "Wrote notes.txt")),
            Update(new TextContent("Done.")),
        ]));
        ctx.FileWriteDiffs[Path.GetFullPath(Path.Combine(_home, "notes.txt"))] = ("old", "new");

        await RunTurnAsync(ctx);

        var change = Assert.Single(Events("file_changed"));
        Assert.Equal("old", change.GetProperty("oldText").GetString());
        Assert.Equal("new", change.GetProperty("newText").GetString());
        Assert.Empty(ctx.FileWriteDiffs);
    }

    [Fact]
    public async Task FailedTool_IsNotOk_AndReportsNoFileChange()
    {
        var args = new Dictionary<string, object?> { ["path"] = "notes.txt", ["content"] = "hello" };
        var ctx = NewContext(new ScriptedChatClient(
        [
            Update(new FunctionCallContent("call-1", "write_file", args)),
            Update(new FunctionResultContent("call-1", "[DENIED] Action blocked by user.")),
            Update(new TextContent("Okay, I won't.")),
        ]));

        await RunTurnAsync(ctx);

        Assert.False(Assert.Single(Events("tool_result")).GetProperty("ok").GetBoolean());
        Assert.Empty(Events("file_changed"));
    }

    [Fact]
    public async Task HugeToolOutput_IsCapped()
    {
        var ctx = NewContext(new ScriptedChatClient(
        [
            Update(new FunctionCallContent("call-1", "read_file", new Dictionary<string, object?> { ["path"] = "big.log" })),
            Update(new FunctionResultContent("call-1", new string('x', ReplJsonBridge.MaxToolOutputChars + 500))),
            Update(new TextContent("That's a big file.")),
        ]));

        await RunTurnAsync(ctx);

        var output = Assert.Single(Events("tool_result")).GetProperty("output").GetString()!;
        Assert.True(output.Length < ReplJsonBridge.MaxToolOutputChars + 100);
        Assert.Contains("500 more characters", output);
    }

    [Fact]
    public async Task MessageSentMidTurn_JoinsThroughThePump_AndCarriesWhenTheTurnDoesNotReadIt()
    {
        var pump = new ReplStdinPump(new StringReader(""), () => null);
        bool? taken = null;
        // One model call and no tool results, so the turn never reaches a point where it could read the message.
        var client = new ReplInterjectingChatClient(new ScriptedChatClient(
            [Update(new TextContent("Working")), Update(new TextContent(" on it."))],
            during: () => taken = pump.Interject?.Invoke("also add tests")));
        var ctx = NewContext(client, pump);
        ReplTurn.AcceptMidTurnMessages(ctx);

        await RunTurnAsync(ctx);

        Assert.True(taken);
        Assert.Equal("also add tests", ctx.CarriedInput);
        var carried = Assert.Single(Events("interjection"));
        Assert.Equal("carried", carried.GetProperty("status").GetString());
        Assert.Equal(1, carried.GetProperty("count").GetInt32());
    }

    // Records what each model call was sent.
    private sealed class RecordingChatClient : IChatClient
    {
        public List<List<ChatMessage>> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Add([.. messages]);
            await Task.Yield();
            yield return Update(new TextContent("Noted."));
        }

        public object? GetService(Type serviceType, object? key = null) => serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }

    [Fact]
    public async Task WhatWasSentBetweenTurns_TheNextTurnsFirstModelCallReads()
    {
        // As between the turns of a /goal run: one message the last turn left unread, one sent during the audit.
        var client = new RecordingChatClient();
        var ctx = NewContext(client);
        ctx.CarriedInput = "use the v2 API";
        ctx.Interjections.Enqueue("and keep it short");

        await RunTurnAsync(ctx, "[Goal follow-up] b.txt is missing.");

        var sent = Assert.Single(client.Calls);
        Assert.Equal(["[Goal follow-up] b.txt is missing.", "use the v2 API\n\nand keep it short"],
            sent.Where(m => m.Role == ChatRole.User).Select(m => m.Text).TakeLast(2));
        Assert.Null(ctx.CarriedInput);
        Assert.True(ctx.Interjections.IsEmpty);
        Assert.Equal(1, Assert.Single(Events("interjection")).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task APlanStep_LeavesWhatWasSentForLater()
    {
        var client = new RecordingChatClient();
        var ctx = NewContext(client);
        ctx.StepClient = client;
        ctx.Interjections.Enqueue("after the plan, check the docs");

        await ReplTurn.ExecuteAsync(ctx, "[Step 1 of 2] do it", isStepRequest: true, capturePlan: false,
            activeStep: null, CancellationToken.None);

        Assert.DoesNotContain(Assert.Single(client.Calls), m => m.Text.Contains("check the docs"));
        Assert.Equal("after the plan, check the docs", Assert.Single(ctx.Interjections));
    }

    [Fact]
    public void StatusEvent_CarriesTheStatusLine()
    {
        var json = JsonSerializer.SerializeToElement(
            ReplTurn.StatusEvent(new ReplStatus("grok-4.5", 3, 0.45678, ContextLevel.Near, ["hitl", "safe"], Input: 12_000, Output: 800, Cached: 9_000)),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        Assert.Equal("status", json.GetProperty("type").GetString());
        Assert.Equal("grok-4.5", json.GetProperty("model").GetString());
        Assert.Equal(3, json.GetProperty("turn").GetInt32());
        Assert.Equal(0.4568, json.GetProperty("context").GetDouble());
        Assert.Equal("near", json.GetProperty("level").GetString());
        Assert.Equal(["hitl", "safe"], json.GetProperty("modes").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal(12_000, json.GetProperty("input").GetInt64());
        Assert.Equal(800, json.GetProperty("output").GetInt64());
        Assert.Equal(9_000, json.GetProperty("cached").GetInt64());
    }
}
