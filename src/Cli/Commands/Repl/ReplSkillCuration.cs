using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using fuseraft.Core;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Config;
using fuseraft.Orchestration;
using fuseraft.Orchestration.Skills;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>Runs the skill curator over a finished chat: at exit, and in the background when /clear starts a new one.</summary>
internal static class ReplSkillCuration
{
    /// <summary>
    /// Converts <paramref name="history"/> to the <see cref="AgentMessage"/> list the curator expects and fires a single
    /// review call. Best-effort: any exception is swallowed so it never surfaces to the user as an error.
    /// </summary>
    /// <param name="report">Print what it wrote; off in the bridge, and in the background, where printing would land in the next chat.</param>
    internal static async Task RunAsync(
        ReplSessionContext ctx,
        IReadOnlyList<ChatMessage> history,
        string sessionId,
        SkillCurationConfig curationConfig,
        ILoggerFactory loggerFactory,
        bool report)
    {
        try
        {
            await ctx.Emitter.EmitAsync(EventTypes.SkillCurationStart,
                payload: new { session = sessionId, source = "repl" });

            // Assistant turns only.
            var messages = history
                .Where(m => m.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(m.Text))
                .Select((m, i) => new AgentMessage
                {
                    AgentName = AgentNames.Assistant,
                    Content   = m.Text!,
                    Role      = "assistant",
                    TurnIndex = i,
                })
                .ToList();

            var taskDescription = history
                .FirstOrDefault(m => m.Role == ChatRole.User && !ReplCommands.IsCompactedSummary(m.Text))?.Text?.Trim()
                ?? "REPL session";

            var checkpoint = new SessionCheckpoint
            {
                Task       = taskDescription,
                SessionId  = sessionId,
                ConfigPath = string.Empty,   // no YAML config in a REPL session
            };

            var curatorModelCfg = curationConfig.Model is { Length: > 0 } m
                ? ctx.Factory.Resolve(new ModelConfig { ModelId = m })
                : ctx.ModelConfig;
            using var curatorClient = ctx.Factory.Create(curatorModelCfg);

            var curator = new SkillCurator(
                curatorClient,
                curationConfig,
                evidenceStore: null,   // REPL has no EvidenceStore
                loggerFactory.CreateLogger<SkillCurator>());

            var result = await curator.RunAsync(checkpoint, messages, CancellationToken.None, source: "repl");

            await ctx.Emitter.EmitAsync(EventTypes.SkillCurationComplete,
                payload: new
                {
                    session        = sessionId,
                    source         = "repl",
                    outcome        = result.Outcome.ToString().ToLowerInvariant(),
                    slug           = result.Slug,
                    path           = result.Path,
                    turns_digested = result.TurnsDigested,
                    failure_reason = result.FailureReason,
                });

            if (report)
            {
                if (result.WroteSkill)
                    AnsiConsole.MarkupLine(
                        $"[green]✓ Skill {(result.Outcome == SkillCurationOutcome.Updated ? "updated" : "curated")}:[/] " +
                        $"[bold]{Markup.Escape(result.Slug!)}[/]  [dim]{Markup.Escape(result.Path!)}[/]");
                else if (result.Outcome == SkillCurationOutcome.Failed)
                    AnsiConsole.MarkupLine(
                        $"[dim yellow]Skill curation failed:[/] {Markup.Escape(result.FailureReason ?? "unknown error")}");
            }
        }
        catch (Exception ex)
        {
            try
            {
                await ctx.Emitter.EmitAsync(EventTypes.SkillCurationComplete,
                    payload: new { session = sessionId, source = "repl", outcome = "failed", failure_reason = ex.Message });
            }
            catch (Exception emitEx) { loggerFactory.CreateLogger<ReplCommand>().LogWarning(emitEx, "[SkillCuration] emitter failed: {Message}", emitEx.Message); }
        }
    }
}
