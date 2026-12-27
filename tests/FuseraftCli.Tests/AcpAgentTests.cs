using fuseraft.Infrastructure.Acp;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using fuseraft.Cli.Acp;
using fuseraft.Core.Models.Config;
using fuseraft.Core.Models.Session;

namespace FuseraftCli.Tests;

/// <summary>The ACP methods against a scripted REPL: what reaches the client, and what reaches the REPL.</summary>
public sealed class AcpAgentTests : IDisposable
{
    private readonly string _cwd = Directory.CreateTempSubdirectory("fuseraft-acp-").FullName;
    private readonly AcpTestClient _client = new();
    private readonly List<(string Cwd, string? ResumeId, IReadOnlyList<McpServerConfig> Mcp)> _launches = [];
    private readonly Dictionary<string, ReplSessionSnapshot> _saved = [];
    private FakeRepl _repl = new();

    public AcpAgentTests()
    {
        _ = new AcpAgent(_client.Connection, (cwd, resumeId, mcp) =>
        {
            _launches.Add((cwd, resumeId, mcp));
            return _repl;
        }, id => Task.FromResult(_saved.GetValueOrDefault(id)));
    }

    public void Dispose() => Directory.Delete(_cwd, recursive: true);

    private async Task<string> NewSessionAsync(object? mcpServers = null)
    {
        var response = await _client.RequestAsync("session/new", new JsonObject
        {
            ["cwd"] = _cwd,
            ["mcpServers"] = mcpServers is null ? new JsonArray() : System.Text.Json.JsonSerializer.SerializeToNode(mcpServers),
        });
        return response["result"]!["sessionId"]!.GetValue<string>();
    }

