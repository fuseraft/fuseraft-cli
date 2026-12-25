using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Commands.Bot;

/// <summary>What every <c>fuseraft work</c> command shares: the person acting, and JSON output.</summary>
public class WorkSettings : CommandSettings
{
    [CommandOption("--by <NAME>")]
    [Description("Who acts, for the item's history, when a program acts for a person (fuseraft-web does).")]
    public string? By { get; set; }

    [CommandOption("--json")]
    [Description("Print JSON to stdout (see docs/protocol.md).")]
    public bool Json { get; set; }
}

internal static class WorkCli
{
    public static WorkItemStore Store => new(BotCli.ProjectRoot);

    public static int Fail(bool json, string message)
    {
        if (json) return WireProtocol.WriteError(message);
        AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(message)}[/]");
        return 1;
    }

    /// <summary>A station: a crew bot of this project, by name.</summary>
    public static string Station(string name) =>
        BotDefinitionLoader.LoadAll(BotCli.ProjectRoot).Bots.FirstOrDefault(b => !b.Personal && b.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))?.Name
        ?? throw new ArgumentException($"No bot named '{name}' in {BotDefinitionLoader.Directory(BotCli.ProjectRoot)}: a station is one of the crew's bots.");

    public static int Done(WorkSettings s, WorkItem item, string said)
    {
        if (s.Json) return WireProtocol.WriteItem(item);
        AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(said)}: {Markup.Escape(WorkFlow.Line(item))}");
        return 0;
    }

    public static int Run(WorkSettings s, Func<int> act)
    {
        try { return act(); }
        catch (ArgumentException ex) { return Fail(s.Json, ex.Message); }
    }

    public static string StateMarkup(string state) => state switch
    {
        WorkStates.Done            => "[green]done[/]",
        WorkStates.Failed          => "[red]failed[/]",
        WorkStates.WaitingOnPerson => "[yellow]waiting on a person[/]",
        WorkStates.Cancelled       => "[dim]cancelled[/]",
        WorkStates.Queued          => "[dim]queued[/]",
        _                          => $"[cyan]{state}[/]",
    };
}

public sealed class WorkListSettings : WorkSettings
{
    [CommandOption("--state <STATE>")]
    [Description("Only items in this state: queued, claimed, building, inReview, waitingOnPerson, done, failed or cancelled.")]
    public string? State { get; set; }

    [CommandOption("--station <BOT>")]
    [Description("Only items at this bot's station.")]
    public string? Station { get; set; }

    [CommandOption("--all")]
    [Description("Include finished items (done, failed, cancelled), kept for 30 days.")]
    public bool All { get; set; }
}

/// <summary><c>fuseraft work list</c>: the crew's work items, open ones first.</summary>
public sealed class WorkListCommand : Command<WorkListSettings>
{
    public override int Execute(CommandContext context, WorkListSettings s, CancellationToken cancellationToken)
    {
        if (s.State is { } st && !WorkStates.All.Contains(st))
            return WorkCli.Fail(s.Json, $"--state must be one of {string.Join(", ", WorkStates.All)}.");
        var all   = WorkCli.Store.Load();
        var items = all
            .Where(i => s.All || s.State is not null || i.IsOpen)
            .Where(i => s.State is null || i.State == s.State)
            .Where(i => s.Station is null || i.Station.Equals(s.Station, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.IsOpen ? 0 : 1).ThenBy(i => i.State == WorkStates.WaitingOnPerson ? 0 : 1).ThenByDescending(i => i.UpdatedAt)
            .ToList();
        if (s.Json) return WireProtocol.WriteList(items);
        var hidden = s.All || s.State is not null ? 0 : all.Count(i => !i.IsOpen && (s.Station is null || i.Station.Equals(s.Station, StringComparison.OrdinalIgnoreCase)));
        var more   = hidden > 0 ? $"[dim]{hidden} finished item(s) not shown: add[/] [bold]--all[/] [dim]to list them.[/]" : null;
        if (items.Count == 0)
        {
            AnsiConsole.MarkupLine(hidden > 0
                ? "[dim]No open work items.[/]"
                : "[dim]No work items. Add one with[/] [bold]fuseraft work add \"<title>\" --station <bot>[/][dim].[/]");
            if (more is not null) AnsiConsole.MarkupLine(more);
            return 0;
        }
        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey)
            .AddColumn("Item").AddColumn("State").AddColumn("Station").AddColumn("Title").AddColumn(new TableColumn("Tokens").RightAligned()).AddColumn("Changed");
        foreach (var i in items)
            table.AddRow(i.Id, WorkCli.StateMarkup(i.State) + (i.Owner is { } o && WorkStates.IsActive(i.State) ? $" [dim]by {Markup.Escape(o)}[/]" : ""),
                Markup.Escape(i.Station),
                Markup.Escape(i.Title) + (i.WaitingOn is { } w ? $"\n[yellow]{Markup.Escape(w.Reason)}{(w.Person is { } p ? $" (for {Markup.Escape(p)})" : "")}[/]" : ""),
                i.Tokens > 0 ? i.Tokens.ToString("N0") : "[dim]—[/]", $"{i.UpdatedAt.ToLocalTime():MMM d HH:mm}");
        AnsiConsole.Write(table);
        var waiting = items.Count(i => i.State == WorkStates.WaitingOnPerson);
        if (waiting > 0)
            AnsiConsole.MarkupLine($"[yellow]{waiting} waiting on a person.[/] [dim]Answer with[/] [bold]fuseraft work resolve <item> \"<answer>\"[/][dim].[/]");
        if (more is not null) AnsiConsole.MarkupLine(more);
        return 0;
    }
}

