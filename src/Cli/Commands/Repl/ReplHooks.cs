using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using fuseraft.Core.Models.Config;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// Runs the user's hooks (<c>hooks</c> in <c>~/.fuseraft/settings.json</c>): programs started directly, without a shell,
/// in the launch folder, with the event as JSON on stdin. Only exit code 2 from a tool hook changes anything; any other
/// failure is reported to the user and the chat carries on.
/// </summary>
internal sealed class ReplHooks(HooksConfig config, string cwd, string sessionId, Action<string> warn)
{
    /// <summary>The exit code with which a hook blocks a tool call, or adds to its result.</summary>
    public const int BlockExitCode = 2;

    private const int MaxReasonChars = 2000;
    private const int MaxResultChars = 20_000;

    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The hooks to run, or null when none are configured.</summary>
    public static ReplHooks? From(HooksConfig? config, string cwd, string sessionId, Action<string> warn) =>
        config is null || config.IsEmpty ? null : new ReplHooks(config, cwd, sessionId, warn);

    public HooksConfig Config => config;
    private string SessionId => sessionId;
    private string Cwd => cwd;
    private void Warn(string text) => warn(text);

    /// <summary>One line for the startup banner naming how many hooks run on each event.</summary>
    public string Summary()
    {
        var parts = new List<string>();
        void Add(string name, List<HookCommand>? hooks) { if (hooks is { Count: > 0 }) parts.Add($"{hooks.Count} {name}"); }
        Add("preToolUse", config.PreToolUse);
        Add("postToolUse", config.PostToolUse);
        Add("turnEnd", config.TurnEnd);
        Add("approvalRequested", config.ApprovalRequested);
        return $"Hooks from your settings: {string.Join(", ", parts)}.";
    }

    /// <summary>Wraps <paramref name="tool"/> so its tool hooks run around every call; unchanged when none match it.</summary>
    public AIFunction Wrap(AIFunction tool) =>
        Matching(config.PreToolUse, tool.Name).Any() || Matching(config.PostToolUse, tool.Name).Any() ? new HookedTool(tool, this) : tool;

    public List<AIFunction> Wrap(IEnumerable<AIFunction> tools) => [.. tools.Select(Wrap)];

    /// <summary>Runs the turnEnd hooks in the background with Codex's notify payload, also given as the last argument.</summary>
    public void TurnEnded(int turn, string input, string response) =>
        Background(config.TurnEnd, new Dictionary<string, object?>
        {
            ["type"] = "agent-turn-complete", ["thread-id"] = sessionId, ["turn-id"] = turn.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["cwd"] = cwd, ["input-messages"] = new[] { input }, ["last-assistant-message"] = response,
        });

    /// <summary>Runs the approvalRequested hooks in the background.</summary>
    public void ApprovalRequested(string kind, string summary) =>
        Background(config.ApprovalRequested, new Dictionary<string, object?>
        {
            ["type"] = "approval-requested", ["thread-id"] = sessionId, ["cwd"] = cwd, ["kind"] = kind, ["summary"] = summary,
        });

    private void Background(List<HookCommand>? hooks, Dictionary<string, object?> payload)
    {
        if (hooks is not { Count: > 0 }) return;
        var json = JsonSerializer.Serialize(payload, Json);
        foreach (var hook in hooks)
            _ = Task.Run(async () =>
            {
                var run = await RunAsync(hook, json, lastArgument: true, CancellationToken.None);
                if (run.Problem is { } problem) warn($"{(string)payload["type"]!} hook {Describe(hook)}: {problem}");
            });
    }

    private static IEnumerable<HookCommand> Matching(List<HookCommand>? hooks, string tool) =>
        (hooks ?? []).Where(h => h.Command.Count > 0 && Matches(h.Match, tool));

