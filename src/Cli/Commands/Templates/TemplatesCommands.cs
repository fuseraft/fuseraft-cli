using Spectre.Console;
using fuseraft.Cli.Team;
using fuseraft.Cli.Templates;

namespace fuseraft.Cli.Commands;

/// <summary>What <c>fuseraft templates</c> and <c>fuseraft init --list-templates</c> share: the listing and the template check.</summary>
internal static class TemplatesCommands
{
    public static int PrintTemplates(TemplateCatalog catalog)
    {
        var table = new Table().Border(TableBorder.Simple)
            .AddColumn("[bold]Template[/]").AddColumn("[bold]Name[/]").AddColumn("[bold]Source[/]").AddColumn("[bold]Description[/]");
        foreach (var t in catalog.Templates)
        {
            var vars = t.Variables.Count == 0 ? "" :
                $"\n[dim]--var {Markup.Escape(string.Join(", ", t.Variables.Select(v => v.Required ? v.Name + " (required)" : v.Name)))}[/]";
            table.AddRow(Markup.Escape(t.Name), Markup.Escape(t.Title), t.SourceLabel, Markup.Escape(t.Description) + vars);
        }
        AnsiConsole.Write(table);

        foreach (var (hidden, by) in catalog.Shadowed)
            AnsiConsole.MarkupLine($"[dim]The {hidden.SourceLabel} '{Markup.Escape(hidden.Name)}' ({Markup.Escape(hidden.Location)}) is hidden by the {by.SourceLabel} one.[/]");
        foreach (var problem in catalog.Problems)
            AnsiConsole.MarkupLine($"[yellow]![/] {Markup.Escape(problem)}");

        AnsiConsole.MarkupLine("[dim]Use one with: fuseraft init --template <name>. Write your own: see docs/templates.md.[/]");
        return 0;
    }

    /// <summary>
    /// Renders <paramref name="template"/> the ways <c>fuseraft init</c> can (with and without an endpoint),
    /// compiles the result, and lints it. Errors mean init would fail; warnings mean the team would
    /// misbehave at run time.
    /// </summary>
    public static List<(string Level, string Message)> Check(TeamTemplate template)
    {
        var issues = new List<(string, string)>();
        var given  = template.Variables.Where(v => v.Required).ToDictionary(v => v.Name, _ => "example");
        var output = Path.Combine(Path.GetTempPath(), "fuseraft-template-check", "team.yaml");

        Scaffold? scaffold = null;
        foreach (var endpoint in new[] { null, "https://example.com/v1" })
        {
            try
            {
                var values = TemplateScaffolder.ResolveValues(template, "example-model", endpoint, "example", given);
                scaffold = TemplateScaffolder.Render(template, values, output);
            }
            catch (TemplateException ex)
            {
                issues.Add(("error", endpoint is null ? ex.Message : $"With an endpoint set: {ex.Message}"));
                return issues;
            }
        }

        foreach (var warning in TeamLint.MissingRoutes(scaffold!.Config))
            issues.Add(("warning", warning));

        var used = template.Files.SelectMany(f => TemplateRenderer.NamesUsed(f.Content)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var v in template.Variables.Where(v => !used.Contains(v.Name)))
            issues.Add(("warning", $"Variable '{v.Name}' is declared but no file uses {{{{{v.Name}}}}}."));
        if (!used.Contains("model"))
            issues.Add(("warning", "No file uses {{model}}, so --model and the detected model are ignored and every team made from it runs on the model it names."));

        return issues;
    }

    public static void PrintIssues(IEnumerable<(string Level, string Message)> issues)
    {
        foreach (var (level, message) in issues)
            AnsiConsole.MarkupLine(level == "error"
                ? $"[red]✗[/] {Markup.Escape(message)}"
                : $"[yellow]![/] {Markup.Escape(message)}");
    }
}
