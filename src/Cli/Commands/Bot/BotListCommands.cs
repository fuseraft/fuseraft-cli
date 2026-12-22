using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Bots;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Commands.Bot;

internal static class BotCli
{
    public static string ProjectRoot => Directory.GetCurrentDirectory();

    /// <summary>The ask rules, each with who may approve it when the file says.</summary>
    public static string AskRules(BotDefinition bot) =>
        string.Join(", ", bot.Ask.Select(a => bot.Approvers.TryGetValue(a, out var who) ? $"{a} (approved by {string.Join(", ", who)})" : a));

    /// <summary>
    /// Why a person shouldn't wake or chat with this bot here: another machine runs the crew, with the bot's memory and
    /// inbox. Null when this machine runs it, nobody does, or the remote can't be reached (a person's request isn't a
    /// duplicate of anything, so it isn't held up by the network).
    /// </summary>
    public static Task<string?> RunsElsewhereAsync(BotDefinition bot, CancellationToken ct) => RunsElsewhereAsync(bot, ProjectRoot, ct);

    public static async Task<string?> RunsElsewhereAsync(BotDefinition bot, string root, CancellationToken ct)
    {
        if (bot.Personal) return null;
        var status = await new BotCrew(root).StandingAsync(ct);
        return status.Standing == CrewStanding.Theirs
            ? $"{bot.Name}'s crew runs on {status.Holder}, which has its conversation, notes and inbox. " +
              "Talk to it there, or move the crew to this machine with fuseraft crew take."
            : null;
    }

    /// <summary>
    /// A bot that GitHub events wake reads text anyone can write. With more than read-only tools, that text could try
    /// to steer what it does with them; said once where the bot is set up, not at every wake.
    /// </summary>
    public static string? ExposureWarning(BotDefinition bot) =>
        bot.Tools is not null && bot.Triggers.Any(t => t.Event is BotEvents.CiFailed or BotEvents.IssueOpened)
            ? $"{bot.Name} has tools that change things and is woken by GitHub events, whose text anyone who can open an issue " +
              "or push a branch writes. Keep its approvals.allow narrow, give it a worktree, and don't allow pushing to shared branches. " +
              "See https://fuseraft.ai/fuseraft-cli/bots/#security."
            : null;

    /// <summary>Rules that let the bot run any code with nobody asked (<c>shell</c>, <c>shell: python</c>): said wherever its rules are.</summary>
    public static string? AnyCodeWarning(BotDefinition bot) =>
        bot.Allow.Where(a => BotApprovalRule.Parse(a) is { RunsAnyCode: true }).ToList() is { Count: > 0 } rules
            ? $"{bot.Name} may run any code with nobody asked ({string.Join(", ", rules)}): a shell or interpreter allowed with any arguments allows everything."
            : null;

    /// <summary>Who's at this terminal, for the audit log where no crew label is at hand.</summary>
    public static string LocalUser => $"{Environment.UserName} on {Environment.MachineName}";

    /// <summary>Who acted, for the record: <c>--by</c> when a program acts for a person, else <see cref="LocalUser"/>.</summary>
    public static string By(string? by) => by?.Trim() is { Length: > 0 } named ? named[..Math.Min(named.Length, 100)] : LocalUser;

    public static (BotDefinition Bot, BotStore Store)? Find(string name, bool json)
    {
        try
        {
            var bot = BotDefinitionLoader.Find(ProjectRoot, name);
            return (bot, new BotStore(ProjectRoot, bot.Name));
        }
        catch (InvalidOperationException ex)
        {
            if (json) WireProtocol.WriteError(ex.Message);
            else AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
            return null;
        }
    }

