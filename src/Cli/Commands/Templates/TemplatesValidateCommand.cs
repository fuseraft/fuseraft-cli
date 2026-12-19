using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Templates;

namespace fuseraft.Cli.Commands;

public sealed class TemplatesValidateSettings : CommandSettings
{
    [CommandArgument(0, "[template]")]
    [Description("A template name, or the path to a template folder or team file (default: the current folder).")]
    public string Template { get; set; } = ".";
}

/// <summary>fuseraft templates validate: proves a template renders into a team that loads, without writing anything.</summary>
public sealed class TemplatesValidateCommand : Command<TemplatesValidateSettings>
{
    public override int Execute(CommandContext context, TemplatesValidateSettings settings, CancellationToken cancellationToken)
    {
        TeamTemplate template;
        try { template = TemplateCatalog.Discover(Directory.GetCurrentDirectory()).Resolve(settings.Template); }
        catch (TemplateException ex)
        {
            AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        AnsiConsole.MarkupLine($"Checking [bold]{Markup.Escape(template.Name)}[/] [dim]({Markup.Escape(template.Location)})[/]...");
        var issues = TemplatesCommands.Check(template);
        TemplatesCommands.PrintIssues(issues);

        if (issues.Any(i => i.Level == "error")) return 1;
        var files = template.Files.Count == 1 ? "1 file" : $"{template.Files.Count} files";
        AnsiConsole.MarkupLine(issues.Count == 0
            ? $"[green]✓[/] Valid: {files}, {template.Variables.Count} variable(s) of its own."
            : $"[green]✓[/] Valid, with {issues.Count} warning(s).");
        return 0;
    }
}
