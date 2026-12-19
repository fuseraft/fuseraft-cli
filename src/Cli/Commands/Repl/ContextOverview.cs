using System.Text;
using Microsoft.Extensions.AI;
using Spectre.Console;
using fuseraft.Core;
using fuseraft.Infrastructure.Context;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>One tool result as <c>/context</c> lists it.</summary>
internal sealed record ContextResult(string Label, string Target, int Tokens, bool Pinned, bool Dropped, bool Unused, bool Shortened = false);

/// <summary>A command <c>/context</c> suggests, and why.</summary>
internal sealed record ContextSuggestion(string Command, string Why);

/// <summary>Everything <c>/context</c> shows, built once and rendered for the terminal or as Markdown.</summary>
internal sealed record ContextOverview
{
    public int     Tokens        { get; init; }
    public int     Budget        { get; init; }
    public bool    IsActual      { get; init; }
    public string  BudgetSource  { get; init; } = "";
    /// <summary>The share of the budget auto-compaction fires at, or null when it's off.</summary>
    public double? CompactAt     { get; init; }
    public int     Turns         { get; init; }
    public int     Messages      { get; init; }
    public int?    Delta         { get; init; }
    public int?    TokensPerTurn { get; init; }
    public long    SessionIn     { get; init; }
    public long    SessionOut    { get; init; }
    public IReadOnlyList<(string Label, int Tokens, string? Note)> Composition { get; init; } = [];
    public IReadOnlyList<ContextResult>       Largest     { get; init; } = [];
    public IReadOnlyList<string>            Efficiency  { get; init; } = [];
    public CacheLifetime                    Cache       { get; init; } = new();
    public IReadOnlyList<ContextSuggestion> Suggestions { get; init; } = [];

    public double Used => Budget > 0 ? (double)Tokens / Budget : 0;

    /// <summary>Turns until auto-compaction (or the budget, with it off) at the recent growth rate; null without a rate.</summary>
    public int? TurnsLeft => TokensPerTurn is > 0 and var rate
        ? Math.Max(0, (int)((Budget * (CompactAt ?? 1.0) - Tokens) / rate))
        : null;

