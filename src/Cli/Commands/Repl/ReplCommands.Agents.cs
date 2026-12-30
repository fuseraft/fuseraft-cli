using Spectre.Console;

namespace fuseraft.Cli.Commands.Repl;

internal static partial class ReplCommands
{
    // -------------------------------------------------------------------------
    // /explore
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdExploreAsync(
        ReplSessionContext ctx, string arg, CancellationToken cancellationToken)
    {
        if (ctx.Subagent is null)
        {
            AnsiConsole.MarkupLine("[dim]Subagent not available (started with --no-tools).[/]");
            return CommandResult.Continue;
        }
        if (string.IsNullOrWhiteSpace(arg))
        {
            AnsiConsole.MarkupLine("[yellow]Usage: /explore <query>[/]");
            return CommandResult.Continue;
        }

        var view = new SubagentReport(ctx.JsonMode, "exploring…", "[dim]assistant:[/]");

        try
        {
            var (report, inputTok, outputTok) = await ctx.Subagent.ExploreStreamingAsync(arg,
                chunk => view.ChunkAsync(chunk, cancellationToken),
                cancellationToken: cancellationToken);
            ctx.CumulativeInputTokens  += inputTok  ?? 0;
            ctx.Hooks?.SubagentStopped("/explore", arg, report);
            ctx.CumulativeOutputTokens += outputTok ?? 0;

            if (await view.EndAsync()) { if (!ctx.JsonMode) AnsiConsole.WriteLine(); }
            else AnsiConsole.MarkupLine("[dim](no output)[/]");
            await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/explore", query = arg });
        }
        catch (OperationCanceledException)
        {
            await view.EndAsync();
            AnsiConsole.MarkupLine("[dim](cancelled)[/]");
        }
        catch (Exception ex)
        {
            await view.EndAsync();
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
        }

        if (!ctx.JsonMode) AnsiConsole.WriteLine();
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /delegate
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdDelegateAsync(
        ReplSessionContext ctx, string arg, CancellationToken cancellationToken)
    {
        if (ctx.Subagent is null)
        {
            AnsiConsole.MarkupLine("[dim]Subagent not available (started with --no-tools).[/]");
            return CommandResult.Continue;
        }
        if (string.IsNullOrWhiteSpace(arg))
        {
            AnsiConsole.MarkupLine("[yellow]Usage: /delegate <task>[/]");
            return CommandResult.Continue;
        }
        if (arg.TrimStart().StartsWith("--background", StringComparison.Ordinal))
            return CmdDelegateBackground(ctx, arg.TrimStart()["--background".Length..]);

        var view = new SubagentReport(ctx.JsonMode, "delegating…", "[dim]assistant:[/]");

        try
        {
            var (report, inputTok, outputTok) = await ctx.Subagent.DelegateStreamingAsync(arg,
                chunk => view.ChunkAsync(chunk, cancellationToken),
                cancellationToken: cancellationToken);
            ctx.CumulativeInputTokens  += inputTok  ?? 0;
            ctx.Hooks?.SubagentStopped("/delegate", arg, report);
            ctx.CumulativeOutputTokens += outputTok ?? 0;

            if (await view.EndAsync()) { if (!ctx.JsonMode) AnsiConsole.WriteLine(); }
            else AnsiConsole.MarkupLine("[dim](no output)[/]");
            await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/delegate", task = arg });
        }
        catch (OperationCanceledException)
        {
            await view.EndAsync();
            AnsiConsole.MarkupLine("[dim](cancelled)[/]");
        }
        catch (Exception ex)
        {
            await view.EndAsync();
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
        }

        if (!ctx.JsonMode) AnsiConsole.WriteLine();
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /locate
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdLocateAsync(
        ReplSessionContext ctx, string arg, CancellationToken cancellationToken)
    {
        if (ctx.Subagent is null)
        {
            AnsiConsole.MarkupLine("[dim]Subagent not available (started with --no-tools).[/]");
            return CommandResult.Continue;
        }
        if (string.IsNullOrWhiteSpace(arg))
        {
            AnsiConsole.MarkupLine("[yellow]Usage: /locate <symbol>[/]");
            return CommandResult.Continue;
        }

        var view = new SubagentReport(ctx.JsonMode, "locating…", null);

        try
        {
            var (report, inputTok, outputTok) = await ctx.Subagent.LocateStreamingAsync(arg,
                chunk => view.ChunkAsync(chunk, cancellationToken),
                cancellationToken: cancellationToken);
            ctx.CumulativeInputTokens  += inputTok  ?? 0;
            ctx.Hooks?.SubagentStopped("/locate", arg, report);
            ctx.CumulativeOutputTokens += outputTok ?? 0;

            if (await view.EndAsync()) { if (!ctx.JsonMode) AnsiConsole.WriteLine(); }
            else AnsiConsole.MarkupLine("[dim](not found)[/]");
            await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/locate", target = arg });
        }
        catch (OperationCanceledException)
        {
            await view.EndAsync();
            AnsiConsole.MarkupLine("[dim](cancelled)[/]");
        }
        catch (Exception ex)
        {
            await view.EndAsync();
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
        }

        if (!ctx.JsonMode) AnsiConsole.WriteLine();
        return CommandResult.Continue;
    }
}
