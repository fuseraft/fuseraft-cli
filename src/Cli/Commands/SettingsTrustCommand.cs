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
                return ok ? WireProtocol.WriteItem(new { approved = ProjectApprovals.IsApproved(ModelHeaders.LoadProject(cwd).Headers), message })
                          : WireProtocol.WriteError(message);
            AnsiConsole.MarkupLine($"{(ok ? "[green]✓[/]" : "[red]✗[/]")} {Markup.Escape(message)}");
            return ok ? 0 : 1;
        }

        if (settings.Revoke)
            return Done(ProjectApprovals.Revoke(cwd)
                ? "This project's settings are no longer approved, and aren't used."
                : "This project's settings weren't approved here.");

        var (headers, problems) = ModelHeaders.LoadProject(cwd);
        if (!settings.Json)
            foreach (var problem in problems) AnsiConsole.MarkupLine($"[yellow]![/] {Markup.Escape(problem)}");
        if (headers.Count == 0)
            return Done($"There's nothing to approve: {ModelHeaders.ProjectFile} sets no settings here.", ok: problems.Count == 0);
        if (ProjectApprovals.IsApproved(headers))
        {
            ProjectApprovals.Approve(cwd, headers);
            return Done("This project's settings are already approved.");
        }
        if (settings.Json && !settings.Yes)
            return Done("--json needs --yes: there's no one to ask.", ok: false);

        if (!settings.Yes)
        {
            if (!Confirm(headers)) return Done("Not approved; this project's settings aren't used.", ok: false);
        }
        ProjectApprovals.Approve(cwd, headers);
        return Done("Approved. This project's settings are used until its file changes.");
    }

    /// <summary>
    /// Shows what the project's file sets and asks whether to use it, with <paramref name="ask"/> when given (the REPL's
    /// own prompt); false when no one can be asked.
    /// </summary>
    internal static bool Confirm(IReadOnlyDictionary<string, string> headers, Func<string, bool>? ask = null)
    {
        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(ModelHeaders.ProjectFile)}[/] would send these headers with every model request to your provider.endpoint:");
        foreach (var (name, value) in headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            AnsiConsole.MarkupLine($"  [bold]{Markup.Escape(name)}[/]: {Markup.Escape(value)}");
        AnsiConsole.MarkupLine("[dim]A gateway may bill, route or log by its headers. Approve only settings you'd have written yourself.[/]");
        if (Console.IsInputRedirected) return false;
        return ask is null
            ? AnsiConsole.Confirm("Use these settings in this project?", defaultValue: false)
            : ask("Use these settings in this project? (y/N): ");
    }
}
