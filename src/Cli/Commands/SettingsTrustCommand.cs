using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Protocol;
using fuseraft.Infrastructure;

namespace fuseraft.Cli.Commands;

public sealed class SettingsTrustSettings : CommandSettings
{
    [CommandOption("--yes")]
    [Description("Approve without asking.")]
    public bool Yes { get; set; }

    [CommandOption("--revoke")]
    [Description("Withdraw this project's approval: its settings stop being used.")]
    public bool Revoke { get; set; }

    [CommandOption("--json")]
    [Description("Print the result, or the error, as one JSON object on stdout. Needs --yes or --revoke.")]
    public bool Json { get; set; }
}

/// <summary>
/// Shows what this project's <c>.fuseraft/settings.json</c> would change and approves it as it is now. A project file
/// can come with a clone, so its settings aren't used until you do, and stop being used when it changes.
/// </summary>
public sealed class SettingsTrustCommand : Command<SettingsTrustSettings>
{
    public override int Execute(CommandContext context, SettingsTrustSettings settings, CancellationToken cancellationToken)
    {
        var cwd = Directory.GetCurrentDirectory();
        int Done(string message, bool ok = true)
        {
            if (settings.Json)
                return ok ? WireProtocol.WriteItem(new { approved = ProjectSettings.Session(cwd).Approved, message })
                          : WireProtocol.WriteError(message);
            AnsiConsole.MarkupLine($"{(ok ? "[green]✓[/]" : "[red]✗[/]")} {Markup.Escape(message)}");
            return ok ? 0 : 1;
        }

        if (settings.Revoke)
            return Done(ProjectApprovals.Revoke(cwd)
                ? "This project's settings are no longer approved, and aren't used."
                : "This project's settings weren't approved here.");

        var (project, problems) = ProjectSettings.Load(cwd);
        if (!settings.Json)
            foreach (var problem in problems) AnsiConsole.MarkupLine($"[yellow]![/] {Markup.Escape(problem)}");
        if (!project.NeedsApproval)
            return Done(project.IsEmpty
                ? $"There's nothing to approve: {ProjectSettings.FileName} sets no settings here."
                : "There's nothing to approve: this project's settings only restrict what a chat can do, and always apply.",
                ok: problems.Count == 0);
        if (ProjectApprovals.IsApproved(project))
        {
            ProjectApprovals.Approve(cwd, project);
            return Done("This project's settings are already approved.");
        }
        if (settings.Json && !settings.Yes)
            return Done("--json needs --yes: there's no one to ask.", ok: false);

        if (!settings.Yes && !Confirm(project))
            return Done("Not approved; this project's settings aren't used.", ok: false);
        ProjectApprovals.Approve(cwd, project);
        return Done("Approved. This project's settings are used until its file changes.");
    }

    /// <summary>
    /// Shows what the project's file sets and asks whether to use it, with <paramref name="ask"/> when given (the REPL's
    /// own prompt); false when no one can be asked.
    /// </summary>
    internal static bool Confirm(ProjectSettings project, Func<string, bool>? ask = null)
    {
        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(ProjectSettings.FileName)}[/] would change these settings here:");
        foreach (var line in project.ApprovalLines()) AnsiConsole.MarkupLine($"  {Markup.Escape(line)}");
        if (project.Headers.Count > 0)
            AnsiConsole.MarkupLine("[dim]Headers go with every model request to your provider.endpoint, and a gateway may bill, route or log by them.[/]");
        if (project.ModelId is not null || project.SubagentModel is not null || project.MemoryModel is not null)
            AnsiConsole.MarkupLine("[dim]Models run on your provider, with your key; --model still picks the chat's.[/]");
        if (project.ApprovalPolicy is { } policy && !ProjectSettings.IsOff(policy))
            AnsiConsole.MarkupLine("[yellow]The approval policy lets tool calls it allows run without asking you.[/]");
        if (project.McpServers.Count > 0)
            AnsiConsole.MarkupLine("[yellow]An MCP server runs that command on your machine, as you, or sends your chats' tool calls to that URL. Approve only ones you know.[/]");
        if (project.Plugins.Count > 0)
            AnsiConsole.MarkupLine("[dim]Plugins give the model more tools, such as HTTP requests or deleting files.[/]");
        if (!project.DenyCredentialFiles)
            AnsiConsole.MarkupLine("[yellow]Chats here could read credential files: SSH private keys, .aws/credentials, .netrc, .pgpass, .git-credentials. .env stays blocked.[/]");
        if (project.RestrictionLines().ToList() is { Count: > 0 } restrictions)
            AnsiConsole.MarkupLine($"[dim]It also restricts chats, which applies either way: {Markup.Escape(string.Join("; ", restrictions))}.[/]");
        AnsiConsole.MarkupLine("[dim]Approve only settings you'd have written yourself.[/]");
        if (Console.IsInputRedirected) return false;
        return ask is null
            ? AnsiConsole.Confirm("Use these settings in this project?", defaultValue: false)
            : ask("Use these settings in this project? (y/N): ");
    }
}