public class WorkItemSettings : WorkSettings
{
    [CommandArgument(0, "<item>")]
    [Description("The item's id, from fuseraft work list.")]
    public string Item { get; set; } = string.Empty;
}

/// <summary><c>fuseraft work show</c>: one item in full, with its history.</summary>
public sealed class WorkShowCommand : Command<WorkItemSettings>
{
    public override int Execute(CommandContext context, WorkItemSettings s, CancellationToken cancellationToken)
    {
        if (WorkCli.Store.Get(s.Item) is not { } i) return WorkCli.Fail(s.Json, $"No work item '{s.Item}'.");
        if (s.Json) return WireProtocol.WriteItem(i);
        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(i.Id)}[/] {WorkCli.StateMarkup(i.State)} [dim]at[/] {Markup.Escape(i.Station)}  {Markup.Escape(i.Title)}");
        if (i.Source is not null) AnsiConsole.MarkupLine($"[dim]from {Markup.Escape(i.Source)}[/]");
        if (i.Branch is not null) AnsiConsole.MarkupLine($"[dim]branch {Markup.Escape(i.Branch)}[/]");
        if (i.DependsOn.Count > 0) AnsiConsole.MarkupLine($"[dim]after {Markup.Escape(string.Join(", ", i.DependsOn))}[/]");
        if (i.WaitingOn is { } w) AnsiConsole.MarkupLine($"[yellow]Waiting on {Markup.Escape(w.Person ?? "a person")}: {Markup.Escape(w.Reason)}[/]");
        AnsiConsole.MarkupLine($"[dim]{i.Tokens:N0} tokens over {i.Wakes} wake(s) · {i.Returns} return(s) · {i.Reports.Count} report(s)[/]");
        foreach (var r in i.Reports) AnsiConsole.MarkupLine($"[dim]report {Markup.Escape(r)}[/]");
        if (i.Detail is not null) { AnsiConsole.WriteLine(); AnsiConsole.WriteLine(i.Detail); }
        AnsiConsole.WriteLine();
        foreach (var h in i.History)
            AnsiConsole.MarkupLine($"[dim]{h.At.ToLocalTime():MMM d HH:mm}[/] {Markup.Escape(h.By)} [dim]→[/] {WorkCli.StateMarkup(h.State)} [dim]at {Markup.Escape(h.Station)}[/]{(h.Note is { } n ? $"  {Markup.Escape(n)}" : "")}");
        return 0;
    }
}

public sealed class WorkAddSettings : WorkSettings
{
    [CommandArgument(0, "<title>")]
    [Description("What done looks like, in one line.")]
    public string Title { get; set; } = string.Empty;

    [CommandOption("-s|--station <BOT>")]
    [Description("The bot whose station takes it.")]
    public string? Station { get; set; }

