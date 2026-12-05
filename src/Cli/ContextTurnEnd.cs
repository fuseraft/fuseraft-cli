using fuseraft.Core;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Agents;

namespace fuseraft.Cli;

/// <summary>What happens to the context bookkeeping when a turn ends, in the REPL and in an orchestrated run alike.</summary>
internal static class ContextTurnEnd
{
    /// <summary>Logs the turn's context figures, then lets the policy adapt to them and logs what it changed.</summary>
    public static async Task RecordAsync(AdaptiveTrimTracker tracker, EventEmitter? emitter, string? agent, int? turn)
    {
        var (turnContext, sessionContext) = tracker.Meter.EndTurn();
        var changes = tracker.Policy.Adapt(turnContext, sessionContext);
        if (emitter is null) return;

        await emitter.EmitAsync(EventTypes.ContextEfficiency, agent: agent, turn: turn, payload: new
        {
            turn    = turnContext.ToPayload(),
            session = sessionContext.ToPayload(),
        });
        foreach (var change in changes)
            await emitter.EmitAsync(EventTypes.ContextPolicy, agent: agent, turn: turn, payload: new
            {
                setting = change.Setting,
                from    = change.From,
                to      = change.To,
                reason  = change.Reason,
            });
    }
}
