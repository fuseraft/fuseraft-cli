using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Bots;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Commands.Bot;

public class CrewSettings : CommandSettings
{
    [CommandOption("--json")]
    [Description("Print the crew's standing as one JSON object to stdout (see docs/protocol.md).")]
    public bool Json { get; set; }
}

public sealed class CrewStatusSettings : CrewSettings
{
    [CommandOption("--cached")]
    [Description("Use this machine's last check while it's recent, for something that asks often, such as an editor or a dashboard.")]
    public bool Cached { get; set; }
}

/// <summary><c>fuseraft crew</c>: which machine runs the project's crew, checked on the remote now.</summary>
public sealed class CrewStatusCommand : AsyncCommand<CrewStatusSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, CrewStatusSettings settings, CancellationToken cancellationToken)
    {
        var status = await new BotCrew(BotCli.ProjectRoot).StandingAsync(cancellationToken, refresh: !settings.Cached);
        if (settings.Json) return WireProtocol.WriteItem(WireCrew.From(status));
        CrewCli.Print(status);
        return status.Standing == CrewStanding.Unavailable ? 1 : 0;
    }
}

public sealed class CrewTakeSettings : CrewSettings
{
    [CommandOption("-y|--yes")]
    [Description("Take the crew over from the machine running it without asking.")]
    public bool Yes { get; set; }
}

/// <summary><c>fuseraft crew take</c>: runs the crew on this machine from now on, taking it from another if need be.</summary>
public sealed class CrewTakeCommand : AsyncCommand<CrewTakeSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, CrewTakeSettings settings, CancellationToken cancellationToken)
    {
        var crew  = new BotCrew(BotCli.ProjectRoot);
        var bots  = CrewCli.EnabledBots();
        var now   = await crew.StandingAsync(cancellationToken, refresh: true);
        if (now.LeaseOff || !await CrewCli.HasRemoteAsync(cancellationToken))
        {
            const string why = "This project's crew runs without a lease here (no origin remote, or fuseraft crew lease off), so there's nothing to take.";
            if (settings.Json) return WireProtocol.WriteError(why);
            AnsiConsole.MarkupLine($"[yellow]⚠ {why}[/]");
            return 1;
        }
        if (now.Standing == CrewStanding.Theirs && !settings.Yes && !settings.Json)
        {
            AnsiConsole.MarkupLine($"The crew runs on [bold]{Markup.Escape(now.Holder ?? "another machine")}[/] (renewed {CrewCli.Ago(now.RenewedAt)}).");
            AnsiConsole.MarkupLine("[dim]Its bots' conversations, notes and inboxes stay there; their triggers carry on here from where that machine has them. " +
                                   "A wake it's in the middle of finishes there, and what it claimed isn't done again here.[/]");
            if (Console.IsInputRedirected)
            {
                AnsiConsole.MarkupLine("[red]✗ Nobody to ask: pass --yes to take the crew over.[/]");
                return 1;
            }
            if (!AnsiConsole.Confirm("Run the crew on this machine instead?", defaultValue: false)) return 1;
        }
        else if (now.Standing == CrewStanding.Theirs && settings.Json && !settings.Yes)
        {
            return WireProtocol.WriteError($"The crew runs on {now.Holder}. Pass --yes to take it over.");
        }

        var status = await crew.EnsureAsync(bots, cancellationToken, take: true);
        if (settings.Json) return status.Standing == CrewStanding.Mine ? WireProtocol.WriteItem(WireCrew.From(status)) : WireProtocol.WriteError(status.Problem ?? "The crew couldn't be taken over.");
        CrewCli.Print(status);
        return status.Standing == CrewStanding.Mine ? 0 : 1;
    }
}

/// <summary><c>fuseraft crew release</c>: stops running the crew here; the next machine that ticks takes it, from where the triggers stand.</summary>
public sealed class CrewReleaseCommand : AsyncCommand<CrewSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, CrewSettings settings, CancellationToken cancellationToken)
    {
        var status = await new BotCrew(BotCli.ProjectRoot).ReleaseAsync(CrewCli.EnabledBots(), cancellationToken);
        if (settings.Json)
            return status.Standing == CrewStanding.Unavailable ? WireProtocol.WriteError(status.Problem ?? "The crew couldn't be released.") : WireProtocol.WriteItem(WireCrew.From(status));
        switch (status.Standing)
        {
            case CrewStanding.Unavailable:
                AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(status.Problem ?? "The crew couldn't be released.")}[/]");
                return 1;
            case CrewStanding.Theirs:
                AnsiConsole.MarkupLine($"[dim]The crew runs on {Markup.Escape(status.Holder ?? "another machine")}, not here: nothing to release.[/]");
                return 0;
            default:
                AnsiConsole.MarkupLine("[green]✓[/] Released. The next machine that runs [bold]fuseraft bot tick[/] takes the crew, with its triggers where they stand.");
                AnsiConsole.MarkupLine("[dim]A tick here takes it back if nobody else has. Stop this machine's ticker to keep it from doing so.[/]");
                return 0;
        }
    }
}