    private Task<JsonObject> PromptAsync(string sessionId, string text) =>
        _client.RequestAsync("session/prompt", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        });

    private static bool IsUserInput(JsonObject line) => line["type"]?.GetValue<string>() == "user_input";

    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 1)]
    public async Task Initialize_settles_on_a_version_both_speak(int asked, int agreed)
    {
        var response = await _client.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = asked });

        var result = response["result"]!;
        Assert.Equal(agreed, result["protocolVersion"]!.GetValue<int>());
        Assert.True(result["agentCapabilities"]!["loadSession"]!.GetValue<bool>());
        Assert.Equal("fuseraft", result["agentInfo"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_new_session_is_a_repl_in_its_cwd_under_the_repls_id()
    {
        var id = await NewSessionAsync();

        Assert.Equal("abc12345", id);
        Assert.Equal(_cwd, Assert.Single(_launches).Cwd);
        Assert.Null(_launches[0].ResumeId);
        var commands = await _client.UpdateAsync(u => u["sessionUpdate"]!.GetValue<string>() == "available_commands_update");
        Assert.Equal("help", commands["availableCommands"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_new_sessions_mcp_servers_go_to_its_repl()
    {
        await NewSessionAsync(new[] { new { name = "files", command = "npx", args = new[] { "server" }, env = Array.Empty<object>() } });

        Assert.Equal("files", Assert.Single(_launches[0].Mcp).Name);
    }

    [Theory]
    [InlineData("relative/dir")]
    [InlineData("")]
    public async Task A_cwd_that_isnt_absolute_is_bad_params(string cwd)
    {
        var response = await _client.RequestAsync("session/new", new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() });

        Assert.Equal(AcpException.InvalidParams, response["error"]!["code"]!.GetValue<int>());
        Assert.Empty(_launches);
    }

    [Fact]
    public async Task A_repl_that_exits_before_its_ready_fails_the_request_with_its_error()
    {
        _repl = new FakeRepl(start: false);
        _repl.Emit(new { type = "error", text = "fuseraft is not configured." });
        _repl.Exit();

        var response = await _client.RequestAsync("session/new", new JsonObject { ["cwd"] = _cwd, ["mcpServers"] = new JsonArray() });

        Assert.Contains("not configured", response["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_prompt_streams_the_turn_and_ends_when_the_repl_is_idle()
    {
        var id = await NewSessionAsync();
        _repl.OnLine = line => IsUserInput(line)
            ? [new { type = "token", text = "Hi " }, new { type = "token", text = "there" }, new { type = "message_end" }, new { type = "status" }]
            : [];

        var response = await PromptAsync(id, "hello");

        Assert.Equal("end_turn", response["result"]!["stopReason"]!.GetValue<string>());
        Assert.Equal("hello", _repl.Written.Single(IsUserInput)["text"]!.GetValue<string>());
        Assert.Equal("Hi there", string.Concat(_client.Updates
            .Where(u => u["sessionUpdate"]!.GetValue<string>() == "agent_message_chunk")
            .Select(u => u["content"]!["text"]!.GetValue<string>())));
    }

    [Fact]
    public async Task The_repls_own_replay_at_startup_is_not_sent()
    {
        await NewSessionAsync();
        await _client.UpdateAsync(u => u["sessionUpdate"]!.GetValue<string>() == "available_commands_update");

        Assert.DoesNotContain(_client.Updates, u => u["sessionUpdate"]!.GetValue<string>() != "available_commands_update");
    }

    [Fact]
    public async Task Cancel_interrupts_the_turn_and_it_ends_cancelled()
    {
        var id = await NewSessionAsync();
        _repl.OnLine = line => line["type"]?.GetValue<string>() == "interrupt"
            ? [new { type = "cancelled" }, new { type = "status" }]
            : [new { type = "token", text = "working" }];

        var prompt = PromptAsync(id, "long task");
        await _client.UpdateAsync(u => u["sessionUpdate"]!.GetValue<string>() == "agent_message_chunk");
        _client.Notify("session/cancel", new JsonObject { ["sessionId"] = id });

        Assert.Equal("cancelled", (await prompt)["result"]!["stopReason"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("allow_once", true, null)]
    [InlineData("reject_always", false, "never")]
    public async Task An_approval_is_asked_as_a_permission_and_answered_back(string option, bool approved, string? answer)
    {
        var id = await NewSessionAsync();
        _client.OnPermission = _ => AcpTestClient.Selected(option);
        _repl.OnLine = line => line["type"]?.GetValue<string>() switch
        {
            "user_input" =>
            [
                new { type = "tool_call", id = "c1", name = "shell_run", summary = "git push", args = new { command = "git push" } },
                new { type = "approval_request", kind = "shell_command", command = "git push", callId = "c1", never = "commands using git" },
            ],
            "approval_response" => [new { type = "tool_result", id = "c1", name = "shell_run", ok = approved, output = "" }, new { type = "status" }],
            _ => [],
        };

        await PromptAsync(id, "push it");

        var request = Assert.Single(_client.PermissionRequests);
        Assert.Equal(id, request["sessionId"]!.GetValue<string>());
        Assert.Equal("c1", request["toolCall"]!["toolCallId"]!.GetValue<string>());
        var response = _repl.Written.Single(l => l["type"]!.GetValue<string>() == "approval_response");
        Assert.Equal(approved, response["approved"]!.GetValue<bool>());
        Assert.Equal(answer, response["answer"]?.GetValue<string>());
    }

    [Fact]
    public async Task An_answer_that_comes_after_a_cancel_never_reaches_the_repl()
    {
        var id = await NewSessionAsync();
        _client.OnPermission = _ => null;
        _repl.OnLine = line => line["type"]?.GetValue<string>() switch
        {
            "user_input" => [new { type = "approval_request", kind = "shell_command", command = "rm -rf build" }],
            "interrupt"  => [new { type = "cancelled" }, new { type = "status" }],
            _ => [],
        };

        var prompt = PromptAsync(id, "clean");
        for (var i = 0; i < 500 && _client.PermissionRequests.Count == 0; i++) await Task.Delay(10);
        _client.Notify("session/cancel", new JsonObject { ["sessionId"] = id });
        await prompt;

        var permission = _client.Received.Single(m => m["method"]?.GetValue<string>() == "session/request_permission");
        _client.Answer(permission["id"]!, AcpTestClient.Selected("allow_once"));
        await Task.Delay(200);

        Assert.DoesNotContain(_repl.Written, l => l["type"]!.GetValue<string>() == "approval_response");
    }

    [Fact]
    public async Task A_question_is_skipped_so_the_turn_never_hangs()
    {
        var id = await NewSessionAsync();
        _repl.OnLine = line => line["type"]?.GetValue<string>() switch
        {
            "user_input" => [new { type = "question", question = "Which database?", options = new[] { "SQLite" }, allowOther = true }],
            "question_response" => [new { type = "status" }],
            _ => [],
        };

        await PromptAsync(id, "set up storage");

        var skipped = _repl.Written.Single(l => l["type"]!.GetValue<string>() == "question_response");
        Assert.True(skipped.ContainsKey("answer"));
        Assert.Null(skipped["answer"]);
    }

    [Fact]
    public async Task A_command_that_would_leave_the_chat_is_not_sent()
    {
        var id = await NewSessionAsync();

        var response = await PromptAsync(id, "/clear");

        Assert.Equal("end_turn", response["result"]!["stopReason"]!.GetValue<string>());
        Assert.DoesNotContain(_repl.Written, IsUserInput);
        Assert.Contains(_client.Updates, u => u["content"]?["text"]?.GetValue<string>().Contains("/clear") == true);
    }

    [Fact]
    public async Task A_second_prompt_while_one_runs_is_refused()
    {
        var id = await NewSessionAsync();
        _repl.OnLine = _ => [];

        var first = PromptAsync(id, "one");
        var second = await PromptAsync(id, "two");

        Assert.Contains("already answering", second["error"]!["message"]!.GetValue<string>());
        _repl.Emit(new { type = "status" });
        await first;
    }

    [Fact]
    public async Task A_prompt_to_an_unknown_session_is_not_found()
    {
        var response = await PromptAsync("nope", "hi");
        Assert.Equal(AcpException.NotFound, response["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Loading_an_unknown_session_is_not_found()
    {
        var response = await _client.RequestAsync("session/load", new JsonObject { ["sessionId"] = "gone1234", ["cwd"] = _cwd, ["mcpServers"] = new JsonArray() });

        Assert.Equal(AcpException.NotFound, response["error"]!["code"]!.GetValue<int>());
        Assert.Empty(_launches);
    }

    [Fact]
    public async Task Loading_resumes_the_repl_and_replays_the_whole_chat_before_answering()
    {
        _saved["abc12345"] = new ReplSessionSnapshot
        {
            SessionId = "abc12345",
            ModelId = "test-model",
            Cwd = _cwd,
            History =
            [
                ReplSerializedMessage.From(new ChatMessage(ChatRole.User, "first question")),
                ReplSerializedMessage.From(new ChatMessage(ChatRole.Assistant, "first answer")),
                ReplSerializedMessage.From(new ChatMessage(ChatRole.User, "second question")),
                ReplSerializedMessage.From(new ChatMessage(ChatRole.Assistant, "second answer")),
            ],
        };

        var response = await _client.RequestAsync("session/load", new JsonObject { ["sessionId"] = "abc12345", ["cwd"] = _cwd, ["mcpServers"] = new JsonArray() });

        Assert.NotNull(response["result"]);
        Assert.Equal("abc12345", Assert.Single(_launches).ResumeId);
        var responseAt = _client.Received.FindIndex(m => m["result"] is not null);
        var replayed = _client.Received.Take(responseAt)
            .Where(m => m["method"]?.GetValue<string>() == "session/update")
            .Select(m => m["params"]!["update"]!["content"]?["text"]?.GetValue<string>())
            .OfType<string>().ToList();
        Assert.Equal(["first question", "first answer", "second question", "second answer"], replayed);
    }

    [Theory]
    [InlineData("../etc")]
    [InlineData("a b")]
    public async Task A_session_id_that_isnt_one_is_bad_params(string id)
    {
        var response = await _client.RequestAsync("session/load", new JsonObject { ["sessionId"] = id, ["cwd"] = _cwd, ["mcpServers"] = new JsonArray() });
        Assert.Equal(AcpException.InvalidParams, response["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_repl_that_exits_mid_prompt_fails_it()
    {
        var id = await NewSessionAsync();
        _repl.OnLine = _ => [];

        var prompt = PromptAsync(id, "hi");
        for (var i = 0; i < 500 && !_repl.Written.Any(IsUserInput); i++) await Task.Delay(10);
        _repl.Exit();

        Assert.Contains("exited", (await prompt)["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_unknown_method_is_method_not_found()
    {
        var response = await _client.RequestAsync("session/fork", new JsonObject());
        Assert.Equal(AcpException.MethodNotFound, response["error"]!["code"]!.GetValue<int>());
    }
}
