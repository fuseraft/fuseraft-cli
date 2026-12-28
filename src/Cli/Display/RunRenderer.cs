using System.Reflection;
using Spectre.Console;
using Spectre.Console.Rendering;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Orchestration;
using fuseraft.Infrastructure.Chat;

namespace fuseraft.Cli.Display;

/// <summary>The terminal output of <c>fuseraft run</c>: a flat transcript of turns, handoffs and gates, in the REPL's style.</summary>
public static class RunRenderer
{
    /// <summary>Tool calls listed under a turn before the rest are counted; <c>--tools</c> lists them all.</summary>
    internal const int ToolLines = 6;

    /// <summary>Task lines shown before the rest are counted; context files make a task long.</summary>
    internal const int TaskLines = 6;

    public static void RenderHeader(OrchestrationConfig config, string sessionId, string cwd, bool resumed)
    {
        foreach (var line in HeaderLines(config, sessionId, cwd, resumed, Version()))
            AnsiConsole.MarkupLine(line);
        AnsiConsole.WriteLine();
    }

    internal static IEnumerable<string> HeaderLines(OrchestrationConfig config, string sessionId, string cwd, bool resumed, string version)
    {
        var name   = string.IsNullOrWhiteSpace(config.Name) ? "team" : config.Name;
        var agents = string.Join(" · ", config.Agents.Select(a => $"[{MessageRenderer.GetColor(a.Name).ToMarkup()}]{Markup.Escape(a.Name)}[/]"));
        var models = config.Agents.Select(a => config.Models.TryGetValue(a.Model.ModelId, out var alias) ? alias.ModelId : a.Model.ModelId).Where(m => !string.IsNullOrWhiteSpace(m))
                                  .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var limits = new List<string>();
        if (config.MaxTurns > 0) limits.Add($"max {config.MaxTurns} turns");
        if (config.MaxTotalTokens is { } budget) limits.Add($"{Tokens(budget)} token budget");

        yield return $"[bold]◆ {Markup.Escape(name)}[/]  [dim]fuseraft run v{Markup.Escape(version)}{(resumed ? " · resumed" : "")}[/]";
        yield return $"  {agents}";
        var facts = new List<string>();
        if (models.Count > 0) facts.Add(Markup.Escape(string.Join(", ", models)));
        facts.AddRange(limits);
        facts.Add($"session {Markup.Escape(sessionId)}");
        yield return $"  [dim]{string.Join(" · ", facts)}[/]";
        yield return $"  [dim]{Markup.Escape(DisplayPath.Home(cwd))}[/]";
    }

    public static void RenderTask(string task)
    {
        foreach (var line in TaskLinesFor(task)) AnsiConsole.MarkupLine(line);
        AnsiConsole.WriteLine();
    }

