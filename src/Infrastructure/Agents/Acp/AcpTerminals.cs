using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using fuseraft.Infrastructure.Acp;

namespace fuseraft.Infrastructure.Agents.Acp;

/// <summary>
/// The <c>terminal/*</c> methods for one ACP agent. Each terminal is one command run through the governor's
/// <c>shell_run</c>, so policy, approvals and the change log apply to it; output is the command's result once it ends.
/// </summary>
public sealed class AcpTerminals(AcpGovernor governor, int timeoutSeconds, Action<AcpToolUse> onUse)
{
    private sealed record Terminal(Task<AcpToolUse> Run, CancellationTokenSource Stop, int? OutputByteLimit);

    private readonly ConcurrentDictionary<string, Terminal> _terminals = new();
    private int _next;

    public Task<JsonObject> HandleAsync(string method, JsonObject? request) => method switch
    {
        "terminal/create"        => Task.FromResult(Create(request)),
        "terminal/output"        => OutputAsync(request),
        "terminal/wait_for_exit" => WaitAsync(request),
        "terminal/kill"          => Task.FromResult(Kill(request, release: false)),
        "terminal/release"       => Task.FromResult(Kill(request, release: true)),
        _ => throw new AcpException(AcpException.MethodNotFound, $"Method not found: {method}"),
    };

    private JsonObject Create(JsonObject? request)
    {
        if (!governor.LendsShell) throw new AcpException(AcpException.MethodNotFound, "This agent isn't lent fuseraft's Shell tools.");
        var program = request?["command"]?.GetValue<string>() ?? throw AcpException.BadParams("command is required.");
        var args    = (request?["args"] as JsonArray ?? []).Select(a => a?.GetValue<string>() ?? "").ToList();
        var command = args.Count == 0 ? program : string.Join(' ', new[] { program }.Concat(args).Select(Quote));
        var cwd     = request?["cwd"]?.GetValue<string>();
        var limit   = request?["outputByteLimit"] is JsonValue v && v.TryGetValue(out int l) ? l : (int?)null;

        var stop = new CancellationTokenSource();
        var run  = Task.Run(async () =>
        {
            var use = await governor.RunCommandAsync(command, cwd, timeoutSeconds, stop.Token);
            onUse(use);
            return use;
        });
        var id = $"term_{Interlocked.Increment(ref _next)}";
        _terminals[id] = new Terminal(run, stop, limit);
        return new JsonObject { ["terminalId"] = id };
    }

    private async Task<JsonObject> OutputAsync(JsonObject? request)
    {
        var terminal = Find(request);
        if (!terminal.Run.IsCompleted) return new JsonObject { ["output"] = "", ["truncated"] = false };
        var use = await terminal.Run;
        var (text, truncated) = Limit(Output(use.Result), terminal.OutputByteLimit);
        return new JsonObject { ["output"] = text, ["truncated"] = truncated, ["exitStatus"] = ExitStatus(use.Result) };
    }

    private async Task<JsonObject> WaitAsync(JsonObject? request) =>
        ExitStatus((await Find(request).Run).Result);

    private JsonObject Kill(JsonObject? request, bool release)
    {
        var id = request?["terminalId"]?.GetValue<string>() ?? throw AcpException.BadParams("terminalId is required.");
        if (release ? _terminals.TryRemove(id, out var terminal) : _terminals.TryGetValue(id, out terminal))
            terminal.Stop.Cancel();
        return new JsonObject();
    }

    /// <summary>Stops every terminal still running, at the end of a turn that was cancelled.</summary>
    public void StopAll()
    {
        foreach (var terminal in _terminals.Values) terminal.Stop.Cancel();
        _terminals.Clear();
    }

    private Terminal Find(JsonObject? request)
    {
        var id = request?["terminalId"]?.GetValue<string>() ?? throw AcpException.BadParams("terminalId is required.");
        return _terminals.TryGetValue(id, out var terminal) ? terminal : throw new AcpException(AcpException.NotFound, $"No terminal {id}.");
    }

    private static readonly Regex ExitPrefix = new(@"^\[EXIT (-?\d+)\]\n?", RegexOptions.Compiled);

    internal static JsonObject ExitStatus(string result)
    {
        var match = ExitPrefix.Match(result);
        int code = match.Success ? int.Parse(match.Groups[1].Value)
                 : AcpGovernor.Failed(result) ? 1
                 : 0;
        return new JsonObject { ["exitCode"] = code, ["signal"] = null };
    }

    internal static string Output(string result) => ExitPrefix.Replace(result, "");

    private static (string Text, bool Truncated) Limit(string text, int? limit)
    {
        if (limit is not > 0 || System.Text.Encoding.UTF8.GetByteCount(text) <= limit) return (text, false);
        var start = text.Length;
        while (start > 0 && System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(start - 1)) <= limit) start--;
        return (text[start..], true);
    }

    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.All(c => char.IsLetterOrDigit(c) || "-_./=:,@%+".Contains(c))) return arg;
        return OperatingSystem.IsWindows()
            ? "\"" + arg.Replace("\"", "\\\"") + "\""
            : "'" + arg.Replace("'", "'\\''") + "'";
    }
}
