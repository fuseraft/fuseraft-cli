using System.ComponentModel;
using Spectre.Console.Cli;
using fuseraft.Cli.Protocol;
using fuseraft.Cli.Templates;

namespace fuseraft.Cli.Commands;

public sealed class TemplatesListSettings : CommandSettings
{
    [CommandOption("--json")]
    [Description("Print the templates as one JSON object (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary>fuseraft templates list: every template init can use, and where each comes from.</summary>
public sealed class TemplatesListCommand : Command<TemplatesListSettings>
{
    public override int Execute(CommandContext context, TemplatesListSettings settings, CancellationToken cancellationToken)
    {
        var catalog = TemplateCatalog.Discover(Directory.GetCurrentDirectory());
        return settings.Json
            ? WireProtocol.WriteList(catalog.Templates.Select(WireTemplate.From))
            : TemplatesCommands.PrintTemplates(catalog);
    }
}
