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

    [CommandOption("--by <NAME>")]
    [Description("Who asked for the wake, for the audit log, when a program wakes it for a person (fuseraft-web does).")]
    public string? By { get; set; }
}

/// <summary><c>fuseraft bot wake</c>: one wake now, with nobody asked anything while it runs.</summary>
public sealed class BotWakeCommand : AsyncCommand<BotWakeSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BotWakeSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, settings.Json) is not var (bot, store)) return 1;
        if (await BotCli.RunsElsewhereAsync(bot, cancellationToken) is { } elsewhere)
        {
            if (settings.Json) return WireProtocol.WriteError(elsewhere);
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(elsewhere)}[/]");
            return 1;
        }

        var console = settings.Json ? WireProtocol.StderrConsole : AnsiConsole.Console;
        var waker = new BotWaker(BotWaker.DefaultLauncher(_ => { }))
        {
            ReplArgs = settings.ReplArgs(),
            Progress = line => console.MarkupLine($"[dim]{Markup.Escape(line)}[/]"),
        };
        var by = settings.By?.Trim() is { Length: > 0 } ? BotCli.By(settings.By) : null;
        var request = new BotWakeRequest(by is null ? "a person (bot wake)" : $"{by} (bot wake)", settings.Message, By: by ?? BotCli.LocalUser);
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

    /// <summary>Queues the items of triggers with <c>queue:</c> as work items at their station; what to print.</summary>
    internal static IEnumerable<string> QueueWork(BotDefinition bot, IReadOnlyList<BotDue> queued, IReadOnlyList<BotDefinition> crew)
    {
        var store = new WorkItemStore(BotCli.ProjectRoot);
        foreach (var d in queued)
        {
            if (crew.All(b => b.Name != d.Queue))
            {
                yield return $"[yellow]⚠ {Markup.Escape(bot.Name)}: {Markup.Escape(d.Request.Trigger)} queues at '{Markup.Escape(d.Queue!)}', which isn't an enabled bot of the crew. Nothing was queued; it's tried again at the next tick.[/]";
                continue;
            }
            foreach (var item in d.Items)
            {
                var (title, detail) = d.Work.TryGetValue(item.Id, out var w) ? w : (item.Id, null);
                var added = store.Add(title, d.Queue!, $"bot:{bot.Name}", detail, source: $"{bot.Name}:{d.Key}:{item.Id}");
                yield return $"[dim]{DateTime.Now:HH:mm:ss} {Markup.Escape(bot.Name)} queued {Markup.Escape(added.Id)} at {Markup.Escape(d.Queue!)}: {Markup.Escape(added.Title)}[/]";
            }
        }
    }

    internal static async Task<int> TickAsync(BotTickSettings settings, CancellationToken ct)
    {
        var load = BotDefinitionLoader.LoadAll(BotCli.ProjectRoot);
        BotCli.ReportProblems(load.Problems);
        var failures = 0;

        var enabled = new List<BotDefinition>();
        foreach (var bot in load.Bots)
        {
            var store = new BotStore(BotCli.ProjectRoot, bot.Name);
            if (BotWaker.NotEnabledReason(bot, store) is not { } off)
            {
                enabled.Add(bot);
                continue;
            }
            lock (Reported)
                if (!Reported.Add($"{bot.Name}:{bot.Fingerprint()}")) continue;
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(off)}[/]");
        }
        if (enabled.Count == 0) return 0;

        // One machine runs the crew. Elsewhere this tick stands by, and takes over if that machine's lease lapses.
        // Personal bots aren't in the crew: they run wherever they're defined.
        var crewBots = enabled.Where(b => !b.Personal).ToList();
        var crew     = new BotCrew(BotCli.ProjectRoot);
        var status   = crewBots.Count == 0 ? new CrewStatus(CrewStanding.Local)
                     : settings.DryRun     ? await crew.StandingAsync(ct)
                     : await crew.EnsureAsync(crewBots, ct);
        var unavailable = false;
        switch (status.Standing)
        {
            case CrewStanding.Theirs:
                Once($"theirs:{status.Holder}", $"[dim]The crew runs on {Markup.Escape(status.Holder ?? "another machine")}. This machine stands by, and takes over if that stops (or run [bold]fuseraft crew take[/]).[/]");
                enabled = [.. enabled.Where(b => b.Personal)];
                break;
            case CrewStanding.Unavailable:
                Once($"unavailable:{status.Problem}", $"[yellow]⚠ No crew bot woke: {Markup.Escape(status.Problem ?? "the crew's lease couldn't be checked")}. " +
                     "They wake again once it can be; [bold]fuseraft crew[/] says more.[/]");
                enabled = [.. enabled.Where(b => b.Personal)];
                unavailable = true;
                break;
            case CrewStanding.Mine when status.TookOverFrom is { } from:
                AnsiConsole.MarkupLine($"[cyan]Took the crew over from {Markup.Escape(from)}.[/] [dim]Triggers carry on from where it left them.[/]");
                break;
            case CrewStanding.Mine when status.Acquired:
                AnsiConsole.MarkupLine("[cyan]This machine runs the crew now.[/] [dim]Other machines stand by; see[/] [bold]fuseraft crew[/][dim].[/]");
                break;
        }
        if (status.Standing is CrewStanding.Mine or CrewStanding.Local)
            lock (Reported) Reported.RemoveWhere(r => r.StartsWith("theirs:", StringComparison.Ordinal) || r.StartsWith("unavailable:", StringComparison.Ordinal));
        var crewLeased = status.Standing == CrewStanding.Mine;
        if (!settings.DryRun && status.Standing is CrewStanding.Mine or CrewStanding.Local)
            foreach (var line in WorkWatch.Check(BotCli.ProjectRoot, crewBots, DateTimeOffset.UtcNow))
                AnsiConsole.MarkupLine($"[cyan]{Markup.Escape(line)}[/]");

        await Task.WhenAll(enabled.Select(async bot =>
        {
            var store    = new BotStore(BotCli.ProjectRoot, bot.Name);
            var parallel = bot.Budget.MaxParallel > 1;
            var mainBusy = store.WakeLockHolder() is not null;
            if (store.LoadState().Paused || (mainBusy && !parallel)) return;

            var triggers = new BotTriggers(BotTriggers.DefaultRunner);
            var due      = await triggers.DueAsync(bot, store, ct, record: !settings.DryRun);
            foreach (var p in triggers.Problems) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(p)}[/]");
            if (parallel) due = Lanes(bot, store, due, mainBusy);
            if (due.Count == 0) return;

            if (settings.DryRun)
            {
                foreach (var q in due.Where(d => d.Queue is not null))
                    AnsiConsole.MarkupLine($"[dim]Would queue {q.Items.Count} item(s) from[/] [bold]{Markup.Escape(bot.Name)}[/] [dim]at {Markup.Escape(q.Queue!)}[/]");
                due = [.. due.Where(d => d.Queue is null)];
                if (due.Count == 0) return;
                var would = BotTriggers.Merge(due);
                AnsiConsole.MarkupLine($"[dim]Would wake[/] [bold]{Markup.Escape(bot.Name)}[/][dim]: {Markup.Escape(would.Trigger)}[/]");
                if (would.Message is { Length: > 0 } message)
                    AnsiConsole.MarkupLine($"[dim]{Markup.Escape(message)}[/]");
                return;
            }

            var leased = crewLeased && !bot.Personal;
            if (leased)
            {
                // Still this machine's crew (another may have taken it over since the tick began), then claim what woke it.
                var now = await crew.EnsureAsync(crewBots, ct, refresh: true);
                if (now.Standing != CrewStanding.Mine)
                {
                    AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(bot.Name)} didn't wake: the crew is no longer this machine's ({Markup.Escape(now.Holder ?? now.Problem ?? "unknown")}).[/]");
                    return;
                }
                var ids    = due.SelectMany(d => d.Items.Select(i => (Due: d, Item: i, Id: BotCrew.ClaimId(bot.Name, d.Key, i.Id)))).ToList();
                var claims = await crew.ClaimAsync(ids.Select(x => x.Id), ct);
                if (claims.Problems.Count > 0)
                {
                    AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(bot.Name)} didn't wake: {Markup.Escape(claims.Problems[0])}. It's tried again at the next tick.[/]");
                    return;
                }
                // What another machine already claimed is its to handle: recorded as seen here, and left out of the wake.
                var handled = due.Where(d => d.Keep(i => !claims.Taken.Contains(BotCrew.ClaimId(bot.Name, d.Key, i.Id))) is null).ToList();
                if (handled.Count > 0) triggers.Commit(store, handled);
                due = [.. due.Select(d => d.Keep(i => !claims.Taken.Contains(BotCrew.ClaimId(bot.Name, d.Key, i.Id)))).OfType<BotDue>()];
                if (due.Count == 0)
                {
                    await crew.EnsureAsync(crewBots, ct, refresh: true);
                    return;
                }
            }

            if (due.Any(d => d.Queue is not null))
            {
                var queued = due.Where(d => d.Queue is not null).ToList();
                foreach (var line in QueueWork(bot, queued, crewBots)) AnsiConsole.MarkupLine(line);
                triggers.Commit(store, queued.Where(d => crewBots.Any(b => b.Name == d.Queue)));
                due = [.. due.Where(d => d.Queue is null)];
                if (due.Count == 0)
                {
                    if (leased) await crew.EnsureAsync(crewBots, ct, refresh: true);
                    return;
                }
            }

            // A parallel bot takes each work item in a lane of its own; its other triggers share one ordinary wake.
            var work  = parallel ? due.FirstOrDefault(d => d.IsWork) : null;
            var whole = work is null ? due : [.. due.Where(d => d != work)];
            var wakes = new List<Task>();
            if (whole.Count > 0) wakes.Add(WakeOnceAsync(whole, lane: null));
            var lanes = work?.Items.Select(i => (Item: i, Task: WakeLaneAsync(work, i))).ToList() ?? [];
            await Task.WhenAll(wakes.Concat(lanes.Select(l => (Task)l.Task)));
            var started = lanes.Where(l => l.Task.Result).Select(l => l.Item.Id).ToHashSet();
            if (work is not null && started.Count > 0 && work.Keep(i => started.Contains(i.Id)) is { } woke) triggers.Commit(store, [woke]);

            async Task<bool> WakeLaneAsync(BotDue lane, BotDueItem item) =>
                lane.Keep(i => i.Id == item.Id) is { } one && await WakeOnceAsync([one], BotDue.WorkItemOf(item));

            async Task<bool> WakeOnceAsync(IReadOnlyList<BotDue> dues, string? lane)
            {
                var waker = new BotWaker(BotWaker.DefaultLauncher(_ => { }))
                {
                    ReplArgs = settings.ReplArgs(),
                    Lane     = lane,
                    Progress = line => AnsiConsole.MarkupLine($"[dim]{DateTime.Now:HH:mm:ss} {Markup.Escape(lane is null ? line : $"[{lane}] {line}")}[/]"),
                };
                var run = await waker.WakeAsync(bot, store, BotTriggers.Merge(dues), ct,
                    () => BotWorktree.EnsureAsync(bot, store, BotTriggers.DefaultRunner, ct, lane));
                if (run is null)
                {
                    AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(waker.Skipped ?? $"{bot.Name} didn't wake.")}[/]");
                    return false;
                }
                if (run.Outcome is BotOutcomes.Failed or BotOutcomes.TimedOut or BotOutcomes.OverBudget) Interlocked.Increment(ref failures);
                if (lane is not null && await BotWorktree.RemoveAsync(store, BotTriggers.DefaultRunner, ct, lane) is { } kept)
                    AnsiConsole.MarkupLine($"[dim]{Markup.Escape(kept)}[/]");
                // A wake whose REPL never started (no model configured, no worktree) hasn't seen what woke it: the trigger stays
                // due for the next tick, which the day's wake budget still bounds.
                var sawIt = run.SessionId is not null || run.Outcome != BotOutcomes.Failed;
                if (!sawIt) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(bot.Name)} didn't start; its trigger is tried again at the next tick.[/]");
                else if (lane is null) triggers.Commit(store, dues);
                return sawIt;
            }

            // Where the triggers now stand goes into the lease, so a machine taking over starts from here.
            if (leased) await crew.EnsureAsync(crewBots, ct, refresh: true);
        }));

        return failures > 0 || unavailable ? 1 : 0;
    }

    /// <summary>
    /// For a parallel bot: its work trigger narrowed to as many items as it has free lanes, skipping items a lane already
    /// has, and its other triggers only when its one-at-a-time wake is free.
    /// </summary>
    internal static List<BotDue> Lanes(BotDefinition bot, BotStore store, IReadOnlyList<BotDue> due, bool mainBusy)
    {
        var busy = store.BusyLanes();
        var free = Math.Max(0, bot.Budget.MaxParallel - busy.Count);
        var kept = new List<BotDue>();
        foreach (var d in due)
        {
            if (!d.IsWork)
            {
                if (!mainBusy) kept.Add(d);
                continue;
            }
            var take = d.Items.Where(i => !busy.Contains(BotDue.WorkItemOf(i))).Take(free).Select(i => i.Id).ToHashSet();
            if (take.Count > 0 && d.Keep(i => take.Contains(i.Id)) is { } narrowed) kept.Add(narrowed);
        }
        return kept;
    }

    private static void Once(string key, string markup)
    {
        lock (Reported)
            if (!Reported.Add(key)) return;
        AnsiConsole.MarkupLine(markup);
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
        if (await BotCli.RunsElsewhereAsync(bot, cancellationToken) is { } elsewhere)
        {
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(elsewhere)}[/]");
            return 1;
        }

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
