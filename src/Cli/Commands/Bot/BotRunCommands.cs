using System.ComponentModel;
using System.Diagnostics;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Acp;
using fuseraft.Cli.Bots;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Commands.Bot;

public class BotSandboxSettings : CommandSettings
{
    [CommandOption("--sandbox <MODE>")]
    [Description("Where the bot's shell commands run: path (the default) or container, as for fuseraft repl.")]
    public string? Sandbox { get; set; }

    [CommandOption("--sandbox-network")]
    [Description("Give the shell container a network. Needs --sandbox container.")]
    public bool SandboxNetwork { get; set; }

    [CommandOption("--sandbox-image <IMAGE>")]
    [Description("Image for the shell container. Needs --sandbox container.")]
    public string? SandboxImage { get; set; }

    internal IReadOnlyList<string> ReplArgs()
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(Sandbox))      args.AddRange(["--sandbox", Sandbox]);
        if (SandboxNetwork)                           args.Add("--sandbox-network");
        if (!string.IsNullOrWhiteSpace(SandboxImage)) args.AddRange(["--sandbox-image", SandboxImage]);
        return args;
    }
}

public sealed class BotWakeSettings : BotSandboxSettings
{
    [CommandArgument(0, "<name>")]
    [Description("The bot to wake.")]
    public string Name { get; set; } = string.Empty;

    [CommandArgument(1, "[message]")]
    [Description("What to tell it: a task, a question, or nothing to have it check on its goal.")]
    public string? Message { get; set; }

    [CommandOption("--json")]
    [Description("Print the run as one JSON object to stdout (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary><c>fuseraft bot wake</c>: one wake now, with nobody asked anything while it runs.</summary>
public sealed class BotWakeCommand : AsyncCommand<BotWakeSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BotWakeSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, settings.Json) is not var (bot, store)) return 1;

        var console = settings.Json ? WireProtocol.StderrConsole : AnsiConsole.Console;
        var waker = new BotWaker(BotWaker.DefaultLauncher(_ => { }))
        {
            ReplArgs = settings.ReplArgs(),
            Progress = line => console.MarkupLine($"[dim]{Markup.Escape(line)}[/]"),
        };
        var request = new BotWakeRequest("a person (bot wake)", settings.Message);
        var run = await waker.WakeAsync(bot, store, request, cancellationToken,
            () => BotWorktree.EnsureAsync(bot, store, BotTriggers.DefaultRunner, cancellationToken));

        if (run is null)
        {
            if (settings.Json) return WireProtocol.WriteError(waker.Skipped ?? "The wake didn't run.");
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(waker.Skipped ?? "The wake didn't run.")}[/]");
            return 1;
        }
        if (settings.Json) return WireProtocol.WriteItem(run) == 0 && run.Outcome != BotOutcomes.Failed ? 0 : 1;

        BotWakeReport.Print(bot, store, run);
        return run.Outcome is BotOutcomes.Failed or BotOutcomes.TimedOut ? 1 : 0;
    }
}

internal static class BotWakeReport
{
    public static void Print(BotDefinition bot, BotStore store, BotRun run)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(bot.Name)}[/] {BotCli.OutcomeMarkup(run.Outcome)} [dim]· {run.ToolCalls} tool calls · {run.InputTokens + run.OutputTokens:N0} tokens[/]");
        if (run.Report is { Length: > 0 } report) AnsiConsole.WriteLine(report);
        if (run.Error is { } err) AnsiConsole.MarkupLine($"[red]{Markup.Escape(err)}[/]");
        if (run.Outcome == BotOutcomes.Blocked && run.Missing is { } missing)
            AnsiConsole.MarkupLine($"[cyan]Needs you:[/] {Markup.Escape(missing)}");
        var pending = store.LoadInbox().Count(i => i.Status == BotInboxStatus.Pending);
        if (pending > 0)
            AnsiConsole.MarkupLine($"[yellow]{pending} item(s) in {Markup.Escape(bot.Name)}'s inbox.[/] [dim]Answer them with[/] [bold]fuseraft bot inbox[/][dim].[/]");
    }
}

public sealed class BotTickSettings : BotSandboxSettings
{
    [CommandOption("--watch")]
    [Description("Keep running, checking every --interval seconds, instead of checking once and exiting.")]
    public bool Watch { get; set; }

    [CommandOption("--interval <SECONDS>")]
    [Description("Seconds between checks with --watch. Default 60.")]
    [DefaultValue(60)]
    public int Interval { get; set; } = 60;

    [CommandOption("--dry-run")]
    [Description("Say which bots are due without waking them. Trigger bookkeeping isn't changed for due triggers.")]
    public bool DryRun { get; set; }
}

