using fuseraft.Infrastructure.Acp;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using fuseraft.Cli.Acp;

namespace FuseraftCli.Tests;

public sealed class AcpTranslatorTests
{
    private static readonly string Cwd = Path.Combine(Path.GetTempPath(), "acp-project");

    private static JsonObject Evt(object payload) => (JsonObject)JsonSerializer.SerializeToNode(payload)!;

    private static List<JsonObject> Translate(AcpTranslator t, object payload) => [.. t.Translate(Evt(payload))];

    private static string Text(JsonObject update) => update["content"]!["text"]!.GetValue<string>();

    [Fact]
    public void Reply_tokens_and_thinking_stream_as_chunks()
    {
        var t = new AcpTranslator(Cwd);

        var token = Assert.Single(Translate(t, new { type = "token", text = "Hel" }));
        var thought = Assert.Single(Translate(t, new { type = "thinking", text = "hmm" }));

        Assert.Equal("agent_message_chunk", token["sessionUpdate"]!.GetValue<string>());
        Assert.Equal("Hel", Text(token));
        Assert.Equal("agent_thought_chunk", thought["sessionUpdate"]!.GetValue<string>());
    }

    [Fact]
    public void Warnings_are_quoted_in_the_reply()
    {
        var update = Assert.Single(Translate(new AcpTranslator(Cwd), new { type = "warning", text = "Context is 90% full." }));
        Assert.Contains("> ⚠ Context is 90% full.", Text(update));
    }

    [Fact]
    public void Events_without_an_acp_counterpart_send_nothing()
    {
        var t = new AcpTranslator(Cwd);
        Assert.Empty(Translate(t, new { type = "message_end", turnIndex = 1 }));
        Assert.Empty(Translate(t, new { type = "tools", active = 3 }));
    }

    [Fact]
    public void A_tool_call_has_its_kind_title_input_and_location()
    {
        var update = Assert.Single(Translate(new AcpTranslator(Cwd),
            new { type = "tool_call", id = "c1", name = "read_file", summary = "src/a.cs", args = new { path = "src/a.cs" } }));

        Assert.Equal("tool_call", update["sessionUpdate"]!.GetValue<string>());
        Assert.Equal("c1", update["toolCallId"]!.GetValue<string>());
        Assert.Equal("read", update["kind"]!.GetValue<string>());
        Assert.Equal("in_progress", update["status"]!.GetValue<string>());
        Assert.Equal("read_file src/a.cs", update["title"]!.GetValue<string>());
        Assert.Equal("src/a.cs", update["rawInput"]!["path"]!.GetValue<string>());
        Assert.Equal(Path.Combine(Cwd, "src", "a.cs"), update["locations"]![0]!["path"]!.GetValue<string>());
    }

