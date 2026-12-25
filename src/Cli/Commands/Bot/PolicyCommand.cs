using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Protocol;
using fuseraft.Cli.Team;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Commands.Bot;

public sealed class PolicySettings : CommandSettings
{
    [CommandOption("--json")]
    [Description("Print JSON to stdout (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary><c>fuseraft policy</c>: the organization policy in force, and which of this project's team files break it.</summary>
public sealed class PolicyCommand : Command<PolicySettings>
{
    public override int Execute(CommandContext context, PolicySettings s, CancellationToken cancellationToken)
    {
        var path = OrgPolicy.DefaultPath;
        OrgPolicy? policy;
        try { policy = OrgPolicy.Current(); }
        catch (InvalidOperationException ex)
        {
            if (s.Json) return WireProtocol.WriteError(ex.Message);
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        var broken = policy is null ? [] : Teams().Select(Check).OfType<string>().ToList();
        if (s.Json)
            return WireProtocol.WriteItem(new
            {
                path, present = policy is not null,
                deny = policy?.Deny ?? [], ask = policy?.Ask ?? [], approvers = policy?.Approvers ?? new Dictionary<string, IReadOnlyList<string>>(),
                allowAnyShell = policy?.AllowAnyShell ?? true, budget = policy?.Budget, endRequires = policy?.EndRequires ?? [], broken,
            });

        if (policy is null)
        {
            AnsiConsole.MarkupLine($"[dim]No organization policy: {Markup.Escape(path)} doesn't exist. Bots and teams follow their own files.[/]");
            return 0;
        }
        AnsiConsole.MarkupLine($"[bold]Organization policy[/] [dim]{Markup.Escape(path)}[/]");
        foreach (var line in policy.Describe()) AnsiConsole.MarkupLine($"  {Markup.Escape(line)}");
        foreach (var b in broken) AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(b)}[/]");
        return broken.Count > 0 ? 1 : 0;
    }

    private static IEnumerable<string> Teams()
    {
        var dir = Path.Combine(BotCli.ProjectRoot, ".fuseraft", "config");
        return Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir).Where(f => f.EndsWith(".yaml") || f.EndsWith(".yml") || f.EndsWith(".json")).Order()
            : [];
    }

    private static string? Check(string file)
    {
        try
        {
            TeamCompiler.Compile(TeamConfigLoader.Load(file));
            return null;
        }
        catch (TeamConfigException ex) when (ex.Message.Contains("organization policy"))
        {
            return $"{Path.GetRelativePath(BotCli.ProjectRoot, file)}: {ex.Message}";
        }
        catch (Exception) { return null; }
    }
}
