using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Cli.Help;
using Spectre.Console.Rendering;

namespace fuseraft.Cli;

/// <summary><c>fuseraft --help</c> with its commands grouped by what they're for, instead of one list of thirty; a command's own help is unchanged.</summary>
internal sealed class GroupedHelpProvider(ICommandAppSettings settings) : HelpProvider(settings)
{
    internal static readonly (string Title, string? Note, string[] Commands)[] Groups =
    [
        ("Chat", null, ["repl", "exec", "sessions", "models", "memory", "skills", "extensions"]),
        ("Teams of agents", null, ["init", "run", "validate", "config", "templates", "context", "eval", "schema"]),
        ("Running unattended",
            "A bot works toward a goal on its own; the crew decides which machine runs a project's bots; work shows what they're doing and what waits on you.",
            ["serve", "attach", "bot", "crew", "work", "schedule", "objective"]),
        ("Editors and other agents", null, ["acp", "govern"]),
        ("Setup", null, ["settings", "doctor", "plugins", "log", "policy", "completion", "update", "uninstall"]),
    ];

    private readonly Style _header = settings.HelpProviderStyles?.Commands?.Header ?? new Style(Color.Yellow, decoration: Decoration.Bold);
    private readonly Style _name   = settings.HelpProviderStyles?.Commands?.ChildCommand ?? Style.Plain;

    public override IEnumerable<IRenderable> GetCommands(ICommandModel model, ICommandInfo? command)
    {
        if (command is { IsDefaultCommand: false }) return base.GetCommands(model, command);

        var visible = model.Commands.Where(c => !c.IsHidden && !c.IsDefaultCommand).ToList();
        var placed  = Groups.SelectMany(g => g.Commands).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups  = Groups.Select(g => (g.Title, g.Note, Commands: g.Commands.Select(n => visible.FirstOrDefault(c => c.Name == n)).OfType<ICommandInfo>().ToList()))
            .Append(("Other", null, visible.Where(c => !placed.Contains(c.Name)).ToList()))
            .Where(g => g.Commands.Count > 0);

        var width  = visible.Max(c => Usage(c).Length);
        var output = new List<IRenderable> { new Text(Environment.NewLine), new Markup("COMMANDS:", _header) };
        foreach (var (title, note, commands) in groups)
        {
            output.Add(new Padder(new Markup(Markup.Escape(title), new Style(decoration: Decoration.Bold)), new Padding(2, 1, 0, 0)));
            if (note is not null) output.Add(new Padder(new Markup($"[dim]{Markup.Escape(note)}[/]"), new Padding(4, 0, 0, 0)));
            var grid = new Grid();
            grid.AddColumn(new GridColumn { Padding = new Padding(4, 0, 4, 0), NoWrap = true, Width = width });
            grid.AddColumn(new GridColumn { Padding = new Padding(0) });
            foreach (var c in commands)
                grid.AddRow(new Markup(Markup.Escape(Usage(c)), _name), new Markup(Markup.Escape(Describe(c))));
            output.Add(grid);
        }
        return output;
    }

    private string Describe(ICommandInfo command) =>
        TrimTrailingPeriod ? (command.Description ?? "").TrimEnd('.') : command.Description ?? "";

    private static string Usage(ICommandInfo command) =>
        string.Join(' ', command.Parameters.OfType<ICommandArgument>().Where(a => a.IsRequired)
            .Select(a => $"<{a.Value}>").Prepend(command.Name));
}
