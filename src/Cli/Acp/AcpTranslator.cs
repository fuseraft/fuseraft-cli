using fuseraft.Infrastructure.Acp;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Models.Config;
using Microsoft.Extensions.AI;

namespace fuseraft.Cli.Acp;

/// <summary>
/// Maps between ACP and the REPL's JSON bridge (<c>docs/protocol.md</c>): bridge events to <c>session/update</c>
/// payloads, a prompt's content blocks to a <c>user_input</c> line, an <c>approval_request</c> to a
/// <c>session/request_permission</c> and its outcome back. No I/O, so every mapping is testable on its own.
/// </summary>
internal sealed class AcpTranslator(string cwd)
{
    /// <summary>Commands that would move the REPL to another chat under the editor's thread, or end it.</summary>
    internal static readonly string[] BlockedCommands = ["/clear", "/switch", "/fork switch", "/exit", "/quit"];

    private readonly Dictionary<string, (string Name, JsonNode? Args)> _calls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _approvalDiffs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode> _lastDiff = new(StringComparer.Ordinal);
    private List<(string Content, string Status)> _planSteps = [];
    private bool _inShell;

    public string Cwd { get; set; } = cwd;

    /// <summary>The <c>session/update</c> payloads one bridge event becomes; none for events with no ACP counterpart.</summary>
    public IEnumerable<JsonObject> Translate(JsonObject evt)
    {
        switch (Str(evt, "type"))
        {
            case "token":
                if (Str(evt, "text") is { Length: > 0 } token) yield return Chunk("agent_message_chunk", token);
                break;

            case "thinking":
                if (Str(evt, "text") is { Length: > 0 } thought) yield return Chunk("agent_thought_chunk", thought);
                break;

            case "text":
            case "info":
                if (Str(evt, "text") is { Length: > 0 } text) yield return Chunk("agent_message_chunk", Paragraph(text));
                break;

            case "warning":
                if (Str(evt, "text") is { Length: > 0 } warning) yield return Chunk("agent_message_chunk", Paragraph($"> ⚠ {warning}"));
                break;

            case "error":
                if (Str(evt, "text") is { Length: > 0 } error) yield return Chunk("agent_message_chunk", Paragraph($"> ✗ {error}"));
                break;

            case "tool_call":
                yield return ToolCall(evt);
                break;

            case "tool_result":
                foreach (var update in ToolResult(evt)) yield return update;
                break;

            case "file_changed":
                if (FileChanged(evt) is { } changed) yield return changed;
                break;

            case "plan":
                _planSteps = [.. (evt["steps"] as JsonArray ?? [])
                    .Select(s => (Str(s as JsonObject, "description") ?? s?.ToString() ?? string.Empty, "pending"))];
                yield return Plan();
                break;

            case "step_status":
                if (StepStatus(evt)) yield return Plan();
                break;

            case "shell_start":
                _inShell = true;
                yield return Chunk("agent_message_chunk", $"\n\n```\n$ {Str(evt, "command")}\n");
                break;

            case "shell_output":
                if (_inShell) yield return Chunk("agent_message_chunk", (Str(evt, "text") ?? string.Empty) + "\n");
                break;

            case "shell_end":
                if (_inShell) yield return Chunk("agent_message_chunk", "```\n\n");
                _inShell = false;
                break;
        }
    }

