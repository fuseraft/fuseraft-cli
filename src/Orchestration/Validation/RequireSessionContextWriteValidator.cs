using Microsoft.Extensions.AI;
using fuseraft.Core.Interfaces;

namespace fuseraft.Orchestration.Validation;

/// <summary>
/// Blocks a handoff route unless the source agent called <c>session_context_write</c>
/// (<see cref="fuseraft.Infrastructure.Plugins.SessionContextPlugin.WriteAsync"/>) during the
/// current visit (its turns since it took over, corrections included).
///
/// <para>
/// Not auto-attached — opt in explicitly with <c>Validators: [RequireSessionContextWrite]</c>
/// on a route/edge/transition whose source agent has
/// <see cref="fuseraft.Core.Models.Agents.AgentIsolation.Fresh"/> isolation. A <c>Fresh</c>
/// agent's own turn — tool calls, intermediate reasoning — never reaches the next agent;
/// only its <c>session_context_write</c> summary and the synthesized
/// <see cref="fuseraft.Core.Models.Agents.AgentDirective"/> do. Without this validator, an
/// agent that forgets to write a summary silently hands the next agent nothing; attaching it
/// turns that into a hard, visible failure at handoff time instead of a discovered-later
/// context gap. See skills/craft-orchestration/references/schema-cheatsheet.md's "Built-in
/// validators" table.
/// </para>
/// </summary>
public sealed class RequireSessionContextWriteValidator : IRoutingValidator
{
    public Task<RoutingValidationResult> ValidateAsync(
        IList<ChatMessage> history,
        CancellationToken cancellationToken = default)
    {
        var visitStart = OrchestratorHelpers.CurrentVisitStart(history);
        for (int i = history.Count - 1; i >= visitStart; i--)
        {
            var msg = history[i];

            // Corrections don't end the agent's visit; evidence from its earlier tries still counts.

            // A replayed turn's tool results are gone; its saved calls name what it called.
            if (OrchestratorHelpers.ReplayedToolCalls(msg).Any(tc =>
                    tc.Name.Equals("session_context_write", StringComparison.OrdinalIgnoreCase)))
                return Task.FromResult(RoutingValidationResult.Pass());

            if (msg.Role != ChatRole.Tool) continue;

            foreach (var item in msg.Contents)
            {
                if (item is not FunctionResultContent frc) continue;
                var funcName = HistoryHelpers.FindFunctionName(history, frc.CallId, i) ?? string.Empty;
                if (funcName.Equals("session_context_write", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(RoutingValidationResult.Pass());
            }
        }

        return Task.FromResult(RoutingValidationResult.Fail(
            "Handoff blocked: this agent runs in isolated (Fresh) context — the next agent will " +
            "not see this conversation, only what you write to session_context_write.\n\n" +
            "  1. Call session_context_write(summary: \"...\") — what you accomplished, files " +
            "changed, and anything the next agent needs to know.\n" +
            "  2. Hand off again in the same response."));
    }
}
