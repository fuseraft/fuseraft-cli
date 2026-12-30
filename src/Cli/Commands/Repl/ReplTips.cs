using System.Text.Json;
using Microsoft.Extensions.AI;
using fuseraft.Core;
using Spectre.Console;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// One-line tips, each shown once ever, the first time a feature would have helped. Triggered by what happened
/// (files changed, approvals piled up), never by guessing at what was meant. <c>repl.tips false</c> turns them off.
/// </summary>
internal static class ReplTips
{
    internal sealed record Tip(string Id, string Text);

    /// <summary>What a finished turn did, for <see cref="AfterTurn"/>.</summary>
    internal readonly record struct TurnFacts(
        bool   ChangedFiles,
        int    OneOffApprovals,
        bool   PlainHitl,
        string? SkillTheModelLoaded,
        int    ToolCalls);

    internal const int ApprovalsBeforeTip = 4;
    internal const int ToolCallsBeforeGoalTip = 15;
    internal const int ChatsBeforeResumeTip = 3;

    /// <summary>The tip a finished turn earns, the most useful first; null when none is due.</summary>
    internal static Tip? AfterTurn(TurnFacts turn, IReadOnlySet<string> seen)
    {
        IEnumerable<Tip> due()
        {
            if (turn.ChangedFiles)
                yield return new("after-edit", "/diff shows what changed; /undo puts back the files the last turn changed.");
            if (turn.PlainHitl && turn.OneOffApprovals >= ApprovalsBeforeTip)
                yield return new("approvals", "/hitl smart lets through calls a built-in rule finds safe, and still asks about the rest.");
            if (turn.SkillTheModelLoaded is { Length: > 0 } skill)
                yield return new("skill-direct", $"${skill} runs that skill directly, next time you want it.");
            if (turn.ToolCalls >= ToolCallsBeforeGoalTip)
                yield return new("goal", "/goal <objective> keeps working until an independent check says it's done.");
        }
        return due().FirstOrDefault(t => !seen.Contains(t.Id));
    }

    /// <summary>The tip for a new chat in a folder that already has several; null when none is due.</summary>
    internal static Tip? AtStart(int earlierChatsHere, bool resumed, IReadOnlySet<string> seen) =>
        !resumed && earlierChatsHere >= ChatsBeforeResumeTip && !seen.Contains("resume")
            ? new("resume", "fuseraft --resume continues the last chat in this folder; /sessions lists them all.")
            : null;

    /// <summary>The skill a turn's messages show the model loading with load_skill, if any.</summary>
    internal static string? SkillLoaded(IEnumerable<ChatMessage> turnMessages)
    {
        foreach (var call in turnMessages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
        {
            if (!call.Name.Equals("load_skill", StringComparison.OrdinalIgnoreCase) || call.Arguments is null) continue;
            foreach (var value in call.Arguments.Values)
            {
                var text = value switch
                {
                    string s                                         => s,
                    JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                    _                                                => null,
                };
                if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
            }
        }
        return null;
    }

    internal static string StorePath => Path.Combine(FuseraftPaths.GlobalStateRoot, "tips.json");

    internal static IReadOnlySet<string> Seen(string? path = null)
    {
        try { return JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(path ?? StorePath)) ?? []; }
        catch { return new HashSet<string>(); }
    }

    internal static void MarkSeen(string id, string? path = null)
    {
        try
        {
            path ??= StorePath;
            var seen = new HashSet<string>(Seen(path)) { id };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(seen.Order()));
        }
        catch { }
    }

    /// <summary>Shows <paramref name="tip"/> once, in the terminal or the panel; never in a scripted run.</summary>
    internal static void Show(ReplSessionContext ctx, Tip? tip)
    {
        if (tip is null || !Enabled(ctx)) return;
        if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "info", text = $"Tip: {tip.Text}" });
        else AnsiConsole.MarkupLine($"[dim]  Tip: {Markup.Escape(tip.Text)}[/]");
        MarkSeen(tip.Id);
    }

    private static bool Enabled(ReplSessionContext ctx) =>
        ctx.Exec is null
        && (ctx.JsonMode || !Console.IsOutputRedirected)
        && fuseraft.Infrastructure.Storage.UserConfigStore.Load().Config?.Repl?.Tips != false;
}
