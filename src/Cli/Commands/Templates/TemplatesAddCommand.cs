using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Core;
using fuseraft.Cli.Templates;

namespace fuseraft.Cli.Commands;

public sealed class TemplatesAddSettings : CommandSettings
{
    [CommandArgument(0, "<path>")]
    [Description("The template folder to install (it holds template.yaml or team.yaml).")]
    public string Path { get; set; } = string.Empty;

    [CommandOption("--project")]
    [Description("Install into this project's .fuseraft/templates/, to share it through the repo, instead of ~/.fuseraft/templates/.")]
    public bool Project { get; set; }

    [CommandOption("-f|--force")]
    [Description("Replace an installed template of the same name.")]
    public bool Force { get; set; }
}

/// <summary>fuseraft templates add: checks a template folder, then installs a copy where init finds it by name.</summary>
public sealed class TemplatesAddCommand : Command<TemplatesAddSettings>
{
    public override int Execute(CommandContext context, TemplatesAddSettings settings, CancellationToken cancellationToken)
    {
        var source = System.IO.Path.TrimEndingDirectorySeparator(FuseraftPaths.ExpandPath(settings.Path));
        if (!Directory.Exists(source))
        {
            AnsiConsole.MarkupLine(File.Exists(source)
                ? "[red]✗[/] templates add installs a template folder. To use a lone team file, pass it to [bold]fuseraft init --template <file>[/]."
                : $"[red]✗[/] Folder not found: {Markup.Escape(settings.Path)}");
            return 1;
        }

        TeamTemplate template;
        try { template = TemplateLoader.FromDirectory(source, TemplateSource.Path); }
        catch (TemplateException ex)
        {
            AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        var issues = TemplatesCommands.Check(template);
        TemplatesCommands.PrintIssues(issues);
        if (issues.Any(i => i.Level == "error"))
        {
            AnsiConsole.MarkupLine("[red]Not installed.[/] Fix the errors above, then run this again.");
            return 1;
        }

        var root = settings.Project
            ? System.IO.Path.Combine(Directory.GetCurrentDirectory(), FuseraftPaths.LocalTemplates)
            : FuseraftPaths.GlobalTemplates;
        var dest = System.IO.Path.Combine(root, template.Name);
        if (System.IO.Path.GetFullPath(dest) == source)
        {
            AnsiConsole.MarkupLine($"[green]✓[/] '{Markup.Escape(template.Name)}' is already installed here.");
            return 0;
        }
        if (Directory.Exists(dest) && !settings.Force)
        {
            AnsiConsole.MarkupLine($"[red]✗[/] A template named '{Markup.Escape(template.Name)}' is already installed at {Markup.Escape(dest)}. Pass --force to replace it.");
            return 1;
        }

        DirectoryMirror.Mirror(source, dest);

        AnsiConsole.MarkupLine($"[green]✓[/] Installed [bold]{Markup.Escape(template.Name)}[/] → {Markup.Escape(dest)}");
        if (TemplateCatalog.BuiltinOrder.Contains(template.Name))
            AnsiConsole.MarkupLine($"[dim]It replaces the built-in '{Markup.Escape(template.Name)}' for {(settings.Project ? "this project" : "you")}; remove it to get the built-in back.[/]");
        AnsiConsole.MarkupLine($"[dim]Use it with: fuseraft init --template {Markup.Escape(template.Name)}[/]");
        return 0;
    }
}
