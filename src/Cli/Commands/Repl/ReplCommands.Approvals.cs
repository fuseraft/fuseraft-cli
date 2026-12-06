using Spectre.Console;

namespace fuseraft.Cli.Commands.Repl;

// /approvals: the "always" and "never" answers given to HITL approvals, and forgetting them.
internal static partial class ReplCommands
{
    private static CommandResult CmdApprovals(ReplSessionContext ctx, string arg)
    {
        if (ctx.Approvals is not { } approvals)
        {
            AnsiConsole.MarkupLine("[dim]This session keeps no \"always\" or \"never\" answers.[/]");
            return CommandResult.Continue;
        }
        switch (arg)
        {
            case "":
                var summary = approvals.Describe();
                if (summary.IsEmpty)
                    AnsiConsole.MarkupLine("[dim]No \"always\" or \"never\" answers yet. Answer a HITL approval with[/] a [dim]or[/] v [dim]to stop being asked for that kind of action.[/]");
                if (summary.Programs.Count > 0)
                    AnsiConsole.MarkupLine($"Always — commands using: {Markup.Escape(string.Join(", ", summary.Programs))}");
                if (summary.Tools.Count > 0)
                    AnsiConsole.MarkupLine($"Always — tools: {Markup.Escape(string.Join(", ", summary.Tools))}");
                if (summary.DeniedPrograms.Count > 0)
                    AnsiConsole.MarkupLine($"[red]Never[/] — commands using: {Markup.Escape(string.Join(", ", summary.DeniedPrograms))}");
                if (summary.DeniedTools.Count > 0)
                    AnsiConsole.MarkupLine($"[red]Never[/] — tools: {Markup.Escape(string.Join(", ", summary.DeniedTools))}");
                if (summary.Programs.Count + summary.Tools.Count + summary.DeniedPrograms.Count + summary.DeniedTools.Count > 0)
                    AnsiConsole.MarkupLine($"[dim]Saved for this directory in {Markup.Escape(approvals.Store?.FilePath ?? "")}. \"Never\" answers hold with HITL off too.[/]");
                if (summary.Session.Count > 0)
                {
                    AnsiConsole.MarkupLine("[dim]For this session only:[/]");
                    foreach (var item in summary.Session)
                        AnsiConsole.MarkupLine($"  {Markup.Escape(item)}");
                }
                break;
            case "clear":
                approvals.Clear();
                AnsiConsole.MarkupLine("[dim]Forgot every \"always\" and \"never\" answer, saved and from this session; approvals will ask again.[/]");
                break;
            default:
                AnsiConsole.MarkupLine("[yellow]Usage:[/] /approvals, or /approvals clear");
                break;
        }
        return CommandResult.Continue;
    }
}