    /// <summary>Whether <paramref name="pattern"/> (a glob, alternatives split by |) names <paramref name="tool"/>; null names every tool.</summary>
    internal static bool Matches(string? pattern, string tool) =>
        string.IsNullOrWhiteSpace(pattern) || pattern.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(p =>
            Regex.IsMatch(tool, "^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase));

    private static string Describe(HookCommand hook) => Path.GetFileName(hook.Command[0]);

    internal sealed record Run(int? ExitCode, string Stderr, string? Problem);

    internal async Task<Run> RunAsync(HookCommand hook, string json, bool lastArgument, CancellationToken cancellationToken)
    {
        var seconds = Math.Clamp(hook.TimeoutSeconds ?? HooksConfig.DefaultTimeoutSeconds, 1, HooksConfig.MaxTimeoutSeconds);
        var start = new ProcessStartInfo(hook.Command[0])
        {
            WorkingDirectory = cwd, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in hook.Command.Skip(1)) start.ArgumentList.Add(arg);
        if (lastArgument) start.ArgumentList.Add(json);
        start.Environment["FUSERAFT_SESSION_ID"] = sessionId;

        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException("it didn't start"); }
        catch (Exception ex) { return new(null, "", $"couldn't start: {ex.Message}"); }
        using (process)
        {
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.StandardInput.WriteAsync(json);
                process.StandardInput.Close();
            }
            catch (IOException) { /* a hook that doesn't read stdin may exit first */ }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                cancellationToken.ThrowIfCancellationRequested();
                return new(null, "", $"stopped after {seconds} s (timeoutSeconds)");
            }
            await stdout;
            var error = (await stderr).Trim();
            return new(process.ExitCode, error,
                process.ExitCode is 0 or BlockExitCode ? null : $"exited with {process.ExitCode}{(error.Length > 0 ? $": {Shorten(error, 300)}" : "")}");
        }
    }

    private static string Text(object? result) => result switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? "",
        _ => JsonSerializer.Serialize(result, Json),
    };

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private sealed class HookedTool(AIFunction inner, ReplHooks hooks) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var args = arguments.ToDictionary(a => a.Key, a => a.Value);
            var payload = new Dictionary<string, object?>
            {
                ["type"] = "pre-tool-use", ["session-id"] = hooks.SessionId, ["cwd"] = hooks.Cwd, ["tool"] = Name, ["arguments"] = args,
            };
            foreach (var hook in Matching(hooks.Config.PreToolUse, Name))
            {
                var run = await hooks.RunAsync(hook, JsonSerializer.Serialize(payload, Json), lastArgument: false, cancellationToken);
                if (run.ExitCode == BlockExitCode)
                    return $"[DENIED] The user's preToolUse hook ({Describe(hook)}) stopped this {Name} call" +
                           (run.Stderr.Length > 0 ? $": {Shorten(run.Stderr, MaxReasonChars)}" : ".") +
                           " Don't retry it unchanged; follow the reason, or tell the user.";
                if (run.Problem is { } problem) hooks.Warn($"preToolUse hook {Describe(hook)} ({Name}): {problem}; the call went ahead.");
            }

            var result = await base.InvokeCoreAsync(arguments, cancellationToken);

            var post = Matching(hooks.Config.PostToolUse, Name).ToList();
            if (post.Count == 0) return result;
            payload["type"] = "post-tool-use";
            payload["result"] = Shorten(Text(result), MaxResultChars);
            var notes = new List<string>();
            foreach (var hook in post)
            {
                var run = await hooks.RunAsync(hook, JsonSerializer.Serialize(payload, Json), lastArgument: false, cancellationToken);
                if (run.ExitCode == BlockExitCode && run.Stderr.Length > 0) notes.Add($"[The user's postToolUse hook ({Describe(hook)}) says: {Shorten(run.Stderr, MaxReasonChars)}]");
                else if (run.Problem is { } problem) hooks.Warn($"postToolUse hook {Describe(hook)} ({Name}): {problem}");
            }
            return notes.Count == 0 ? result : $"{Text(result)}\n\n{string.Join("\n", notes)}";
        }
    }
}
