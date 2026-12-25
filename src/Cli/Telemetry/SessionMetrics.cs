using Spectre.Console;
using fuseraft.Core.Models;
using fuseraft.Orchestration;

namespace fuseraft.Cli.Telemetry;

/// <summary>
/// Accumulates per-session quality metrics and renders a summary at session end.
/// Populated by <see cref="SessionRunner"/> via <see cref="RecordTurn"/>,
/// <see cref="RecordCompaction"/>, and <see cref="RecordCacheHit"/>.
/// </summary>
public sealed class SessionMetrics
{
    private int  _totalTurns;
    private long _totalInputTokens;
    private long _totalOutputTokens;
    private int  _maxTurnInputTokens;
    private int  _totalToolCalls;
    private int  _totalPatchFailures;
    private int  _totalDuplicateReads;
    private int  _totalCompactions;

    public int DuplicateReads => _totalDuplicateReads;
    public int PatchFailures  => _totalPatchFailures;
    public int Compactions    => _totalCompactions;
    private string? _lastCompactionReason;

    /// <summary>
    /// Called by <see cref="SessionRunner"/> for every yielded <see cref="AgentMessage"/>.
    /// Non-assistant messages are ignored.
    /// </summary>
    public void RecordTurn(AgentMessage msg)
    {
        if (msg.Role != "assistant") return;

        _totalTurns++;
        var input  = msg.Usage?.InputTokens  ?? 0;
        var output = msg.Usage?.OutputTokens ?? 0;
        _totalInputTokens  += input;
        _totalOutputTokens += output;
        if (input > _maxTurnInputTokens) _maxTurnInputTokens = input;

        var tools         = msg.ToolCalls?.Count ?? 0;
        var patchFailures = msg.ToolCalls?.Count(tc =>
            tc.Name == "patch_file" && !tc.Succeeded) ?? 0;

        _totalToolCalls    += tools;
        _totalPatchFailures += patchFailures;
    }

    /// <summary>Increment the duplicate-read counter. Wired to <see cref="Infrastructure.Plugins.FileSystemPlugin"/> via callback.</summary>
    public void RecordCacheHit() => Interlocked.Increment(ref _totalDuplicateReads);

    /// <summary>Record that a compaction cycle ran and the reason it was triggered.</summary>
    public void RecordCompaction(string reason = "budget")
    {
        _totalCompactions++;
        _lastCompactionReason = reason;
    }

    /// <summary>Emits a <c>session_summary</c> event; <c>fuseraft run</c> prints its own summary.</summary>
    public async Task EmitSummaryAsync(EventEmitter? eventEmitter, string sessionId)
    {
        if (_totalTurns == 0) return;

        var avgInput = _totalInputTokens / _totalTurns;

        if (eventEmitter is not null)
            await eventEmitter.EmitAsync(EventTypes.SessionSummary,
                payload: new
                {
                    total_turns             = _totalTurns,
                    max_turn_input_tokens   = _maxTurnInputTokens,
                    avg_turn_input_tokens   = avgInput,
                    total_input_tokens      = _totalInputTokens,
                    total_output_tokens     = _totalOutputTokens,
                    total_tool_calls        = _totalToolCalls,
                    duplicate_reads         = _totalDuplicateReads,
                    patch_failures          = _totalPatchFailures,
                    compactions             = _totalCompactions,
                    last_compaction_reason  = _lastCompactionReason,
                });
    }

}
