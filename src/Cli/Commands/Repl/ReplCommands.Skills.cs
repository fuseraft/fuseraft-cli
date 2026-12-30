using Microsoft.Agents.AI;
using Spectre.Console;

namespace fuseraft.Cli.Commands.Repl;

internal static partial class ReplCommands
{
    // -------------------------------------------------------------------------
    // /skills
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdSkillsAsync(ReplSessionContext ctx, string arg, CancellationToken cancellationToken)
    {
        if (ctx.SkillLibrary is not { } library)
        {
            AnsiConsole.MarkupLine("[dim]Skills are off: tools are off for this chat (--no-tools).[/]");
            return CommandResult.Continue;
        }

        var reload = arg.Trim();
        if (reload.Length > 0 && !reload.Equals("reload", StringComparison.OrdinalIgnoreCase))
        {
            AnsiConsole.MarkupLine("[yellow]Usage:[/] /skills [dim]or[/] /skills reload");
            return CommandResult.Continue;
        }

        await ctx.RefreshSkillsAsync(cancellationToken, force: reload.Length > 0);
        var changes = library.TakeUserChanges();
        if (changes.Any)
            AnsiConsole.MarkupLine($"[dim]{Markup.Escape(ReplSkillLibrary.UserLine(changes))}[/]");
        else if (reload.Length > 0)
            AnsiConsole.MarkupLine("[dim]Scanned the skill folders: nothing changed.[/]");

        if (ctx.Skills.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No skills. Install one with[/] fuseraft skills add <folder or git URL>[dim], or put a folder with a SKILL.md in ~/.fuseraft/skills.[/]");
            AnsiConsole.MarkupLine("[dim]To start from fuseraft's own:[/] !fuseraft skills add https://github.com/fuseraft/skills.git --path commit[dim], then[/] $commit");
            return CommandResult.Continue;
        }

        AnsiConsole.MarkupLine($"[bold]Skills[/] [dim]({ctx.Skills.Count}) · run one with $name, or the model loads it when a task fits[/]");
        foreach (var skill in ctx.Skills.OrderBy(s => s.Frontmatter.Name, StringComparer.Ordinal))
        {
            var where = skill is AgentFileSkill file && IsUnder(file.Path, ctx.Cwd) ? "  [dim](this project)[/]" : string.Empty;
            var hint = ReplSkillHints.For(skill) is { } h ? $" [dim]{Markup.Escape(h)}[/]" : string.Empty;
            AnsiConsole.MarkupLine($"  [bold]{Markup.Escape(skill.Frontmatter.Name)}[/]{hint}  {Markup.Escape(Shorten(skill.Frontmatter.Description ?? string.Empty, 90))}{where}");
        }
        return CommandResult.Continue;
    }

    private static bool IsUnder(string path, string dir) =>
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar,
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
}
