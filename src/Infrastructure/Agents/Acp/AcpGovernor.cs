using System.Text.Json.Nodes;
using fuseraft.Core.Events;
using fuseraft.Infrastructure.Acp;
using fuseraft.Infrastructure.Context;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration.Tracking;
using AgentGovernance;
using AgentGovernance.Audit;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Agents.Acp;

/// <summary>A tool call fuseraft ran for an ACP agent, kept so the turn's history shows it like the agent's own call.</summary>
public sealed record AcpToolUse(string CallId, string Name, Dictionary<string, object?> Arguments, string Result);

/// <summary>
/// Answers what an ACP agent asks of its client with fuseraft's own policy: permission requests go through the same
/// sandbox, deny lists, dangerous-command checks and approval prompts as fuseraft's tools, and file writes and commands
/// it is lent run through the FileSystem and Shell plugins themselves, recorded by the change tracker.
/// </summary>
public sealed class AcpGovernor(
    string agentName,
    PluginRegistry plugins,
    bool lendFiles,
    bool lendShell,
    ChangeTracker? changeTracker = null,
    EventEmitter? eventEmitter = null,
    GovernanceKernel? governance = null,
    Func<string>? agentDid = null,
    Func<string?>? sessionId = null)
{
    private readonly FileSystemPlugin? _files = plugins.TryGet("FileSystem", out var f) ? f as FileSystemPlugin : null;
    private readonly ShellPlugin? _shell = plugins.TryGet("Shell", out var s) ? s as ShellPlugin : null;

    public bool LendsFiles => lendFiles && _files is not null;
    public bool LendsShell => lendShell && _shell is not null;
    public string AgentName => agentName;

    /// <summary>The client capabilities to advertise on <c>initialize</c>.</summary>
    public JsonObject ClientCapabilities() => new()
    {
        ["fs"] = new JsonObject { ["readTextFile"] = LendsFiles, ["writeTextFile"] = LendsFiles },
        ["terminal"] = LendsShell,
    };

    /// <summary>Answers <c>session/request_permission</c>: a denial by policy, then the approval prompt when there is one, else allowed.</summary>
    public async Task<JsonObject> DecidePermissionAsync(JsonObject? request)
    {
        var toolCall = request?["toolCall"] as JsonObject;
        var options  = request?["options"] as JsonArray ?? [];
        var kind     = toolCall?["kind"]?.GetValue<string>() ?? "other";
        var title    = toolCall?["title"]?.GetValue<string>() ?? kind;
        var command  = CommandOf(toolCall);
        var paths    = PathsOf(toolCall).ToList();

        var denial = command is not null ? _shell?.PolicyDenial(command) : null;
        foreach (var path in paths)
            denial ??= _files?.PathDenial(path);

        bool allowed;
        string reason;
        if (denial is not null)
        {
            allowed = false;
            reason  = denial;
        }
        else if (kind is "read" or "search" or "think")
        {
            allowed = true;
            reason  = "read-only";
        }
        else if (command is not null && _shell?.CommandApprover is { } approveCommand)
        {
            allowed = await approveCommand(command);
            reason  = allowed ? "approved" : "refused";
        }
        else if (DiffOf(toolCall) is { } diff && _files?.WriteApprover is { } approveWrite)
        {
            allowed = await approveWrite("write_file", diff.Path, diff.OldText, diff.NewText);
            reason  = allowed ? "approved" : "refused";
        }
        else if (_files?.ApproveAction is { } approveAction)
        {
            allowed = await approveAction(kind, paths.Count > 0 ? string.Join(", ", paths) : command ?? title);
            reason  = allowed ? "approved" : "refused";
        }
        else
        {
            allowed = true;
            reason  = "no approval required";
        }

        Record(kind, title, command ?? paths.FirstOrDefault(), allowed, reason);
        var optionId = Pick(options, allowed ? ["allow_once", "allow_always"] : ["reject_once", "reject_always"]);
        return optionId is null
            ? new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } }
            : new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId } };
    }

    /// <summary>Answers <c>fs/read_text_file</c> under the FileSystem plugin's sandbox and deny patterns.</summary>
    public async Task<JsonObject> ReadAsync(JsonObject? request)
    {
        if (!LendsFiles) throw new AcpException(AcpException.MethodNotFound, "This agent isn't lent fuseraft's FileSystem tools.");
        var path = request?["path"]?.GetValue<string>() ?? throw AcpException.BadParams("path is required.");
        var (text, denial) = await _files!.ReadTextForClientAsync(path, IntOf(request, "line"), IntOf(request, "limit"));
        if (denial is not null)
        {
            Record("read", "read_text_file", path, allowed: false, denial);
            throw new AcpException(AcpException.InternalError, denial);
        }
        return new JsonObject { ["content"] = text };
    }

    /// <summary>Answers <c>fs/write_text_file</c> through <c>write_file</c>: approvals, sandbox and the change log all apply.</summary>
    public async Task<(JsonObject Reply, AcpToolUse Use)> WriteAsync(JsonObject? request, CancellationToken ct)
    {
        if (!LendsFiles) throw new AcpException(AcpException.MethodNotFound, "This agent isn't lent fuseraft's FileSystem tools.");
        var path    = request?["path"]?.GetValue<string>() ?? throw AcpException.BadParams("path is required.");
        var content = request?["content"]?.GetValue<string>() ?? throw AcpException.BadParams("content is required.");
        var args    = new Dictionary<string, object?> { ["path"] = path };
        var result  = await TrackAsync("write_file", args, () => _files!.WriteFileAsync(path, content, raw: true), ct);
        var use     = new AcpToolUse(NewCallId(), "write_file", args, result);
        if (Failed(result)) throw new AcpToolException(result, use);
        return (new JsonObject(), use);
    }

    /// <summary>Runs <paramref name="command"/> through <c>shell_run</c>: policy, approvals, the container sandbox and the change log all apply.</summary>
    public async Task<AcpToolUse> RunCommandAsync(string command, string? cwd, int timeoutSeconds, CancellationToken ct)
    {
        var args   = new Dictionary<string, object?> { ["command"] = command };
        var result = await TrackAsync("shell_run", args,
            () => _shell!.RunAsync(command, cwd, timeoutSeconds, cancellationToken: ct), ct);
        return new AcpToolUse(NewCallId(), "shell_run", args, result);
    }

    /// <summary>
    /// Records a tool call the agent made with its own tools, for the event log; it is not evidence gates accept. A call that
    /// ran without asking but that fuseraft's policy refuses (a protected file, a denied command) is reported as a policy
    /// violation, since it can no longer be stopped. Returns that violation, or null.
    /// </summary>
    public string? NoteAgentToolCall(JsonObject call)
    {
        var kind    = call["kind"]?.GetValue<string>() ?? "other";
        var title   = call["title"]?.GetValue<string>() ?? "";
        var command = CommandOf(call);
        var paths   = PathsOf(call);
        var target  = command ?? paths.FirstOrDefault();
        var failed  = call["status"]?.GetValue<string>() == "failed";
        _ = eventEmitter?.EmitAsync(EventTypes.ToolCall, agent: agentName,
            payload: new { tool = $"acp:{kind}", arg = target ?? title, ok = !failed, external = true });
        if (failed) return null;

        var violation = (command is not null ? _shell?.PolicyDenial(command) : null)
            ?? paths.Select(p => _files?.PathDenial(p)).FirstOrDefault(d => d is not null);
        if (violation is null) return null;

        _ = eventEmitter?.EmitAsync(EventTypes.PolicyViolation, agent: agentName,
            payload: new { tool = $"acp:{kind}", arg = target ?? title, reason = violation, external = true });
        governance?.AuditEmitter.Emit(GovernanceEventType.PolicyViolation,
            agentId:   agentDid?.Invoke() ?? $"did:fuseraft:{agentName.ToLowerInvariant()}",
            sessionId: sessionId?.Invoke() ?? "acp",
            data:      new Dictionary<string, object>
            {
                ["agent_name"] = agentName,
                ["tool"]       = $"acp:{kind}",
                ["title"]      = title,
                ["target"]     = target ?? string.Empty,
                ["reason"]     = violation,
                ["note"]       = "the agent ran this without asking for permission",
            });
        return violation;
    }

    /// <summary>Records a tool call fuseraft's hook refused before the agent could run it.</summary>
    public void RecordRefusal(string tool, string? target, string reason) =>
        Record($"hook:{tool}", tool, target, allowed: false, reason);

    /// <summary>Whether file changes are recorded, so the workspace is worth snapshotting around a turn.</summary>
    public bool TracksChanges => changeTracker is not null;

    /// <summary>Records the files the agent changed on disk during its turn, except those fuseraft already recorded writing for it.</summary>
    public void RecordFileChanges(IReadOnlyList<FileChange> changes, IEnumerable<string> alreadyRecorded)
    {
        var recorded = new HashSet<string>(alreadyRecorded.Select(Path.GetFullPath), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var fresh = changes.Where(c => c.Deleted || !recorded.Contains(c.Path)).ToList();
        if (fresh.Count == 0) return;
        changeTracker?.RecordFileChanges(agentName, fresh);
        _ = eventEmitter?.EmitAsync(EventTypes.ToolCall, agent: agentName, payload: new
        {
            tool     = "acp:disk",
            written  = fresh.Where(c => !c.Deleted).Select(c => c.Path).ToArray(),
            deleted  = fresh.Where(c => c.Deleted).Select(c => c.Path).ToArray(),
            ok       = true,
            external = true,
        });
    }

    internal static bool Failed(string result) =>
        result.StartsWith("[ERROR]", StringComparison.Ordinal) || result.StartsWith("[DENIED]", StringComparison.Ordinal)
        || result.StartsWith("[NOT FOUND]", StringComparison.Ordinal) || result.StartsWith("[TIMEOUT]", StringComparison.Ordinal);

    private async Task<string> TrackAsync(string name, Dictionary<string, object?> args, Func<Task<string>> run, CancellationToken ct)
    {
        if (changeTracker is null) return await run();
        var result = await changeTracker.TrackAsync(name, args, async _ => (object?)await run(), agentName, ct);
        return result?.ToString() ?? string.Empty;
    }

    private void Record(string kind, string title, string? target, bool allowed, string reason)
    {
        _ = eventEmitter?.EmitAsync(allowed ? EventTypes.ToolCall : EventTypes.ToolBlocked, agent: agentName,
            payload: new { tool = $"acp:{kind}", arg = target ?? title, ok = allowed, reason, external = true });
        if (!allowed)
            governance?.AuditEmitter.Emit(GovernanceEventType.ToolCallBlocked,
                agentId:   agentDid?.Invoke() ?? $"did:fuseraft:{agentName.ToLowerInvariant()}",
                sessionId: sessionId?.Invoke() ?? "acp",
                data:      new Dictionary<string, object>
                {
                    ["agent_name"] = agentName,
                    ["tool"]       = $"acp:{kind}",
                    ["title"]      = title,
                    ["target"]     = target ?? string.Empty,
                    ["reason"]     = reason,
                });
    }

    private static string? Pick(JsonArray options, string[] kinds)
    {
        foreach (var kind in kinds)
            foreach (var option in options.OfType<JsonObject>())
                if (option["kind"]?.GetValue<string>() == kind)
                    return option["optionId"]?.GetValue<string>();
        return null;
    }

    internal static string? CommandOf(JsonObject? toolCall)
    {
        if (toolCall?["rawInput"] is not JsonObject input) return null;
        return input["command"] switch
        {
            JsonValue v when v.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) => text,
            JsonArray parts => string.Join(' ', parts.Select(p => p?.ToString())),
            _ => null,
        };
    }

    internal static IEnumerable<string> PathsOf(JsonObject? toolCall)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var location in toolCall?["locations"] as JsonArray ?? [])
            if (location?["path"]?.GetValue<string>() is { Length: > 0 } p && seen.Add(p)) yield return p;
        if (toolCall?["rawInput"] is JsonObject input)
            foreach (var key in new[] { "file_path", "path", "notebook_path", "source", "destination" })
                if (input[key] is JsonValue v && v.TryGetValue(out string? p) && !string.IsNullOrWhiteSpace(p) && seen.Add(p))
                    yield return p;
    }

    private static (string Path, string OldText, string NewText)? DiffOf(JsonObject? toolCall)
    {
        foreach (var item in toolCall?["content"] as JsonArray ?? [])
            if (item is JsonObject { } c && c["type"]?.GetValue<string>() == "diff" && c["path"]?.GetValue<string>() is { } path)
                return (path, c["oldText"]?.GetValue<string>() ?? string.Empty, c["newText"]?.GetValue<string>() ?? string.Empty);
        return null;
    }

    private static int? IntOf(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue(out int i) ? i : null;

    private static string NewCallId() => "acp_" + Guid.NewGuid().ToString("N")[..12];
}

/// <summary>A fuseraft tool refused or failed what an ACP agent asked; the agent is sent the tool's message.</summary>
public sealed class AcpToolException(string message, AcpToolUse use) : Exception(message)
{
    public AcpToolUse Use { get; } = use;
}