    private JsonObject ToolCall(JsonObject evt)
    {
        var id   = Str(evt, "id") ?? Guid.NewGuid().ToString("N");
        var name = Str(evt, "name") ?? "tool";
        var args = evt["args"]?.DeepClone();
        _calls[id] = (name, args);

        // A subagent's calls come with no result: shown as done, under the subagent's name.
        var agent  = Str(evt, "agent");
        var update = new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"]    = id,
            ["title"]         = Title(agent is null ? name : $"{agent} → {name}", ShortPath(Str(evt, "summary"))),
            ["kind"]          = ToolKind(name),
            ["status"]        = agent is null ? "in_progress" : "completed",
        };
        if (args is not null) update["rawInput"] = args;
        if (Locations(args) is { Count: > 0 } locations) update["locations"] = locations;
        return update;
    }

    private IEnumerable<JsonObject> ToolResult(JsonObject evt)
    {
        var id = Str(evt, "id") ?? string.Empty;
        var ok = evt["ok"]?.GetValueKind() == JsonValueKind.True;

        var content = new JsonArray();
        // The approval's diff; file_changed sends the written one only if it differs. A diff says all the
        // "[OK] Patched '/abs/path'…" line would, so the line is shown only without one.
        if (ok && _approvalDiffs.Remove(id, out var diff))
        {
            content.Add(diff);
            _lastDiff[id] = diff.DeepClone();
        }
        else if (Str(evt, "output") is { Length: > 0 } output) content.Add(TextContent(output));

        yield return new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"]    = id,
            ["status"]        = ok ? "completed" : "failed",
            ["content"]       = content,
        };

        if (ok && _calls.TryGetValue(id, out var call) &&
            call.Name.Equals("todo_write", StringComparison.OrdinalIgnoreCase) && TodoSteps(call.Args) is { } steps)
        {
            _planSteps = steps;
            yield return Plan();
        }
    }

    private JsonObject? FileChanged(JsonObject evt)
    {
        if (Str(evt, "id") is not { } id || Str(evt, "path") is not { } path || Str(evt, "newText") is not { } newText)
            return null;
        var diff = Diff(path, Str(evt, "oldText"), newText);
        if (_lastDiff.Remove(id, out var shown) && JsonNode.DeepEquals(shown, diff)) return null;
        return new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"]    = id,
            ["content"]       = new JsonArray(diff),
            ["locations"]     = new JsonArray(new JsonObject { ["path"] = FullPath(path) }),
        };
    }

    private bool StepStatus(JsonObject evt)
    {
        if (evt["step"] is not JsonValue v || !v.TryGetValue(out int step) || step < 1 || step > _planSteps.Count) return false;
        var status = Str(evt, "status") is "complete" or "skipped" ? "completed" : "pending";
        _planSteps[step - 1] = (_planSteps[step - 1].Content, status);
        if (status == "completed" && step < _planSteps.Count && _planSteps[step].Status == "pending")
            _planSteps[step] = (_planSteps[step].Content, "in_progress");
        return true;
    }

    private JsonObject Plan() => new()
    {
        ["sessionUpdate"] = "plan",
        ["entries"] = new JsonArray([.. _planSteps.Select(s => (JsonNode)new JsonObject
        {
            ["content"] = s.Content, ["priority"] = "medium", ["status"] = s.Status,
        })]),
    };

    /// <summary>
    /// The <c>session/request_permission</c> params for an <c>approval_request</c>. "Always" and "never" are offered
    /// only when the REPL offered them; a file write carries its diff, which is also kept for the tool call's result.
    /// </summary>
    public JsonObject PermissionRequest(string sessionId, JsonObject evt)
    {
        var kind   = Str(evt, "kind");
        var callId = Str(evt, "callId");
        var known  = callId is not null && _calls.ContainsKey(callId);
        var id     = known ? callId! : $"approval-{Guid.NewGuid():N}";

        var content = new JsonArray();
        if (Str(evt, "reason") is { Length: > 0 } reason) content.Add(TextContent($"Asked because: {reason}"));

        string title;
        string toolKind;
        switch (kind)
        {
            case "shell_command":
                title    = $"Run `{Str(evt, "command")}`";
                toolKind = "execute";
                content.Add(TextContent($"$ {Str(evt, "command")}"));
                break;
            case "file_write":
                var path = Str(evt, "path") ?? string.Empty;
                title    = $"{Str(evt, "action") ?? "Write"} {path}";
                toolKind = "edit";
                var diff = Diff(path, Str(evt, "oldContent"), Str(evt, "newContent") ?? string.Empty);
                content.Add(diff);
                if (known) _approvalDiffs[id] = (JsonObject)diff.DeepClone();
                break;
            default:
                title    = $"{Str(evt, "plugin")}: {Str(evt, "action")}";
                toolKind = ToolKind(Str(evt, "action") ?? string.Empty);
                if (Str(evt, "detail") is { Length: > 0 } detail) content.Add(TextContent(detail));
                break;
        }

        // A call the editor already shows keeps its own title and kind; the request only adds the content.
        var toolCall = new JsonObject { ["toolCallId"] = id, ["status"] = "pending", ["content"] = content };
        if (!known)
        {
            toolCall["title"] = title;
            toolCall["kind"]  = toolKind;
        }

        var options = new JsonArray { Option("allow_once", "Allow", "allow_once") };
        if (Str(evt, "always") is { Length: > 0 } always) options.Add(Option("allow_always", $"Always allow ({always})", "allow_always"));
        options.Add(Option("reject_once", "Deny", "reject_once"));
        if (Str(evt, "never") is { Length: > 0 } never) options.Add(Option("reject_always", $"Never allow ({never})", "reject_always"));

        return new JsonObject { ["sessionId"] = sessionId, ["toolCall"] = toolCall, ["options"] = options };
    }

    /// <summary>The bridge's <c>approval_response</c> for a permission outcome; anything but a known option is a no.</summary>
    public static string ApprovalResponse(JsonNode? result)
    {
        var outcome  = result?["outcome"] as JsonObject;
        var selected = Str(outcome, "outcome") == "selected" ? Str(outcome, "optionId") : null;
        object line = selected switch
        {
            "allow_once"    => new { type = "approval_response", approved = true },
            "allow_always"  => new { type = "approval_response", approved = true, answer = "always" },
            "reject_always" => new { type = "approval_response", approved = false, answer = "never" },
            _               => new { type = "approval_response", approved = false },
        };
        return JsonSerializer.Serialize(line);
    }

    /// <summary>
    /// A prompt's content blocks as one <c>user_input</c> line. A file the editor links becomes an <c>@path</c> mention,
    /// so the REPL reads it the same way as one typed; embedded text is quoted; images ride along as data URLs.
    /// </summary>
    public string UserInput(JsonArray prompt)
    {
        var text   = new StringBuilder();
        var images = new List<object>();

        foreach (var block in prompt.OfType<JsonObject>())
        {
            switch (Str(block, "type"))
            {
                case "text":
                    text.Append(Str(block, "text"));
                    break;
                case "image" when Str(block, "data") is { } data:
                    images.Add(new { name = $"image-{images.Count + 1}", data = $"data:{Str(block, "mimeType") ?? "image/png"};base64,{data}" });
                    break;
                case "resource_link":
                    Separate(text);
                    text.Append(Mention(Str(block, "uri"), Str(block, "name")));
                    text.Append(' ');
                    break;
                case "resource" when block["resource"] is JsonObject resource:
                    if (Str(resource, "text") is { } body)
                    {
                        var uri = Str(resource, "uri") ?? "resource";
                        Separate(text);
                        text.Append($"\n\n{DisplayPath(uri)}:\n```\n{body}\n```\n");
                    }
                    else if (Str(resource, "blob") is { } blob && Str(resource, "mimeType") is { } mime && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        images.Add(new { name = DisplayPath(Str(resource, "uri") ?? "image"), data = $"data:{mime};base64,{blob}" });
                    break;
            }
        }

        return JsonSerializer.Serialize(new { type = "user_input", text = text.ToString().Trim(), images });
    }

    /// <summary>The blocked command the input starts with, or null.</summary>
    public static string? BlockedCommand(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('/')) return null;
        return BlockedCommands
            .Where(c => trimmed.Equals(c, StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith(c + " ", StringComparison.OrdinalIgnoreCase))
            .MaxBy(c => c.Length);
    }

    /// <summary>The <c>available_commands_update</c> for the <c>ready</c> event's commands: one per name, none that are blocked.</summary>
    public static JsonObject AvailableCommands(JsonArray? commands)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new JsonArray();
        foreach (var command in (commands ?? []).OfType<JsonObject>())
        {
            var usage = Str(command, "usage") ?? string.Empty;
            if (!usage.StartsWith('/')) continue;
            var space = usage.IndexOf(' ');
            var name  = space < 0 ? usage[1..] : usage[1..space];
            if (name.Length == 0 || BlockedCommand("/" + name) is not null || !seen.Add(name)) continue;

            var entry = new JsonObject { ["name"] = name, ["description"] = Str(command, "description") ?? string.Empty };
            if (space > 0) entry["input"] = new JsonObject { ["hint"] = usage[(space + 1)..] };
            list.Add(entry);
        }
        return new JsonObject { ["sessionUpdate"] = "available_commands_update", ["availableCommands"] = list };
    }

    /// <summary>A saved chat as the updates <c>session/load</c> replays: each turn's message, its tool calls, then the reply.</summary>
    public IEnumerable<JsonObject> Replay(IReadOnlyList<ChatMessage> history)
    {
        var transcript = ReplReplay.BuildTranscript(history);
        for (var t = 0; t < transcript.Turns.Count; t++)
        {
            var turn = transcript.Turns[t];
            yield return Chunk("user_message_chunk", turn.User);
            for (var c = 0; c < turn.ToolCalls.Count; c++)
            {
                var call = turn.ToolCalls[c];
                var args = call.Args is null ? null : JsonSerializer.SerializeToNode(call.Args);
                var update = new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"]    = $"replay-{t}-{c}",
                    ["title"]         = Title(call.Name, call.Args is null ? null : fuseraft.Cli.Tui.TuiRenderer.Summarize(call.Args, Cwd)),
                    ["kind"]          = ToolKind(call.Name),
                    ["status"]        = "completed",
                };
                if (args is not null) update["rawInput"] = args;
                if (Locations(args) is { Count: > 0 } locations) update["locations"] = locations;
                yield return update;
            }
            if (turn.Assistant.Length > 0) yield return Chunk("agent_message_chunk", turn.Assistant);
        }
    }

    /// <summary>MCP servers from <c>session/new</c> as the REPL's own config, for <c>FUSERAFT_MCP_SERVERS</c>.</summary>
    public static List<McpServerConfig> McpServers(JsonArray? servers)
    {
        var result = new List<McpServerConfig>();
        foreach (var server in (servers ?? []).OfType<JsonObject>())
        {
            var name = Str(server, "name");
            if (string.IsNullOrWhiteSpace(name)) throw AcpException.BadParams("Every MCP server needs a name.");

            if (Str(server, "type") is "http" or "sse")
            {
                result.Add(new McpServerConfig
                {
                    Name          = name,
                    Transport     = "http",
                    Url           = Str(server, "url") ?? throw AcpException.BadParams($"MCP server {name} has no url."),
                    TransportMode = Str(server, "type") == "sse" ? "sse" : "streamable-http",
                    Headers       = Pairs(server["headers"]).ToDictionary(p => p.Name, p => p.Value),
                });
            }
            else if (Str(server, "command") is { Length: > 0 } command)
            {
                result.Add(new McpServerConfig
                {
                    Name    = name,
                    Command = command,
                    Args    = [.. (server["args"] as JsonArray ?? []).Select(a => a?.ToString() ?? string.Empty)],
                    Env     = Pairs(server["env"]).ToDictionary(p => p.Name, p => (string?)p.Value),
                });
            }
            else throw AcpException.BadParams($"MCP server {name} has neither a command nor an http or sse url.");
        }
        return result;
    }

    internal static string ToolKind(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.StartsWith("todo_")) return "think";
        if (n.StartsWith("shell_") || n.Contains("script")) return "execute";
        if (n.Contains("delete") || n.Contains("remove")) return "delete";
        if (n.Contains("move") || n.Contains("rename")) return "move";
        if (n.Contains("write") || n.Contains("patch") || n.Contains("edit") || n.Contains("copy")) return "edit";
        if (n.Contains("search") || n.Contains("grep") || n.Contains("glob") || n.Contains("find")) return "search";
        if (n.StartsWith("http_") || n.Contains("fetch")) return "fetch";
        if (n.Contains("read") || n.Contains("list") || n.Contains("status") || n.Contains("diff") || n.Contains("log") || n.Contains("show"))
            return "read";
        return "other";
    }

    private static List<(string Content, string Status)>? TodoSteps(JsonNode? args)
    {
        if (Str(args as JsonObject, "itemsJson") is not { } json) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonArray items) return null;
            return [.. items.OfType<JsonObject>().Select(i => (
                Str(i, "content") ?? string.Empty,
                Str(i, "status") is "in_progress" or "completed" ? Str(i, "status")! : "pending"))];
        }
        catch (JsonException) { return null; }
    }

    private JsonArray? Locations(JsonNode? args)
    {
        if (args is not JsonObject obj) return null;
        var list = new JsonArray();
        foreach (var key in new[] { "path", "filePath", "file_path", "source", "destination" })
            if (Str(obj, key) is { Length: > 0 } path)
                list.Add(new JsonObject { ["path"] = FullPath(path) });
        return list;
    }

    private string Mention(string? uri, string? name)
    {
        if (uri is not null && Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
        {
            var relative = Path.GetRelativePath(Cwd, parsed.LocalPath);
            if (!relative.StartsWith("..") && !Path.IsPathRooted(relative) && !relative.Contains(' '))
                return "@" + relative.Replace('\\', '/');
            return parsed.LocalPath;
        }
        return name is null ? uri ?? string.Empty : $"[{name}]({uri})";
    }

    private string DisplayPath(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile
            ? Path.GetRelativePath(Cwd, parsed.LocalPath).Replace('\\', '/')
            : uri;

    private string FullPath(string path) => Path.GetFullPath(path, Cwd);

    private JsonObject Diff(string path, string? oldText, string newText)
    {
        var diff = new JsonObject { ["type"] = "diff", ["path"] = FullPath(path), ["newText"] = newText };
        // An empty old text is a new file, which ACP says with no oldText at all.
        if (!string.IsNullOrEmpty(oldText)) diff["oldText"] = oldText;
        return diff;
    }

    private static void Separate(StringBuilder text)
    {
        if (text.Length > 0 && !char.IsWhiteSpace(text[^1])) text.Append(' ');
    }

    // A title is read at a glance: a path in the project is shown from the project, the project itself as ".".
    private string? ShortPath(string? summary)
    {
        if (summary is null || !Path.IsPathFullyQualified(summary)) return summary;
        var relative = Path.GetRelativePath(Cwd, summary);
        return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? summary
            : relative.Replace('\\', '/');
    }

    private static string Title(string name, string? summary) =>
        string.IsNullOrWhiteSpace(summary) ? name : $"{name} {summary}";

    private static string Paragraph(string text) => $"\n\n{text.Trim()}\n\n";

    private static JsonObject Chunk(string kind, string text) => new()
    {
        ["sessionUpdate"] = kind,
        ["content"]       = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    private static JsonObject TextContent(string text) => new()
    {
        ["type"]    = "content",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    private static JsonObject Option(string id, string name, string kind) =>
        new() { ["optionId"] = id, ["name"] = name, ["kind"] = kind };

    private static IEnumerable<(string Name, string Value)> Pairs(JsonNode? node) =>
        (node as JsonArray ?? []).OfType<JsonObject>()
            .Where(p => Str(p, "name") is { Length: > 0 })
            .Select(p => (Str(p, "name")!, Str(p, "value") ?? string.Empty));

    internal static string? Str(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