    [CommandOption("-d|--detail <TEXT>")]
    [Description("The task in full: what to change, and the check that proves it's done.")]
    public string? Detail { get; set; }

    [CommandOption("--after <ITEM>")]
    [Description("An item that must be done first. Repeatable.")]
    public string[]? After { get; set; }

    [CommandOption("--source <TEXT>")]
    [Description("Where it came from (an issue, a ticket). An item from the same source isn't added twice.")]
    public string? Source { get; set; }
}

/// <summary><c>fuseraft work add</c>: queues work at a station.</summary>
public sealed class WorkAddCommand : Command<WorkAddSettings>
{
    public override int Execute(CommandContext context, WorkAddSettings s, CancellationToken cancellationToken) => WorkCli.Run(s, () =>
    {
        if (string.IsNullOrWhiteSpace(s.Station)) throw new ArgumentException("--station is required: the bot that takes it.");
        var by = BotCli.By(s.By);
        var item = WorkCli.Store.Add(s.Title, WorkCli.Station(s.Station), $"person:{by}", s.Detail, s.Source ?? null, s.After);
        return WorkCli.Done(s, item, "Queued");
    });
}

public sealed class WorkResolveSettings : WorkItemSettings
{
    [CommandArgument(1, "<answer>")]
    [Description("Your answer, or what you did: the bot reads it in the item's history.")]
    public string Answer { get; set; } = string.Empty;

    [CommandOption("--to <BOT>")]
    [Description("Queue it at this station instead of the one it was at.")]
    public string? To { get; set; }
}

/// <summary><c>fuseraft work resolve</c>: answers an item in the exception queue and puts it back in the queue.</summary>
public sealed class WorkResolveCommand : Command<WorkResolveSettings>
{
    public override int Execute(CommandContext context, WorkResolveSettings s, CancellationToken cancellationToken) => WorkCli.Run(s, () =>
        WorkCli.Done(s, WorkFlow.Resolve(WorkCli.Store, s.Item, BotCli.By(s.By), s.Answer, s.To is null ? null : WorkCli.Station(s.To)), "Answered"));
}

public sealed class WorkPassSettings : WorkItemSettings
{
    [CommandArgument(1, "<station>")]
    [Description("The bot whose station takes it.")]
    public string Station { get; set; } = string.Empty;

    [CommandOption("-n|--note <TEXT>")]
    [Description("What that station needs to know.")]
    public string? Note { get; set; }
}

/// <summary><c>fuseraft work pass</c>: moves an open item to another station's queue.</summary>
public sealed class WorkPassCommand : Command<WorkPassSettings>
{
    public override int Execute(CommandContext context, WorkPassSettings s, CancellationToken cancellationToken) => WorkCli.Run(s, () =>
        WorkCli.Done(s, WorkFlow.Pass(WorkCli.Store, s.Item, $"person:{BotCli.By(s.By)}", WorkCli.Station(s.Station), s.Note, mustOwn: false), "Moved"));
}

public sealed class WorkNoteSettings : WorkItemSettings
{
    [CommandOption("-n|--note <TEXT>")]
    [Description("Why, for the item's history.")]
    public string? Note { get; set; }

    [CommandOption("--to <BOT>")]
    [Description("For retry: queue it at this station instead of the one it was at.")]
    public string? To { get; set; }
}

/// <summary><c>fuseraft work cancel</c>: stops an open item.</summary>
public sealed class WorkCancelCommand : Command<WorkNoteSettings>
{
    public override int Execute(CommandContext context, WorkNoteSettings s, CancellationToken cancellationToken) => WorkCli.Run(s, () =>
        WorkCli.Done(s, WorkFlow.Cancel(WorkCli.Store, s.Item, BotCli.By(s.By), s.Note), "Cancelled"));
}

/// <summary><c>fuseraft work retry</c>: queues a failed or cancelled item again.</summary>
public sealed class WorkRetryCommand : Command<WorkNoteSettings>
{
    public override int Execute(CommandContext context, WorkNoteSettings s, CancellationToken cancellationToken) => WorkCli.Run(s, () =>
        WorkCli.Done(s, WorkFlow.Retry(WorkCli.Store, s.Item, BotCli.By(s.By), s.To is null ? null : WorkCli.Station(s.To)), "Queued again"));
}
