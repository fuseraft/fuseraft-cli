using System.ComponentModel;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Bots;
using Spectre.Console;
using Spectre.Console.Cli;

namespace fuseraft.Cli.Commands.Bot;

public sealed class BotAuditSettings : BotNameSettings
{
    [CommandOption("--verify")]
    [Description("Check the log's hash chain instead of printing it. Exits 1 when it was edited.")]
    public bool Verify { get; set; }

    [CommandOption("--expect <HASH>")]
    [Description("With --verify: a hash printed earlier (or kept by a dashboard). The check fails unless that line is still in the log, which catches a log cut short or rewritten.")]
    public string? Expect { get; set; }

    [CommandOption("-n|--limit <N>")]
    [Description("How many lines to show, newest last. Default 50.")]
    [DefaultValue(50)]
    public int Limit { get; set; } = 50;
}

/// <summary><c>fuseraft bot audit</c>: what a bot's rules and people decided, and whether the log is intact.</summary>
public sealed class BotAuditCommand : Command<BotAuditSettings>
{
    public override int Execute(CommandContext context, BotAuditSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, settings.Json) is not var (bot, store)) return 1;

        if (settings.Verify)
        {
            var check = BotAudit.Verify(store, settings.Expect?.Trim());
            if (settings.Json)
            {
                WireProtocol.WriteItem(new WireBotAuditCheck(bot.Name, check.Intact, check.Lines, check.Head, check.Problem));
                return check.Intact ? 0 : 1;
            }
            if (check.Intact)
                AnsiConsole.MarkupLine(check.Lines == 0
                    ? $"[dim]{Markup.Escape(bot.Name)} has no audit log yet.[/]"
                    : $"[green]✓[/] {check.Lines} {(check.Lines == 1 ? "line" : "lines")}, chain intact. Head [bold]{BotAudit.Short(check.Head!)}[/] [dim](keep it somewhere else and check against it later with --expect)[/]");
            else
                AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(check.Problem!)}[/]" +
                    (check.Problem!.StartsWith("Line ", StringComparison.Ordinal) ? $" [dim]({check.Lines} {(check.Lines == 1 ? "line checks" : "lines check")} out before that)[/]" : ""));
            return check.Intact ? 0 : 1;
        }

        var entries = BotAudit.Read(store).TakeLast(Math.Max(1, settings.Limit)).ToList();
        if (settings.Json) return WireProtocol.WriteList(entries);
        if (entries.Count == 0)
        {
            AnsiConsole.MarkupLine($"[dim]{Markup.Escape(bot.Name)} has no audit log yet.[/]");
            return 0;
        }
        foreach (var e in entries)
            AnsiConsole.MarkupLine($"[dim]{e.At.ToLocalTime():MM-dd HH:mm:ss}[/] {Markup.Escape(Line(e))}");
        return 0;
    }

    /// <summary>One entry as a sentence.</summary>
    internal static string Line(BotAuditEntry e)
    {
        var what = e.Request?.Describe() ?? e.Detail ?? "";
        var rule = e.Rule is { Length: > 0 } r ? $" ({r})" : "";
        var by   = e.By is { Length: > 0 } b ? $" by {b}" : "";
        var where = e.Where is { Length: > 0 } w ? $" [{w}{(e.RunId is { } id ? $" {id}" : "")}]" : "";
        return e.Event switch
        {
            BotAuditEvents.Wake     => $"woke: {e.Detail}{where}",
            BotAuditEvents.WakeEnd  => $"wake ended: {e.Detail}{where}",
            BotAuditEvents.Enabled  => $"enabled{by}: {e.Detail}",
            BotAuditEvents.Answered => $"answered{by}: {e.Detail}",
            _                       => $"{e.Event} {what}{rule}{by}{where}",
        };
    }
}

/// <summary>The result of <c>bot audit --verify --json</c>.</summary>
public sealed record WireBotAuditCheck(string Bot, bool Intact, int Lines, string? Head, string? Problem);