public sealed class CrewLeaseSettings : CommandSettings
{
    [CommandArgument(0, "<on|off>")]
    [Description("off: run the crew here without coordinating machines. on: coordinate again (the default).")]
    public string Value { get; set; } = string.Empty;
}

/// <summary><c>fuseraft crew lease on|off</c>: whether this machine coordinates the crew through the remote.</summary>
public sealed class CrewLeaseCommand : Command<CrewLeaseSettings>
{
    public override int Execute(CommandContext context, CrewLeaseSettings settings, CancellationToken cancellationToken)
    {
        var off = settings.Value.Trim().ToLowerInvariant() switch
        {
            "off" => true,
            "on"  => false,
            _     => (bool?)null,
        };
        if (off is null)
        {
            AnsiConsole.MarkupLine("[red]✗ Say on or off.[/]");
            return 1;
        }
        new BotCrew(BotCli.ProjectRoot).SetLeaseOff(off.Value);
        AnsiConsole.MarkupLine(off.Value
            ? "[green]✓[/] The crew runs here without a lease. [yellow]If another machine runs it too, both wake its bots for the same events.[/]"
            : "[green]✓[/] The crew is coordinated through the remote again: one machine runs it at a time.");
        return 0;
    }
}

internal static class CrewCli
{
    public static List<BotDefinition> EnabledBots() =>
        [.. BotDefinitionLoader.LoadAll(BotCli.ProjectRoot).Bots
            .Where(b => BotWaker.NotEnabledReason(b, new BotStore(BotCli.ProjectRoot, b.Name)) is null)];

    public static async Task<bool> HasRemoteAsync(CancellationToken ct) =>
        (await BotCrew.Git("git", ["remote", "get-url", BotCrew.Remote], BotCli.ProjectRoot, ct)).ExitCode == 0;

    public static string Ago(DateTimeOffset? at)
    {
        if (at is not { } t) return "at an unknown time";
        var d = DateTimeOffset.UtcNow - t;
        return d.TotalMinutes < 1 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}m ago" : d.TotalDays < 1 ? $"{(int)d.TotalHours}h ago" : $"{(int)d.TotalDays}d ago";
    }

    public static void Print(CrewStatus s)
    {
        switch (s.Standing)
        {
            case CrewStanding.Mine:
                if (s.TookOverFrom is { } from) AnsiConsole.MarkupLine($"[cyan]Took the crew over from {Markup.Escape(from)}.[/]");
                AnsiConsole.MarkupLine($"[green]●[/] The crew runs [bold]here[/] ({Markup.Escape(s.Holder ?? "this machine")}), renewed {Ago(s.RenewedAt)}.");
                AnsiConsole.MarkupLine("[dim]Other machines stand by and take over if this one stops ticking for 30 minutes.[/]");
                break;
            case CrewStanding.Theirs:
                AnsiConsole.MarkupLine($"[blue]●[/] The crew runs on [bold]{Markup.Escape(s.Holder ?? "another machine")}[/], renewed {Ago(s.RenewedAt)}.");
                AnsiConsole.MarkupLine("[dim]This machine stands by: its ticker wakes nothing, and takes over if that lease lapses. " +
                                       "Move the crew here with[/] [bold]fuseraft crew take[/][dim].[/]");
                break;
            case CrewStanding.Unavailable:
                AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(s.Problem ?? "The crew's lease couldn't be checked.")}[/]");
                AnsiConsole.MarkupLine("[dim]Nothing wakes until it can be. On a repo you can't push to, run[/] [bold]fuseraft crew lease off[/] [dim]to run the crew here without coordinating.[/]");
                break;
            default:
                if (s.LeaseOff)
                    AnsiConsole.MarkupLine("[dim]●[/] The crew runs here without a lease ([bold]fuseraft crew lease off[/]). [yellow]Another machine running it would wake the same bots.[/]");
                else if (s.Holder is not null)
                    AnsiConsole.MarkupLine($"[dim]●[/] Nobody runs the crew now: {Markup.Escape(s.Holder)}'s lease lapsed {Ago(s.ExpiresAt)}. The next tick on any machine takes it.");
                else
                    AnsiConsole.MarkupLine("[dim]●[/] Nobody runs the crew yet, or there's no origin remote to coordinate through. The first [bold]fuseraft bot tick[/] takes it.");
                break;
        }
    }
}