    public static void ReportProblems(IReadOnlyList<string> problems)
    {
        foreach (var p in problems)
            WireProtocol.StderrConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(p)}[/]");
    }

    public static string Ago(DateTimeOffset? t, DateTimeOffset now)
    {
        if (t is not { } at) return "never";
        var d = now - at;
        return d.TotalMinutes < 1 ? "just now"
             : d.TotalHours   < 1 ? $"{(int)d.TotalMinutes}m ago"
             : d.TotalDays    < 1 ? $"{(int)d.TotalHours}h ago"
             : $"{(int)d.TotalDays}d ago";
    }

    public static string BudgetLine(BotBudget b) =>
        $"{b.MaxWakesPerDay} wakes and {b.MaxTokensPerDay:N0} tokens a day; {b.MaxMinutes} min, {b.MaxTokens:N0} tokens and {b.MaxAudits} audits a wake";

    public static string OutcomeMarkup(string outcome) => outcome switch
    {
        BotOutcomes.Complete => "[green]complete[/]",
        BotOutcomes.Blocked  => "[cyan]blocked[/]",
        BotOutcomes.Running  => "[blue]running[/]",
        BotOutcomes.Failed or BotOutcomes.JudgeFailed or BotOutcomes.TimedOut or BotOutcomes.OverBudget => $"[red]{outcome}[/]",
        _ => $"[yellow]{outcome}[/]",
    };
}

