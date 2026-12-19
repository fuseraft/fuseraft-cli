using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure.Context;

namespace fuseraft.Cli.Commands.Context;

// fuseraft context replay <chat-id>

public sealed class ContextReplaySettings : CommandSettings
{
    [CommandArgument(0, "<chat-id>")]
    [Description("The REPL chat to replay (fuseraft sessions --repl lists them).")]
    public string ChatId { get; set; } = "";

    [CommandOption("--budget <tokens>")]
    [Description("Context budget to replay with, in tokens. Default: the chat model's window, as the REPL would use it.")]
    public int? Budget { get; set; }

    [CommandOption("--json")]
    [Description("Print one JSON object per policy to stdout (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary>Replays a saved chat's requests under each context policy, without calling a model, and compares them.</summary>
public sealed class ContextReplayCommand : AsyncCommand<ContextReplaySettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ContextReplaySettings settings, CancellationToken cancellationToken)
    {
        var id = settings.ChatId.Trim();
        if (id.Length == 0 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return Fail(settings, $"Not a chat ID: {settings.ChatId}");
        if (settings.Budget is <= 0)
            return Fail(settings, "--budget must be a positive number of tokens.");

        var chat = await ReplSessionSnapshot.LoadAsync(id, cancellationToken);
        if (chat is null) return Fail(settings, $"REPL chat not found: {id}");

        var history = chat.RestoreHistory();
        var budget = settings.Budget ?? ModelContextWindow.GetBudget(chat.ModelId);
        var results = new List<ContextReplayResult>();
        foreach (var mode in new[] { ContextPolicyMode.Fixed, ContextPolicyMode.Adaptive })
            results.Add(await ContextReplay.RunAsync(history, budget, mode, ct: cancellationToken));

        if (settings.Json)
            return WireProtocol.WriteList(results.Select(r => new
            {
                chatId = id, budget, r.Policy, r.Requests, r.SentTokens, r.CacheableTokens,
                cacheableShare = Math.Round(r.CacheableShare, 4),
                r.CutResults, r.CutTokens, r.NeededAfterCut, r.NeededAfterCutTokens, r.Refetches, r.RefetchTokens,
            }));

        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(chat.Title ?? chat.AutoTitle ?? id)}[/]  [dim]{Markup.Escape(chat.ModelId ?? "")} · {history.Count:N0} messages · budget {budget:N0} tokens[/]");
        if (results[0].Requests == 0)
        {
            AnsiConsole.MarkupLine("[dim]This chat has no model replies to replay.[/]");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("policy").AddColumn(new TableColumn("requests").RightAligned())
            .AddColumn(new TableColumn("sent").RightAligned()).AddColumn(new TableColumn("cacheable").RightAligned())
            .AddColumn(new TableColumn("cut").RightAligned()).AddColumn(new TableColumn("needed").RightAligned())
            .AddColumn(new TableColumn("re-fetched").RightAligned());
        foreach (var r in results)
            table.AddRow(r.Policy, $"{r.Requests:N0}", Compact(r.SentTokens), $"{r.CacheableShare:P0}",
                $"{r.CutResults:N0} ({Compact(r.CutTokens)})", $"{r.NeededAfterCut:N0} ({Compact(r.NeededAfterCutTokens)})",
                $"{r.Refetches:N0} ({Compact(r.RefetchTokens)})");
        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine("[dim]Token estimates from the saved history. sent: all requests together; cacheable: the share each request shared " +
                               "with the one before it; cut: tool results trimmed; needed: cut results whose path a later reply or call named; " +
                               "re-fetched: recorded re-reads of a cut result.[/]");
        return 0;
    }

    private static string Compact(long n) => n switch
    {
        >= 1_000_000 => $"{n / 1_000_000d:0.#}M",
        >= 1_000     => $"{n / 1_000d:0.#}K",
        _            => n.ToString("N0"),
    };

    private static int Fail(ContextReplaySettings settings, string message)
    {
        if (settings.Json) return WireProtocol.WriteError(message);
        Console.Error.WriteLine(message);
        return 1;
    }
}
