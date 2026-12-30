using Spectre.Console;
using fuseraft.Core.Commands;

namespace fuseraft.Cli.Commands.Repl;

internal static partial class ReplCommands
{
    // One REPL runs per process, so the loaded commands are kept where completion and /help can reach them.
    private static volatile CustomCommandLoadResult _custom = new([], []);

    /// <summary>The user's own commands, as last loaded.</summary>
    internal static IReadOnlyList<CustomCommand> CustomCommands => _custom.Commands;

    /// <summary>What went wrong loading them: names taken by built-ins, shadowed files, bad frontmatter.</summary>
    internal static IReadOnlyList<string> CustomCommandProblems => _custom.Problems;

    internal static readonly HashSet<string> BuiltInNames =
        new(ReplLineReader.SlashCommands.Select(c => c[1..]).Append("quit"), StringComparer.OrdinalIgnoreCase);

    /// <summary>Every command name to complete: the built-ins, then the user's.</summary>
    internal static IEnumerable<string> AllCommandNames =>
        ReplLineReader.SlashCommands.Concat(CustomCommands.Select(c => "/" + c.Name));

    /// <summary>Reads the command files again, so one added mid-chat works at once.</summary>
    internal static CustomCommandLoadResult LoadCustomCommands(string cwd) =>
        _custom = CustomCommandLoader.Load(CustomCommandLoader.DefaultSearchDirs(cwd), BuiltInNames);

    /// <summary>Sends the prompt of the user's command <paramref name="command"/>, or null when there's no such command.</summary>
    private static CommandResult? TryCustomCommand(ReplSessionContext ctx, string command, string arg)
    {
        var name  = command.TrimStart('/');
        var found = LoadCustomCommands(ctx.Cwd).Commands
            .FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (found is null) return null;
        if (!ctx.JsonMode)
            AnsiConsole.MarkupLine($"[dim]/{Markup.Escape(found.Name)} ({found.Scope}: {Markup.Escape(found.SourcePath)})[/]");
        return CommandResult.Send(found.Expand(arg));
    }

    private static HelpSection? CustomHelpSection() =>
        CustomCommands.Count == 0 ? null : new HelpSection("Your commands", "yours", [.. CustomCommands.Select(c => new HelpEntry(
            string.IsNullOrWhiteSpace(c.ArgumentHint) ? "/" + c.Name : $"/{c.Name} {c.ArgumentHint}",
            $"{c.Description} ({c.Scope})"))]);
}