public sealed class BotListSettings : CommandSettings
{
    [CommandOption("--json")]
    [Description("Print one JSON object to stdout instead of a table (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary><c>fuseraft bot list</c>: the project's bots, what wakes them and how they last did.</summary>
public sealed class BotListCommand : AsyncCommand<BotListSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BotListSettings settings, CancellationToken cancellationToken)
    {
        var load = BotDefinitionLoader.LoadAll(BotCli.ProjectRoot);
        var now  = DateTimeOffset.UtcNow;
        var bots = load.Bots.Select(b => WireBot.From(b, new BotStore(BotCli.ProjectRoot, b.Name), now, withNotes: false)).ToList();
        BotCli.ReportProblems(load.Problems);

        if (settings.Json) return WireProtocol.WriteList(bots);

        if (bots.Count == 0)
        {
            AnsiConsole.MarkupLine($"[dim]No bots in {Markup.Escape(BotDefinitionLoader.Directory(BotCli.ProjectRoot))}. Create one with[/] [bold]fuseraft bot new <name>[/][dim].[/]");
            return load.Problems.Count > 0 ? 1 : 0;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("bot").AddColumn("wakes on").AddColumn("last wake").AddColumn("today").AddColumn("inbox").AddColumn("goal");
        foreach (var b in bots)
        {
            var name = b.Enablement == "notEnabled" ? $"{Markup.Escape(b.Name)} [yellow](not enabled)[/]"
                     : b.Enablement == "changed" ? $"{Markup.Escape(b.Name)} [yellow](changed: enable again)[/]"
                     : b.Paused ? $"{Markup.Escape(b.Name)} [dim](paused)[/]"
                     : b.Busy is not null ? $"{Markup.Escape(b.Name)} [blue](awake)[/]"
                     : Markup.Escape(b.Name);
            if (b.Personal) name += " [dim]personal[/]";
            var triggers = b.Triggers.Count == 0 ? "[dim]manual only[/]" : string.Join("\n", b.Triggers.Select(t =>
                Markup.Escape(t.Description) + (t.Next is { } next ? $" [dim](next {next.ToLocalTime():MM-dd HH:mm})[/]" : "")));
            var last = b.LastRun is { } r ? $"{BotCli.OutcomeMarkup(r.Outcome)} [dim]{BotCli.Ago(r.StartedAt, now)}[/]" : "[dim]never[/]";
            table.AddRow(name, triggers, last, $"{b.WakesToday}/{b.Budget.MaxWakesPerDay}",
                b.PendingInbox > 0 ? $"[yellow]{b.PendingInbox}[/]" : "[dim]0[/]", Markup.Escape(b.Goal));
        }
        AnsiConsole.Write(table);
        if (bots.Any(b => !b.Personal))
        {
            var crew = await new BotCrew(BotCli.ProjectRoot).StandingAsync(cancellationToken);
            if (crew.Standing == CrewStanding.Theirs)
                AnsiConsole.MarkupLine($"[blue]●[/] [dim]The crew runs on[/] [bold]{Markup.Escape(crew.Holder ?? "another machine")}[/][dim]: its bots' wakes, inboxes and notes are there. Personal bots run here.[/]");
            else if (crew.Standing == CrewStanding.Mine)
                AnsiConsole.MarkupLine("[green]●[/] [dim]The crew runs on this machine.[/]");
        }
        if (bots.Any(b => b.PendingInbox > 0))
            AnsiConsole.MarkupLine("[dim]Answer the inbox with[/] [bold]fuseraft bot inbox[/][dim].[/]");
        if (bots.Any(b => b.Enablement != "enabled"))
            AnsiConsole.MarkupLine("[dim]Nothing wakes a bot until you've reviewed it with[/] [bold]fuseraft bot enable <name>[/][dim].[/]");
        return 0;
    }
}

public class BotNameSettings : CommandSettings
{
    [CommandArgument(0, "<name>")]
    [Description("The bot's name (its file is .fuseraft/bots/<name>.md).")]
    public string Name { get; set; } = string.Empty;

    [CommandOption("--json")]
    [Description("Print one JSON object to stdout (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary><c>fuseraft bot show</c>: one bot in full, with its notes, inbox and recent runs.</summary>
public sealed class BotShowCommand : Command<BotNameSettings>
{
    public override int Execute(CommandContext context, BotNameSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, settings.Json) is not var (bot, store)) return 1;
        var now  = DateTimeOffset.UtcNow;
        var wire = WireBot.From(bot, store, now, withNotes: true);
        if (settings.Json) return WireProtocol.WriteItem(wire);

        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(bot.Name)}[/]{(wire.Paused ? " [dim](paused)[/]" : "")}{(wire.Busy is { } busy ? $" [blue](awake: {Markup.Escape(busy)})[/]" : "")}");
        AnsiConsole.MarkupLine($"[dim]{Markup.Escape(bot.Description)}[/]");
        if (BotCli.ExposureWarning(bot) is { } exposure) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(exposure)}[/]");
        if (BotCli.AnyCodeWarning(bot) is { } anyCode) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(anyCode)}[/]");
        if (BotWaker.NotEnabledReason(bot, store) is { } off) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(off)}[/]");
        AnsiConsole.MarkupLine($"  goal       {Markup.Escape(bot.Goal)}");
        AnsiConsole.MarkupLine($"  model      {Markup.Escape(bot.Model ?? "(default)")}");
        AnsiConsole.MarkupLine($"  tools      {Markup.Escape(bot.Tools is null ? "read-only" : bot.AllTools ? "all" : string.Join(", ", bot.Tools))}");
        AnsiConsole.MarkupLine($"  allowed    {Markup.Escape(wire.Allow.Count == 0 ? "nothing that needs approval" : string.Join(", ", wire.Allow))}");
        if (bot.Ask.Count > 0)  AnsiConsole.MarkupLine($"  asks       {Markup.Escape(BotCli.AskRules(bot))} [dim](a person, every time)[/]");
        if (bot.Deny.Count > 0) AnsiConsole.MarkupLine($"  refused    {Markup.Escape(string.Join(", ", bot.Deny))}");
        AnsiConsole.MarkupLine($"  workspace  {wire.Workspace}");
        foreach (var t in bot.Teams) AnsiConsole.MarkupLine($"  runs team  {Markup.Escape(t.Name)} [dim]{Markup.Escape(t.Path)} (up to {bot.Budget.MaxTeamMinutes} min)[/]");
        AnsiConsole.MarkupLine($"  budget     {BotCli.BudgetLine(bot.Budget)} [dim]({wire.WakesToday} wakes and {wire.TokensToday:N0} tokens used today)[/]");
        foreach (var t in wire.Triggers)
            AnsiConsole.MarkupLine($"  wakes on   {Markup.Escape(t.Description)}{(t.Next is { } n ? $" [dim](next {n.ToLocalTime():yyyy-MM-dd HH:mm})[/]" : "")}");
        if (wire.Triggers.Count == 0) AnsiConsole.MarkupLine("  wakes on   [dim]nothing; wake it with fuseraft bot wake[/]");
        AnsiConsole.MarkupLine($"  file       [dim]{Markup.Escape(bot.SourcePath)}[/]");
        AnsiConsole.MarkupLine($"  state      [dim]{Markup.Escape(store.Root)}[/]");