    internal static IEnumerable<string> TaskLinesFor(string task)
    {
        var lines = task.Trim().Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < Math.Min(lines.Length, TaskLines); i++)
            yield return (i == 0 ? "[bold]Task[/]  " : "      ") + Markup.Escape(lines[i]);
        if (lines.Length > TaskLines)
            yield return $"      [dim]… {lines.Length - TaskLines} more lines[/]";
    }

    public static void RenderTurn(AgentMessage message, TimeSpan elapsed, bool allTools, IReadOnlyCollection<string>? routes = null)
    {
        var color = MessageRenderer.GetColor(message.AgentName);
        AnsiConsole.MarkupLine(TurnHeader(message, elapsed, color));
        var content = fuseraft.Orchestration.RouteLine.Hide(message.Content ?? "", routes ?? []);
        if (!string.IsNullOrWhiteSpace(content))
            AnsiConsole.Write(new Padder(MarkdownRenderer.Render(content.Trim()), new Padding(2, 0, 0, 0)));
        foreach (var line in ToolLinesFor(message.ToolCalls, allTools, Directory.GetCurrentDirectory()))
            AnsiConsole.MarkupLine(line);
    }

    internal static string TurnHeader(AgentMessage message, TimeSpan elapsed, Color color)
    {
        var facts = new List<string> { $"turn {message.TurnIndex + 1}" };
        if (elapsed.TotalSeconds > 0.5) facts.Add(Duration(elapsed));
        if (message.Usage is { } u) facts.Add($"{Tokens(u.InputTokens + u.OutputTokens)} tokens");
        return $"[{color.ToMarkup()}]●[/] [bold {color.ToMarkup()}]{Markup.Escape(message.AgentName)}[/]  [dim]{string.Join(" · ", facts)}[/]";
    }

    internal static IEnumerable<string> ToolLinesFor(IReadOnlyList<ToolCallRecord>? all0, bool all, string cwd)
    {
        // A handoff shows as the route line under the turn.
        var calls = all0?.Where(c => c.Name != "handoff").ToList();
        if (calls is not { Count: > 0 }) yield break;
        var shown = all ? calls.Count : Math.Min(calls.Count, ToolLines);
        var width = calls.Take(shown).Max(c => c.Name.Length);
        foreach (var call in calls.Take(shown))
        {
            var icon = call.Succeeded ? "[green]✓[/]" : "[red]✗[/]";
            var args = call.ArgsSummary is { Length: > 0 } a ? "  " + Markup.Escape(Shorten(Args(a, cwd), 90)) : "";
            yield return $"  {icon} [dim]{Markup.Escape(call.Name.PadRight(width))}{args}[/]";
        }
        if (calls.Count > shown)
            yield return $"    [dim]… {calls.Count - shown} more tool call{(calls.Count - shown == 1 ? "" : "s")} (--tools lists them)[/]";
    }

    public static void RenderRoute(RouteNotice notice)
    {
        AnsiConsole.MarkupLine(RouteLine(notice));
        AnsiConsole.WriteLine();
    }

    internal static string RouteLine(RouteNotice n)
    {
        var to = n.To == "end" ? "[bold]end[/]" : $"[bold {MessageRenderer.GetColor(n.To).ToMarkup()}]{Markup.Escape(n.To)}[/]";
        if (n.Passed)
        {
            var gates = n.Gates.Count == 0 ? "" : "  " + string.Join("  ", n.Gates.Select(g => $"[green]✓[/] [dim]{Markup.Escape(g)}[/]"));
            return $"  [dim]↳[/] {to}{gates}";
        }
        var attempt = n.Threshold > 0 ? $" [dim]· attempt {n.Attempt} of {n.Threshold}[/]" : "";
        var why = Reason(n.Error) ?? n.FailedGate ?? "a gate failed";
        return $"  [yellow]↺[/] {to} [yellow]blocked[/] [dim]· back to {Markup.Escape(n.From)}[/]{attempt}\n    [red]✗[/] {Markup.Escape(Shorten(why, 160))}";
    }

    /// <summary>The run's ending: outcome, cost per agent, and where to look next.</summary>
    public static void RenderSummary(RunSummary s)
    {
        foreach (var line in SummaryLines(s)) AnsiConsole.MarkupLine(line);
        AnsiConsole.WriteLine();
    }

    internal static IEnumerable<string> SummaryLines(RunSummary s)
    {
        var turns  = s.Messages.Where(m => m.Role == MessageRole.Assistant).ToList();
        var tokens = turns.Sum(Spent);
        var tools  = turns.Sum(m => m.ToolCalls?.Count ?? 0);
        var facts  = new List<string> { Duration(s.Elapsed), $"{turns.Count} turn{(turns.Count == 1 ? "" : "s")}" };
        if (tokens > 0) facts.Add($"{Tokens(tokens)} tokens");
        var prompt = turns.Sum(m => m.Usage?.PromptTokens ?? 0);
        var cached = turns.Sum(m => m.Usage?.CacheReadTokens ?? 0);
        if (cached > 0 && prompt > 0) facts.Add($"{Percent(cached, prompt)} of prompts from cache");
        if (Cost(turns) is { } cost)
            facts.Add(ModelPricing.Format(cost) + (turns.Any(m => m.Usage is { CostUsd: null }) ? " (some turns unpriced)" : ""));
        if (tools > 0) facts.Add($"{tools} tool call{(tools == 1 ? "" : "s")}");

        yield return "[dim]" + new string('─', 3) + "[/]";
        if (s.Succeeded)
            yield return $"[green]✓ Complete[/]{(s.FinishedBy is { } by ? $" [dim]· {Markup.Escape(by)} ended the flow[/]" : "")}  [dim]{string.Join(" · ", facts)}[/]";
        else if (s.Cancelled)
            yield return $"[yellow]■ Stopped[/]  [dim]{string.Join(" · ", facts)}[/]";
        else
            yield return $"[red]✗ Failed[/]  [dim]{string.Join(" · ", facts)}[/]\n  [red]{Markup.Escape(s.ErrorMessage ?? "the run failed")}[/]";

        var perAgent = turns.GroupBy(m => m.AgentName).Select(g =>
        {
            var t = g.Sum(Spent);
            var c = MessageRenderer.GetColor(g.Key).ToMarkup();
            var price = Cost(g) is { } dollars
                ? $" {ModelPricing.Format(dollars)}{(g.Any(m => m.Usage?.CostReported == true) ? " reported" : "")}" : "";
            return $"[{c}]{Markup.Escape(g.Key)}[/] [dim]{g.Count()}×{(t > 0 ? $" {Tokens(t)}" : "")}{price}[/]";
        }).ToList();
        if (perAgent.Count > 1) yield return "  " + string.Join("   ", perAgent);

        var notes = new List<string>();
        if (s.GateFailures > 0) notes.Add($"{s.GateFailures} gate failure{(s.GateFailures == 1 ? "" : "s")} corrected");
        if (s.DuplicateReads > 0) notes.Add($"{s.DuplicateReads} duplicate read{(s.DuplicateReads == 1 ? "" : "s")}");
        if (s.PatchFailures > 0) notes.Add($"{s.PatchFailures} failed patch{(s.PatchFailures == 1 ? "" : "es")}");
        if (s.Compactions > 0) notes.Add($"{s.Compactions} compaction{(s.Compactions == 1 ? "" : "s")}");
        if (notes.Count > 0) yield return $"  [dim]{string.Join(" · ", notes)}[/]";

        if (!s.Succeeded && s.SessionId is { } sid)
            yield return $"  [dim]resume:[/] fuseraft run --resume {Markup.Escape(sid)}{(s.ConfigArg is { } c ? $" -c {Markup.Escape(c)}" : "")}";
        if (s.ContextView is { } view)
            yield return $"  [dim]context: {Markup.Escape(DisplayPath.Home(view))}[/]";
    }

    private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    // The whole prompt where the provider said how much was cached (Anthropic's input count leaves the cache out), plus output.
    private static long Spent(AgentMessage m) => (m.Usage?.PromptTokens ?? m.Usage?.InputTokens ?? 0) + (m.Usage?.OutputTokens ?? 0);

    private static decimal? Cost(IEnumerable<AgentMessage> turns) =>
        turns.Select(m => m.Usage?.CostUsd).Where(c => c is not null).Aggregate((decimal?)null, (sum, c) => (sum ?? 0) + c);

    internal static string Percent(long part, long whole) => string.Create(Inv, $"{100.0 * part / whole:0}%");

    internal static string Tokens(long n) => n switch
    {
        >= 1_000_000 => string.Create(Inv, $"{n / 1_000_000.0:0.#}M"),
        >= 10_000    => string.Create(Inv, $"{n / 1_000.0:0}k"),
        >= 1_000     => string.Create(Inv, $"{n / 1_000.0:0.#}k"),
        _            => n.ToString(Inv),
    };

    internal static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
        : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds}s"
        : string.Create(Inv, $"{t.TotalSeconds:0.0}s");

    /// <summary>An args summary (<c>path=/abs/x.cs</c>) as the value alone, a path under <paramref name="cwd"/> made relative.</summary>
    internal static string Args(string summary, string cwd)
    {
        var eq = summary.IndexOf('=');
        var value = eq > 0 && eq < 24 && summary[..eq].All(c => char.IsLetterOrDigit(c) || c == '_') ? summary[(eq + 1)..] : summary;
        if (!Path.IsPathFullyQualified(value)) return value;
        if (Path.TrimEndingDirectorySeparator(value) == Path.TrimEndingDirectorySeparator(cwd)) return ".";
        return DisplayPath.Home(DisplayPath.Relative(value, cwd));
    }

    /// <summary>A gate error's first line without its "Contract '…' failed —" lead-in.</summary>
    internal static string? Reason(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return null;
        var line = FirstLine(error);
        var dash = line.IndexOf(" failed — ", StringComparison.Ordinal);
        if (line.StartsWith("Contract '", StringComparison.Ordinal) && dash > 0) line = line[(dash + " failed — ".Length)..];
        return line.Length > 0 ? char.ToUpperInvariant(line[0]) + line[1..] : null;
    }

    private static string FirstLine(string s) => s.Trim().Split('\n')[0].Trim();
    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static string Version()
    {
        var v = typeof(RunRenderer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0";
        return v.Contains('+') ? v[..v.IndexOf('+')] : v;
    }
}

/// <summary>What <see cref="RunRenderer.RenderSummary"/> reports about a finished run.</summary>
public sealed record RunSummary(
    IReadOnlyList<AgentMessage> Messages,
    bool Succeeded,
    TimeSpan Elapsed,
    string? ErrorMessage = null,
    string? SessionId = null)
{
    public bool Cancelled => ErrorMessage == "Cancelled.";
    public string? FinishedBy { get; init; }
    public string? ConfigArg { get; init; }
    public string? ContextView { get; init; }
    public int GateFailures { get; init; }
    public int DuplicateReads { get; init; }
    public int PatchFailures { get; init; }
    public int Compactions { get; init; }
}
