using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace fuseraft.Cli.Commands.Repl;

public sealed class ExecSettings : ReplSettings
{
    [CommandArgument(0, "[TASK]")]
    [Description("The task. Without it, the task is read from stdin.")]
    public string? Task { get; set; }

    [CommandOption("--stdin")]
    [Description("Also read stdin and add it after the task, e.g. git diff | fuseraft exec --stdin \"review this\".")]
    public bool Stdin { get; set; }

    [CommandOption("-o|--output <FORMAT>")]
    [Description("text (the final reply), json (one summary object) or stream-json (the session's events as JSONL). Default text.")]
    public string? Output { get; set; }

    [CommandOption("--approve <MODE>")]
    [Description("What runs without asking: read-only (default), edits (also file changes in the sandbox) or all (also shell, git and http).")]
    public string? Approve { get; set; }
}

/// <summary>
/// <c>fuseraft exec</c>: the REPL agent on one task, with no one at the keyboard. It never prompts (approvals come
/// from <c>--approve</c>), everything but the result goes to stderr, and the exit code says whether it worked.
/// </summary>
public sealed class ExecCommand(ILoggerFactory loggerFactory) : AsyncCommand<ExecSettings>
{
    internal static readonly string[] Outputs = ["text", "json", "stream-json"];

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public override async Task<int> ExecuteAsync(CommandContext context, ExecSettings settings, CancellationToken cancellationToken)
    {
        var stdout = Console.Out;
        var output = (settings.Output ?? "text").Trim().ToLowerInvariant();
        if (!Outputs.Contains(output))
            return Fail($"--output must be text, json or stream-json, not '{settings.Output}'.");
        if (ExecApprovalService.Parse(settings.Approve) is not { } approve)
            return Fail($"--approve must be read-only, edits or all, not '{settings.Approve}'.");
        if (settings.Bot is not null || settings.Plain || OrchestratorConfigLoader.VsCodeMode)
            return Fail("exec can't be combined with --bot, --plain or --vscode.");

        // Only when asked: a CI step's stdin can be a pipe nobody ever closes, and reading it would never end.
        var readStdin = settings.Stdin || string.IsNullOrWhiteSpace(settings.Task);
        var piped     = readStdin && Console.IsInputRedirected ? await Console.In.ReadToEndAsync(cancellationToken) : null;
        var task  = ComposeTask(settings.Task, piped);
        if (task is null)
            return Fail("Give the task as an argument or on stdin: fuseraft exec \"fix the failing test\".");

        var run = new ExecRun(task);
        settings.Exec = (run, new ExecApprovalService(approve), output == "stream-json");

        // Everything the REPL prints is status; stdout carries only the result.
        Console.SetOut(Console.Error);
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Error) });
        ReplJsonBridge.Writer = stdout;
        ReplConsole.NoSpinners = Console.IsErrorRedirected;
        int code;
        try
        {
            code = await new ReplCommand(loggerFactory).ExecuteAsync(context, settings, cancellationToken);
        }
        finally
        {
            Console.SetOut(stdout);
        }

        var ok = code == 0 && !run.Failed && run.Sent;
        switch (output)
        {
            case "text":
                if (run.LastReply is { Length: > 0 } reply) await stdout.WriteLineAsync(reply);
                break;
            case "json":
                await stdout.WriteLineAsync(JsonSerializer.Serialize(Summary(run, settings.Exec.Value.Approvals, ok), JsonOptions));
                break;
            case "stream-json":
                await stdout.WriteLineAsync(JsonSerializer.Serialize(new { type = "exec_result", summary = Summary(run, settings.Exec.Value.Approvals, ok) }, JsonOptions));
                break;
        }
        await stdout.FlushAsync(cancellationToken);
        return ok ? 0 : 1;

        int Fail(string message)
        {
            Console.Error.WriteLine($"fuseraft exec: {message}");
            return 2;
        }
    }

    /// <summary>The task to send: the argument, the piped text, or the argument with the piped text after it.</summary>
    internal static string? ComposeTask(string? argument, string? piped)
    {
        var arg  = string.IsNullOrWhiteSpace(argument) ? null : argument.Trim();
        var pipe = string.IsNullOrWhiteSpace(piped) ? null : piped.Trim();
        return (arg, pipe) switch
        {
            (null, null)  => null,
            (_, null)     => arg,
            (null, _)     => pipe,
            _             => $"{arg}\n\n<stdin>\n{pipe}\n</stdin>",
        };
    }

    internal static object Summary(ExecRun run, ExecApprovalService approvals, bool ok) => new Dictionary<string, object?>
    {
        ["ok"]        = ok,
        ["sessionId"] = run.SessionId,
        ["reply"]     = run.LastReply,
        ["error"]     = run.Error,
        ["files"]     = run.Files.Select(f => new { change = f.Sigil.ToString(), path = f.Path }).ToArray(),
        ["denied"]    = approvals.Denied,
        ["approve"]   = approvals.Mode switch { ExecApproveMode.Edits => "edits", ExecApproveMode.All => "all", _ => "read-only" },
        ["usage"]     = run.Usage is { } u ? new { inputTokens = u.Input, outputTokens = u.Output, cachedInputTokens = u.Cached, costUsd = run.CostUsd is { } c ? Math.Round(c, 6) : (decimal?)null } : null,
    };
}