        var pending = store.LoadInbox().Where(i => i.Status == BotInboxStatus.Pending).ToList();
        if (pending.Count > 0)
        {
            AnsiConsole.MarkupLine("\n[bold]Inbox[/]");
            foreach (var i in pending)
                AnsiConsole.MarkupLine($"  [yellow]{i.Id}[/] {i.Kind,-8} {Markup.Escape(i.Describe())}");
        }

        var runs = store.LoadRuns().TakeLast(5).Reverse().ToList();
        if (runs.Count > 0)
        {
            AnsiConsole.MarkupLine("\n[bold]Recent wakes[/]");
            foreach (var r in runs)
                AnsiConsole.MarkupLine($"  {r.StartedAt.ToLocalTime():MM-dd HH:mm} {BotCli.OutcomeMarkup(r.Outcome)} [dim]{Markup.Escape(r.Trigger)}[/]");
        }

        AnsiConsole.MarkupLine("\n[bold]Notes[/]");
        AnsiConsole.WriteLine(store.ReadNotes().Trim());
        return 0;
    }
}

public sealed class BotLogSettings : BotNameSettings
{
    [CommandOption("-n|--limit <N>")]
    [Description("How many wakes to show, newest first. Default 10.")]
    [DefaultValue(10)]
    public int Limit { get; set; } = 10;
}

/// <summary><c>fuseraft bot log</c>: a bot's wakes, with each one's report.</summary>
public sealed class BotLogCommand : Command<BotLogSettings>
{
    public override int Execute(CommandContext context, BotLogSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, settings.Json) is not var (_, store)) return 1;
        var runs = store.LoadRuns().Reverse().Take(Math.Max(1, settings.Limit)).ToList();
        if (settings.Json) return WireProtocol.WriteList(runs);
        if (runs.Count == 0)
        {
            AnsiConsole.MarkupLine($"[dim]{Markup.Escape(settings.Name)} hasn't woken yet.[/]");
            return 0;
        }
        foreach (var r in runs)
        {
            var took = r.EndedAt is { } end ? $"{(end - r.StartedAt).TotalMinutes:0.#} min" : "running";
            AnsiConsole.MarkupLine($"[bold]{r.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm}[/] {BotCli.OutcomeMarkup(r.Outcome)} [dim]· {Markup.Escape(r.Trigger)} · {took} · {r.ToolCalls} tool calls · {r.InputTokens + r.OutputTokens:N0} tokens · run {r.Id}[/]");
            if (r.Score is { } score && r.Outcome != BotOutcomes.Complete)
                AnsiConsole.MarkupLine($"  [dim]judge {score:P0}: {Markup.Escape(r.Missing ?? "")}[/]");
            foreach (var d in r.Denied) AnsiConsole.MarkupLine($"  [yellow]denied[/] {Markup.Escape(d)}");
            if (r.FilesChanged.Count > 0) AnsiConsole.MarkupLine($"  [dim]changed {Markup.Escape(string.Join(", ", r.FilesChanged))}[/]");
            if (r.Error is { } err) AnsiConsole.MarkupLine($"  [red]{Markup.Escape(err)}[/]");
            if (r.Report is { Length: > 0 } report) AnsiConsole.WriteLine("  " + report.Replace("\n", "\n  "));
            AnsiConsole.WriteLine();
        }
        return 0;
    }
}