    /// <summary>A share as a whole percentage, "50%" in every culture (some put a space before the sign).</summary>
    internal static string Pct(double share) =>
        ((int)Math.Round(share * 100, MidpointRounding.AwayFromZero)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";

    private const int BarWidth = 30;
    private const int MinItemTokens = 250;
    private const int DropWorthTokens = 2_000;
    private const double DropWhenUsed = 0.4;

    /// <summary>The chat's largest tool results, biggest first, with whether each is pinned, dropped, or named since.</summary>
    public static List<ContextResult> Items(IReadOnlyList<ChatMessage> history, ContextPins pins, int count = 5,
        IReadOnlySet<string>? outOfRequest = null)
    {
        var list = history as IList<ChatMessage> ?? [.. history];
        var calls = new Dictionary<string, FunctionCallContent>(StringComparer.Ordinal);
        foreach (var call in list.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
            calls[call.CallId] = call;

        var toolMessages = Enumerable.Range(0, list.Count).Where(i => list[i].Role == ChatRole.Tool).ToList();
        var unused = ContextUse.Unused(list, toolMessages);

        return [.. toolMessages
            .SelectMany(i => list[i].Contents.OfType<FunctionResultContent>().Select(r => (Index: i, Result: r)))
            .Select(x => (x.Index, x.Result, Tokens: TokenEstimator.EstimateTokens(ToolResultText.ToStringOrDefault(x.Result.Result).Length)))
            .Where(x => x.Tokens >= MinItemTokens)
            .OrderByDescending(x => x.Tokens)
            .Take(count)
            .Select(x =>
            {
                calls.TryGetValue(x.Result.CallId, out var call);
                var anchors = call is null ? [] : ContextMeter.AnchorsOf(call);
                var label = call is null ? x.Result.CallId : $"{call.Name}({anchors.FirstOrDefault() ?? FirstArg(call)})";
                return new ContextResult(label, ShortTarget(anchors, calls.Values), x.Tokens,
                    Pinned: pins.IsPinned(anchors), Dropped: pins.IsDropped(x.Result.CallId), Unused: unused.Contains(x.Result.CallId),
                    Shortened: outOfRequest?.Contains(x.Result.CallId) ?? false);
            })];
    }

    /// <summary>What's worth doing now: drop big results nothing uses, pin what keeps being re-fetched, compact when nothing else will.</summary>
    public static List<ContextSuggestion> Suggest(
        IReadOnlyList<ContextResult> items, double used, double? compactAt, int budget,
        IReadOnlyDictionary<string, int> refetched, ContextPins pins, ContextEfficiency efficiency)
    {
        var suggestions = new List<ContextSuggestion>();

        foreach (var item in items.Where(i => i.Unused && !i.Pinned && !i.Dropped && !i.Shortened && i.Target.Length > 0
                                              && i.Tokens >= DropWorthTokens
                                              && (used >= DropWhenUsed || i.Tokens >= budget / 10)).Take(2))
            suggestions.Add(new($"/context drop {item.Target}",
                $"frees ~{Compact(item.Tokens)} tokens; nothing has named it since it was read"));

        foreach (var (path, times) in refetched.Where(kv => kv.Value > 0 && !pins.IsPinned([kv.Key]))
                                               .OrderByDescending(kv => kv.Value).Take(2))
            suggestions.Add(new($"/context pin {path}",
                $"cut and then read again unchanged {Times(times)}; a pin keeps it in"));

        if (compactAt is null && used >= 0.75)
            suggestions.Add(new("/compact", $"{Pct(used)} full and auto-compaction is off"));

        if (efficiency.Requests >= 5 && efficiency.CacheHitRate is < 0.5
            && efficiency.PrefixBreaks.OrderByDescending(kv => kv.Value).FirstOrDefault() is { Value: > 1 } top
            && top.Value * 2 >= efficiency.PrefixBreaks.Values.Sum())
            suggestions.Add(new("fuseraft log cache",
                $"most cache misses this chat came from {CauseLabel(top.Key)} ({top.Value}); this breaks them down"));

        return suggestions;
    }

    /// <summary>Plain Markdown, for the VS Code panel and the web app.</summary>
    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### Context — {Pct(Used)} full");
        sb.AppendLine();
        sb.AppendLine($"`{Bar(plain: true)}`  **{Tokens:N0}** / {Budget:N0} tokens{(IsActual ? "" : " (estimated)")}{DeltaText()}");
        sb.AppendLine();
        if (Outlook() is { Length: > 0 } outlook) sb.AppendLine($"*{outlook}*").AppendLine();

        sb.AppendLine($"*{Meta()}*").AppendLine();
        if (Suggestions.Count > 0)
        {
            sb.AppendLine("**Try**");
            foreach (var s in Suggestions) sb.AppendLine($"- `{s.Command}` — {s.Why}");
            sb.AppendLine();
        }

        sb.AppendLine("| In context (estimated) | Tokens | Share |");
        sb.AppendLine("|---|---:|---:|");
        var total = Math.Max(1, Composition.Sum(c => c.Tokens));
        foreach (var (label, tokens, note) in Composition.Where(c => c.Tokens > 0))
            sb.AppendLine($"| {label}{(note is null ? "" : $" *{note}*")} | {tokens:N0} | {Pct((double)tokens / total)} |");
        sb.AppendLine();

        if (Largest.Count > 0)
        {
            sb.AppendLine("| Largest tool results | Tokens | |");
            sb.AppendLine("|---|---:|---|");
            foreach (var item in Largest)
                sb.AppendLine($"| `{item.Label.Replace("|", "\\|")}` | ~{Compact(item.Tokens)} | {State(item)} |");
            sb.AppendLine();
        }

        sb.AppendLine($"**Cache** — {CacheText()}");
        foreach (var line in Efficiency.Skip(1)) sb.AppendLine($"- {line}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Writes the overview to the terminal.</summary>
    public void Render()
    {
        var color = CompactAt is { } at && Used >= at - 0.05 || Used >= 0.9 ? "red"
                  : Used >= (CompactAt ?? 0.75) - 0.15 ? "yellow" : "green";
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"  [bold]Context[/]  [{color}]{Markup.Escape(Bar(plain: false))}[/]  [bold]{Pct(Used)}[/]  " +
                               $"[dim]{Tokens:N0} / {Budget:N0} tokens{(IsActual ? "" : ", estimated")}{Markup.Escape(DeltaText())}[/]");
        if (Outlook() is { Length: > 0 } outlook)
            AnsiConsole.MarkupLine($"           [dim]{Markup.Escape(outlook)}[/]");
        AnsiConsole.MarkupLine($"           [dim]{Markup.Escape(Meta())}[/]");

        if (Suggestions.Count > 0)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("  [bold]Try[/]");
            var width = Suggestions.Max(s => s.Command.Length);
            foreach (var s in Suggestions)
                AnsiConsole.MarkupLine($"    [cyan]{Markup.Escape(s.Command.PadRight(width))}[/]  [dim]{Markup.Escape(s.Why)}[/]");
        }

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("  [bold]In context[/] [dim](estimated)[/]");
        var total = Math.Max(1, Composition.Sum(c => c.Tokens));
        foreach (var (label, tokens, note) in Composition.Where(c => c.Tokens > 0))
        {
            var share = (double)tokens / total;
            var bar = new string('▪', Math.Max(1, (int)Math.Round(share * 20)));
            AnsiConsole.MarkupLine($"    {Markup.Escape(label),-16} [bold]{Compact(tokens),6}[/]  [dim]{Pct(share),4}[/]  [blue]{bar}[/]" +
                                   (note is null ? "" : $" [dim]{Markup.Escape(note)}[/]"));
        }

        if (Largest.Count > 0)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("  [bold]Largest tool results[/]");
            var width = Math.Min(60, Largest.Max(i => i.Label.Length));
            foreach (var item in Largest)
            {
                var label = item.Label.Length > width ? "…" + item.Label[^(width - 1)..] : item.Label;
                AnsiConsole.MarkupLine($"    [bold]{"~" + Compact(item.Tokens),6}[/]  {Markup.Escape(label.PadRight(width))}  {StateMarkup(item)}");
            }
        }

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"  [bold]Cache[/]    {Markup.Escape(CacheText())}");
        foreach (var line in Efficiency.Skip(1))
            AnsiConsole.MarkupLine($"           [dim]{Markup.Escape(line)}[/]");
    }

    private string Bar(bool plain)
    {
        var filled = (int)Math.Round(Math.Clamp(Used, 0, 1) * BarWidth);
        var chars = new char[BarWidth];
        for (var i = 0; i < BarWidth; i++) chars[i] = i < filled ? '█' : '░';
        if (CompactAt is { } at && (int)Math.Round(at * BarWidth) is var mark and > 0 and < BarWidth && mark >= filled)
            chars[mark] = plain ? '|' : '┃';
        return new string(chars);
    }

    private string Outlook()
    {
        var parts = new List<string>();
        if (CompactAt is { } at) parts.Add($"auto-compacts at {Pct(at)}");
        if (TurnsLeft is { } left && TokensPerTurn is { } rate)
            parts.Add(left == 0
                ? $"likely reached next turn at +{Compact(rate)} a turn"
                : $"~{left:N0} turn{(left == 1 ? "" : "s")} to go at +{Compact(rate)} a turn");
        return string.Join(" · ", parts);
    }

    private string Meta() =>
        $"budget: {BudgetSource} · {Turns} turn{(Turns == 1 ? "" : "s")}, {Messages} messages" +
        (SessionIn + SessionOut > 0 ? $" · {Compact(SessionIn)} in / {Compact(SessionOut)} out this chat" : "");

    private string DeltaText() => Delta switch
    {
        null or 0 => "",
        > 0 and var d => $" (+{d:N0} since last check)",
        var d => $" ({d:N0} since last check)",
    };

    private string CacheText()
    {
        var lifetime = Cache.Learned
            ? $"stays warm ~{Minutes(Cache.Ttl)} (learned)"
            : $"assumed warm for {Minutes(Cache.Ttl)} after the last request";
        return Efficiency.Count > 0 ? $"{Efficiency[0]} · {lifetime}" : lifetime;
    }

    private static string State(ContextResult item) =>
        item.Dropped ? "dropped" : item.Pinned ? "pinned" : item.Shortened ? "shortened in requests"
        : item.Unused ? "not named since" : "";

    private static string StateMarkup(ContextResult item) =>
        item.Dropped ? "[red]dropped[/]" : item.Pinned ? "[green]pinned[/]" : item.Shortened ? "[dim]shortened in requests[/]"
        : item.Unused ? "[dim]not named since[/]" : "";

    // The shortest of a call's path anchors that no call for another path also contains, so /context drop takes only it.
    private static string ShortTarget(string[] anchors, IEnumerable<FunctionCallContent> calls)
    {
        if (anchors.Length == 0) return "";
        var all = calls.Select(ContextMeter.AnchorsOf).Where(a => a.Length > 0).ToList();
        foreach (var candidate in anchors.Where(a => !a.Contains(' ')).OrderBy(a => a.Length))
            if (all.Where(a => a.Any(x => x.Contains(candidate, StringComparison.Ordinal))).All(a => a[0] == anchors[0]))
                return candidate;
        return "";
    }

    private static string FirstArg(FunctionCallContent call)
    {
        var value = call.Arguments?.Values.FirstOrDefault();
        var text = ((value is System.Text.Json.JsonElement json ? json.ToString() : value?.ToString()) ?? "").ReplaceLineEndings(" ");
        return text.Length <= 60 ? text : text[..60] + "…";
    }

    private static string CauseLabel(string cause) => cause switch
    {
        "tools"         => "tool-list changes",
        "history"       => "history rewrites (compaction or trimming)",
        "stale_drop"    => "superseded reads being dropped",
        "user_drop"     => "/context drop",
        "in_turn_trim"  => "trimming within a turn",
        "overflow_trim" => "overflow retries",
        _               => cause,
    };

    private static string Times(int n) => n == 1 ? "once" : n == 2 ? "twice" : $"{n} times";

    private static string Minutes(TimeSpan t) =>
        t.TotalMinutes >= 90 ? $"{t.TotalHours:0.#} h" : t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalSeconds:0} s";

    internal static string Compact(long n) => n switch
    {
        >= 1_000_000 => $"{n / 1_000_000d:0.#}M",
        >= 10_000    => $"{n / 1_000d:0}K",
        >= 1_000     => $"{n / 1_000d:0.#}K",
        _            => n.ToString("N0"),
    };
}
