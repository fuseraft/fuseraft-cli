using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Core;
using fuseraft.Cli.Templates;

namespace fuseraft.Cli.Commands;

public sealed class TemplatesRemoveSettings : CommandSettings
{
    [CommandArgument(0, "<name>")]
    [Description("The installed template to remove.")]
    public string Name { get; set; } = string.Empty;

    [CommandOption("--project")]
    [Description("Remove it from this project's .fuseraft/templates/ instead of ~/.fuseraft/templates/.")]
    public bool Project { get; set; }
}

/// <summary>fuseraft templates remove: deletes an installed template. Built-ins can't be removed.</summary>
public sealed class TemplatesRemoveCommand : Command<TemplatesRemoveSettings>
{
    public override int Execute(CommandContext context, TemplatesRemoveSettings settings, CancellationToken cancellationToken)
    {
        var root = settings.Project
            ? Path.Combine(Directory.GetCurrentDirectory(), FuseraftPaths.LocalTemplates)
            : FuseraftPaths.GlobalTemplates;
        var where = settings.Project ? "this project's templates" : "your templates";

        var dir = Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).FirstOrDefault(d => NameOf(d).Equals(settings.Name, StringComparison.OrdinalIgnoreCase))
            : null;
        if (dir is null)
        {
            var other = TemplateCatalog.Discover(Directory.GetCurrentDirectory()).Find(settings.Name);
            AnsiConsole.MarkupLine(other?.Source switch
            {
                TemplateSource.Project => $"[red]✗[/] '{Markup.Escape(settings.Name)}' is one of this project's templates; remove it with --project.",
                TemplateSource.User    => $"[red]✗[/] '{Markup.Escape(settings.Name)}' is one of your templates, not this project's; remove it without --project.",
                TemplateSource.Builtin => $"[red]✗[/] '{Markup.Escape(settings.Name)}' is built in; it can't be removed. Only templates you added can.",
                _                      => $"[red]✗[/] No template named '{Markup.Escape(settings.Name)}' in {where} ({Markup.Escape(root)}).",
            });
            return 1;
        }

        Directory.Delete(dir, recursive: true);
        AnsiConsole.MarkupLine($"[green]✓[/] Removed [bold]{Markup.Escape(settings.Name)}[/] ({Markup.Escape(dir)})");
        return 0;
    }

    // A template's name is its manifest's, which may differ from its folder's; a broken one still goes by its folder.
    private static string NameOf(string dir)
    {
        try { return TemplateLoader.FromDirectory(dir, TemplateSource.User).Name; }
        catch (TemplateException) { return Path.GetFileName(dir); }
    }
}