    [Fact]
    public void A_subagents_call_is_shown_done_under_its_name()
    {
        var update = Assert.Single(Translate(new AcpTranslator(Cwd),
            new { type = "tool_call", id = "s1", name = "search_content", summary = "TODO", agent = "explorer" }));

        Assert.Equal("completed", update["status"]!.GetValue<string>());
        Assert.StartsWith("explorer → search_content", update["title"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true, "completed")]
    [InlineData(false, "failed")]
    public void A_tool_result_completes_or_fails_the_call(bool ok, string status)
    {
        var update = Assert.Single(Translate(new AcpTranslator(Cwd), new { type = "tool_result", id = "c1", name = "shell_run", ok, output = "exit 0" }));

        Assert.Equal("tool_call_update", update["sessionUpdate"]!.GetValue<string>());
        Assert.Equal(status, update["status"]!.GetValue<string>());
        Assert.Equal("exit 0", update["content"]![0]!["content"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void A_todo_list_becomes_the_plan()
    {
        var t = new AcpTranslator(Cwd);
        var items = """[{"content":"Read","status":"completed"},{"content":"Fix","status":"in_progress"},{"content":"Test","status":"pending"}]""";
        Translate(t, new { type = "tool_call", id = "t1", name = "todo_write", args = new { itemsJson = items } });

        var updates = Translate(t, new { type = "tool_result", id = "t1", name = "todo_write", ok = true, output = "ok" });

        var plan = updates.Single(u => u["sessionUpdate"]!.GetValue<string>() == "plan");
        var entries = plan["entries"]!.AsArray();
        Assert.Equal(["completed", "in_progress", "pending"], entries.Select(e => e!["status"]!.GetValue<string>()));
        Assert.Equal("Fix", entries[1]!["content"]!.GetValue<string>());
        Assert.All(entries, e => Assert.Equal("medium", e!["priority"]!.GetValue<string>()));
    }

    [Fact]
    public void A_plan_steps_progress()
    {
        var t = new AcpTranslator(Cwd);
        Translate(t, new { type = "plan", steps = new[] { new { step = 1, description = "one" }, new { step = 2, description = "two" } } });

        var plan = Assert.Single(Translate(t, new { type = "step_status", step = 1, total = 2, status = "complete" }));

        var entries = plan["entries"]!.AsArray();
        Assert.Equal("completed", entries[0]!["status"]!.GetValue<string>());
        Assert.Equal("in_progress", entries[1]!["status"]!.GetValue<string>());
    }

    [Fact]
    public void A_changed_file_with_its_texts_is_a_diff()
    {
        var update = Assert.Single(Translate(new AcpTranslator(Cwd),
            new { type = "file_changed", id = "c1", path = "a.txt", sigil = "M", oldText = "old", newText = "new" }));

        var diff = update["content"]![0]!;
        Assert.Equal("diff", diff["type"]!.GetValue<string>());
        Assert.Equal(Path.Combine(Cwd, "a.txt"), diff["path"]!.GetValue<string>());
        Assert.Equal("old", diff["oldText"]!.GetValue<string>());
        Assert.Equal("new", diff["newText"]!.GetValue<string>());
    }

    [Fact]
    public void A_new_file_has_no_old_text()
    {
        var update = Assert.Single(Translate(new AcpTranslator(Cwd),
            new { type = "file_changed", id = "c1", path = "a.txt", sigil = "A", oldText = "", newText = "new" }));
        Assert.Null(update["content"]![0]!["oldText"]);
    }

    [Fact]
    public void A_changed_file_without_texts_sends_nothing()
    {
        Assert.Empty(Translate(new AcpTranslator(Cwd), new { type = "file_changed", id = "c1", path = "a.txt", sigil = "M", added = 1, removed = 0 }));
    }

    [Fact]
    public void A_file_write_approval_carries_its_diff_to_the_prompt_and_the_result()
    {
        var t = new AcpTranslator(Cwd);
        Translate(t, new { type = "tool_call", id = "c1", name = "write_file", args = new { path = "a.txt", content = "new" } });

        var request = t.PermissionRequest("s1", Evt(new
        {
            type = "approval_request", kind = "file_write", action = "write_file", path = "a.txt",
            oldContent = "old", newContent = "new", callId = "c1",
        }));
        var result = Assert.Single(Translate(t, new { type = "tool_result", id = "c1", name = "write_file", ok = true, output = "Wrote a.txt" }));
        var written = Translate(t, new { type = "file_changed", id = "c1", path = "a.txt", sigil = "M", oldText = "old", newText = "new" });

        Assert.Equal("c1", request["toolCall"]!["toolCallId"]!.GetValue<string>());
        Assert.Null(request["toolCall"]!["title"]);
        Assert.Equal("diff", request["toolCall"]!["content"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("diff", Assert.Single(result["content"]!.AsArray())!["type"]!.GetValue<string>());
        Assert.Empty(written);
    }

    [Theory]
    [InlineData("src/a.cs", "src/a.cs")]
    [InlineData("<cwd>/src/a.cs", "src/a.cs")]
    [InlineData("<cwd>", ".")]
    public void A_title_shows_project_paths_from_the_project(string summary, string shown)
    {
        var update = Assert.Single(Translate(new AcpTranslator(Cwd),
            new { type = "tool_call", id = "c1", name = "list_files", summary = summary.Replace("<cwd>", Cwd) }));

        Assert.Equal($"list_files {shown}", update["title"]!.GetValue<string>());
    }

    [Fact]
    public void A_title_keeps_a_path_outside_the_project_whole()
    {
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere", "b.cs");

        var update = Assert.Single(Translate(new AcpTranslator(Cwd),
            new { type = "tool_call", id = "c1", name = "read_file", summary = outside }));

        Assert.Equal($"read_file {outside}", update["title"]!.GetValue<string>());
    }

    [Fact]
    public void An_approval_offers_always_and_never_only_when_the_repl_does()
    {
        var t = new AcpTranslator(Cwd);

        var plain = t.PermissionRequest("s1", Evt(new { type = "approval_request", kind = "shell_command", command = "npm test" }));
        var offered = t.PermissionRequest("s1", Evt(new
        {
            type = "approval_request", kind = "shell_command", command = "git push",
            always = "commands using git", never = "commands using git", reason = "pushes to a remote",
        }));

        Assert.Equal(["allow_once", "reject_once"], plain["options"]!.AsArray().Select(o => o!["kind"]!.GetValue<string>()));
        Assert.Equal(["allow_once", "allow_always", "reject_once", "reject_always"],
            offered["options"]!.AsArray().Select(o => o!["kind"]!.GetValue<string>()));
        Assert.Contains("pushes to a remote", offered["toolCall"]!["content"]![0]!["content"]!["text"]!.GetValue<string>());
        Assert.StartsWith("approval-", plain["toolCall"]!["toolCallId"]!.GetValue<string>());
        Assert.Equal("execute", plain["toolCall"]!["kind"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("allow_once", true, null)]
    [InlineData("allow_always", true, "always")]
    [InlineData("reject_once", false, null)]
    [InlineData("reject_always", false, "never")]
    [InlineData("something_else", false, null)]
    public void A_selected_option_is_the_matching_approval_response(string optionId, bool approved, string? answer)
    {
        var line = JsonNode.Parse(AcpTranslator.ApprovalResponse(AcpTestClient.Selected(optionId)))!;

        Assert.Equal("approval_response", line["type"]!.GetValue<string>());
        Assert.Equal(approved, line["approved"]!.GetValue<bool>());
        Assert.Equal(answer, line["answer"]?.GetValue<string>());
    }

    [Fact]
    public void A_cancelled_permission_is_a_denial()
    {
        var line = JsonNode.Parse(AcpTranslator.ApprovalResponse(new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } }))!;
        Assert.False(line["approved"]!.GetValue<bool>());
    }

    [Fact]
    public void A_linked_file_in_the_project_is_an_at_mention()
    {
        var t = new AcpTranslator(Cwd);
        var line = JsonNode.Parse(t.UserInput(new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = "Explain" },
            new JsonObject { ["type"] = "resource_link", ["name"] = "a.cs", ["uri"] = new Uri(Path.Combine(Cwd, "src", "a.cs")).AbsoluteUri },
            new JsonObject { ["type"] = "text", ["text"] = "please" })))!;

        Assert.Equal("user_input", line["type"]!.GetValue<string>());
        Assert.Equal("Explain @src/a.cs please", line["text"]!.GetValue<string>());
    }

    [Fact]
    public void A_linked_file_outside_the_project_is_its_path()
    {
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere", "b.cs");
        var line = JsonNode.Parse(new AcpTranslator(Cwd).UserInput(new JsonArray(
            new JsonObject { ["type"] = "resource_link", ["name"] = "b.cs", ["uri"] = new Uri(outside).AbsoluteUri })))!;

        Assert.Equal(outside, line["text"]!.GetValue<string>());
    }

    [Fact]
    public void Embedded_text_is_quoted_and_images_ride_as_data_urls()
    {
        var line = JsonNode.Parse(new AcpTranslator(Cwd).UserInput(new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = "Look" },
            new JsonObject
            {
                ["type"] = "resource",
                ["resource"] = new JsonObject { ["uri"] = new Uri(Path.Combine(Cwd, "n.md")).AbsoluteUri, ["text"] = "# Notes" },
            },
            new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "iVBORw0KGgo=" })))!;

        var text = line["text"]!.GetValue<string>();
        Assert.Contains("n.md:\n```\n# Notes\n```", text);
        Assert.Equal("data:image/png;base64,iVBORw0KGgo=", line["images"]![0]!["data"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/clear", "/clear")]
    [InlineData("  /switch abc", "/switch")]
    [InlineData("/fork switch", "/fork switch")]
    [InlineData("/exit", "/exit")]
    [InlineData("/fork", null)]
    [InlineData("/clearly", null)]
    [InlineData("clear the cache", null)]
    public void Commands_that_leave_the_chat_are_blocked(string text, string? blocked) =>
        Assert.Equal(blocked, AcpTranslator.BlockedCommand(text));

    [Fact]
    public void Available_commands_are_one_per_name_without_blocked_or_shell_ones()
    {
        var update = AcpTranslator.AvailableCommands(JsonSerializer.SerializeToNode(new[]
        {
            new { usage = "/model", description = "Show the model" },
            new { usage = "/model <id> [effort]", description = "Switch model" },
            new { usage = "/clear", description = "New chat" },
            new { usage = "!<command>", description = "Run a shell command" },
            new { usage = "/compact <focus>", description = "Compact" },
        })!.AsArray());

        var commands = update["availableCommands"]!.AsArray();
        Assert.Equal(["model", "compact"], commands.Select(c => c!["name"]!.GetValue<string>()));
        Assert.Null(commands[0]!["input"]);
        Assert.Equal("<focus>", commands[1]!["input"]!["hint"]!.GetValue<string>());
    }

    [Fact]
    public void Mcp_servers_map_to_the_repls_own_config()
    {
        var servers = AcpTranslator.McpServers(JsonSerializer.SerializeToNode(new object[]
        {
            new { name = "files", command = "npx", args = new[] { "-y", "server" }, env = new[] { new { name = "TOKEN", value = "t" } } },
            new { type = "http", name = "docs", url = "https://example.test/mcp", headers = new[] { new { name = "Authorization", value = "Bearer x" } } },
            new { type = "sse", name = "old", url = "https://example.test/sse", headers = Array.Empty<object>() },
        })!.AsArray());

        Assert.Equal("stdio", servers[0].Transport);
        Assert.Equal(["-y", "server"], servers[0].Args);
        Assert.Equal("t", servers[0].Env["TOKEN"]);
        Assert.Equal("http", servers[1].Transport);
        Assert.Equal("streamable-http", servers[1].TransportMode);
        Assert.Equal("Bearer x", servers[1].Headers["Authorization"]);
        Assert.Equal("sse", servers[2].TransportMode);
    }

    [Fact]
    public void An_mcp_server_without_a_name_is_bad_params()
    {
        var ex = Assert.Throws<AcpException>(() => AcpTranslator.McpServers(
            JsonSerializer.SerializeToNode(new[] { new { command = "npx" } })!.AsArray()));
        Assert.Equal(AcpException.InvalidParams, ex.Code);
    }

    [Fact]
    public void A_saved_chat_replays_each_message_its_tool_calls_then_the_reply()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.System, "system"),
            new(ChatRole.User, "Fix the bug"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "a.cs" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "code")]),
            new(ChatRole.Assistant, "Fixed it."),
        ];

        var updates = new AcpTranslator(Cwd).Replay(history).ToList();

        Assert.Equal(["user_message_chunk", "tool_call", "agent_message_chunk"], updates.Select(u => u["sessionUpdate"]!.GetValue<string>()));
        Assert.Equal("Fix the bug", Text(updates[0]));
        Assert.Equal("completed", updates[1]["status"]!.GetValue<string>());
        Assert.Equal("Fixed it.", Text(updates[2]));
    }

    [Theory]
    [InlineData("write_file", "edit")]
    [InlineData("patch_file", "edit")]
    [InlineData("delete_file", "delete")]
    [InlineData("move_file", "move")]
    [InlineData("shell_run", "execute")]
    [InlineData("search_content", "search")]
    [InlineData("http_get", "fetch")]
    [InlineData("git_status", "read")]
    [InlineData("todo_write", "think")]
    [InlineData("git_commit", "other")]
    public void Tool_kinds(string name, string kind) => Assert.Equal(kind, AcpTranslator.ToolKind(name));
}