/// <summary>
/// <c>fuseraft bot tick</c>: wakes every bot of the project whose triggers are due, each at most once,
/// bots side by side. Run it from cron or a systemd timer, or leave it running with <c>--watch</c>.
/// </summary>
public sealed class BotTickCommand : AsyncCommand<BotTickSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BotTickSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Interval < 10)
        {
            AnsiConsole.MarkupLine("[red]✗ --interval must be at least 10 seconds.[/]");
            return 1;
        }

        if (!settings.Watch) return await TickAsync(settings, cancellationToken);

        AnsiConsole.MarkupLine($"[dim]Watching {Markup.Escape(BotDefinitionLoader.Directory(BotCli.ProjectRoot))} every {settings.Interval}s. Ctrl+C stops.[/]");
        while (!cancellationToken.IsCancellationRequested)
        {
            await TickAsync(settings, cancellationToken);
            try { await Task.Delay(TimeSpan.FromSeconds(settings.Interval), cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
        return 0;
    }

    // With --watch, a bot waiting to be enabled is said once, not every interval.
    private static readonly HashSet<string> Reported = [];

    private static async Task<int> TickAsync(BotTickSettings settings, CancellationToken ct)
    {
        var load = BotDefinitionLoader.LoadAll(BotCli.ProjectRoot);
        BotCli.ReportProblems(load.Problems);
        var failures = 0;

        await Task.WhenAll(load.Bots.Select(async bot =>
        {
            var store    = new BotStore(BotCli.ProjectRoot, bot.Name);
            if (BotWaker.NotEnabledReason(bot, store) is { } off)
            {
                lock (Reported)
                    if (!Reported.Add($"{bot.Name}:{bot.Fingerprint()}")) return;
                AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(off)}[/]");
                return;
            }
            if (store.LoadState().Paused || store.WakeLockHolder() is not null) return;

            var triggers = new BotTriggers(BotTriggers.DefaultRunner);
            var due      = await triggers.DueAsync(bot, store, ct, record: !settings.DryRun);
            foreach (var p in triggers.Problems) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(p)}[/]");
            if (due.Count == 0) return;

            var request = BotTriggers.Merge(due);
            if (settings.DryRun)
            {
                AnsiConsole.MarkupLine($"[dim]Would wake[/] [bold]{Markup.Escape(bot.Name)}[/][dim]: {Markup.Escape(request.Trigger)}[/]");
                if (request.Message is { Length: > 0 } message)
                    AnsiConsole.MarkupLine($"[dim]{Markup.Escape(message)}[/]");
                return;
            }

            var waker = new BotWaker(BotWaker.DefaultLauncher(_ => { }))
            {
                ReplArgs = settings.ReplArgs(),
                Progress = line => AnsiConsole.MarkupLine($"[dim]{DateTime.Now:HH:mm:ss} {Markup.Escape(line)}[/]"),
            };
            var run = await waker.WakeAsync(bot, store, request, ct,
                () => BotWorktree.EnsureAsync(bot, store, BotTriggers.DefaultRunner, ct));
            if (run is null)
            {
                AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(waker.Skipped ?? $"{bot.Name} didn't wake.")}[/]");
                return;
            }
            // A wake whose REPL never started (no model configured, no worktree) hasn't seen what woke it: the trigger stays
            // due for the next tick, which the day's wake budget still bounds.
            if (run.SessionId is not null || run.Outcome != BotOutcomes.Failed) triggers.Commit(store, due);
            else AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(bot.Name)} didn't start; its trigger is tried again at the next tick.[/]");
            if (run.Outcome is BotOutcomes.Failed or BotOutcomes.TimedOut or BotOutcomes.OverBudget) Interlocked.Increment(ref failures);
        }));

        return failures > 0 ? 1 : 0;
    }
}

public sealed class BotChatSettings : BotSandboxSettings
{
    [CommandArgument(0, "<name>")]
    [Description("The bot to talk to.")]
    public string Name { get; set; } = string.Empty;

    [CommandOption("--plain")]
    [Description("Use the line-based REPL instead of the full-screen one.")]
    public bool Plain { get; set; }
}

/// <summary>
/// <c>fuseraft bot chat</c>: the REPL as the bot, in its session and workspace, with you there to
/// approve. The REPL holds the bot's lock, so no wake runs while you talk.
/// </summary>
public sealed class BotChatCommand : AsyncCommand<BotChatSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BotChatSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, json: false) is not var (bot, store)) return 1;

        // The REPL takes the bot's lock itself; this only saves starting one that would refuse.
        if (store.WakeLockHolder() is not null)
        {
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(bot.Name)} is busy ({Markup.Escape(store.WakeLockHolder() ?? "a wake")}). Try again when it's done.[/]");
            return 1;
        }

        string cwd;
        try { cwd = await BotWorktree.EnsureAsync(bot, store, BotTriggers.DefaultRunner, cancellationToken); }
        catch (InvalidOperationException ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        var args = new List<string> { "repl", "--bot", bot.Name };
        if (await BotWaker.ResumableSessionAsync(store.LoadState().SessionId, cwd, cancellationToken) is { } sid)
            args.AddRange(["--resume", sid]);
        if (settings.Plain) args.Add("--plain");
        args.AddRange(settings.ReplArgs());

        var psi = AcpReplProcess.SelfStartInfo(args);
        psi.WorkingDirectory = cwd;
        psi.UseShellExecute  = false;
        psi.Environment[ReplBotMode.ProjectRootEnvVar] = store.ProjectRoot;
        using var process = Process.Start(psi);
        if (process is null)
        {
            AnsiConsole.MarkupLine("[red]✗ Could not start the REPL.[/]");
            return 1;
        }
        // Ctrl+C belongs to the REPL, which stops a turn with it; this process just waits.
        await process.WaitForExitAsync(CancellationToken.None);
        return process.ExitCode;
    }
}
