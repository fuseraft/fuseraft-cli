using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace fuseraft.Cli.Completion;

public sealed class CompletionSettings : CommandSettings
{
    [CommandArgument(0, "<SHELL>")]
    [Description("bash, zsh, fish or powershell")]
    public string Shell { get; set; } = "";
}

/// <summary>Prints the tab-completion script for a shell.</summary>
public sealed class CompletionCommand : Command<CompletionSettings>
{
    public override int Execute(CommandContext context, CompletionSettings settings, CancellationToken cancellationToken)
    {
        if (ShellCompletion.Script(settings.Shell.Trim().ToLowerInvariant()) is not { } script)
        {
            AnsiConsole.MarkupLine($"[red]Error:[/] no completion for '{Markup.Escape(settings.Shell)}'. Pick one of: {string.Join(", ", ShellCompletion.Shells)}.");
            return 2;
        }
        Console.Out.Write(script.ReplaceLineEndings("\n") + "\n");
        return 0;
    }
}
