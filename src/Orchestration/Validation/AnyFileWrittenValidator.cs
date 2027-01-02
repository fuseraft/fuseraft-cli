using System.Text.Json;
using Microsoft.Extensions.AI;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;

namespace fuseraft.Orchestration.Validation;

/// <summary>
/// Blocks a handoff unless the source agent completed real work during its current visit.
/// "Real work" means at least one of:
/// <list type="bullet">
///   <item>A <c>write_file</c> or <c>patch_file</c> tool call completed (the normal path), OR</item>
///   <item>
///     When <paramref name="shellFallbackPattern"/> is supplied: a successful
///     <c>shell_run</c> whose command matches at least one of the pipe-separated
///     substrings in the pattern completed. This allows commands that write files
///     through the shell (e.g. <c>go mod tidy</c>, <c>npm install</c>) to satisfy the
///     validator without also calling <c>write_file</c>.
///   </item>
/// </list>
///
/// Detection uses <see cref="FunctionResultContent"/> in <c>Role=Tool</c> messages (written
/// by the agent infrastructure only after the plugin function returned) and
/// <see cref="FunctionCallContent"/> in <c>Role=Assistant</c> messages (to recover the
/// original command arguments via CallId). Both are scoped to the current visit — the search
/// stops at the last transition marker or another agent's reply.
/// </summary>
public sealed class AnyFileWrittenValidator(
    string? shellFallbackPattern = null,
    string? changeLogPath = null,
    string? sessionId = null) : IRoutingValidator
{
    private static readonly JsonSerializerOptions JsonOptions =
        new() { PropertyNameCaseInsensitive = true };

    public async Task<RoutingValidationResult> ValidateAsync(
        IList<ChatMessage> history,
        CancellationToken cancellationToken = default)
    {
        bool hasWriteFile = false;
        bool hasDepShell  = false;
        bool hasGitCommit = false;

        var visitStart = OrchestratorHelpers.CurrentVisitStart(history);
        for (int i = history.Count - 1; i >= visitStart; i--)
        {
            var msg = history[i];

            // Corrections don't end the agent's visit; evidence from its earlier tries still counts.

            // A replayed turn's tool results are gone; its saved calls carry the same facts.
            foreach (var call in OrchestratorHelpers.ReplayedToolCalls(msg))
            {
                if (call.Name.Contains("write_file", StringComparison.OrdinalIgnoreCase) ||
                    call.Name.Contains("patch_file", StringComparison.OrdinalIgnoreCase))
                    hasWriteFile = true;
                else if (call.Name.Contains("git_commit", StringComparison.OrdinalIgnoreCase) && call.Succeeded)
                    hasGitCommit = true;
                else if (shellFallbackPattern is not null && call.Succeeded
                         && HistoryHelpers.IsFinishedShellRun(call.Name)
                         && call.Command is { } cmd && HistoryHelpers.MatchesPattern(cmd, shellFallbackPattern))
                    hasDepShell = true;
            }

            if (msg.Role == ChatRole.Tool)
            {
                foreach (var item in msg.Contents)
                {
                    if (item is not FunctionResultContent frc) continue;

                    var funcName = HistoryHelpers.FindFunctionName(history, frc.CallId, i) ?? string.Empty;

                    if (funcName.Contains("write_file", StringComparison.OrdinalIgnoreCase) ||
                        funcName.Contains("patch_file", StringComparison.OrdinalIgnoreCase))
                    {
                        hasWriteFile = true;
                        break;
                    }

                    // A successful git_commit in the current turn is accepted as evidence of
                    // real work: the developer built, verified, and committed their changes.
                    // This covers the common workflow where files were written in a prior turn
                    // and the commit turn is the handoff turn.
                    if (funcName.Contains("git_commit", StringComparison.OrdinalIgnoreCase))
                    {
                        var output = frc.Result?.ToString() ?? string.Empty;
                        if (!output.StartsWith("[EXIT",     StringComparison.Ordinal) &&
                            !output.StartsWith("[ERROR]",   StringComparison.Ordinal) &&
                            !output.StartsWith("[TIMEOUT]", StringComparison.Ordinal) &&
                            !output.StartsWith("[DENIED]",  StringComparison.Ordinal))
                            hasGitCommit = true;
                    }

                    // When a shell fallback pattern is configured, a successful shell_run
                    // whose command matches is accepted in lieu of write_file.
                    if (shellFallbackPattern is not null && HistoryHelpers.IsFinishedShellRun(funcName))
                    {
                        var output = frc.Result?.ToString() ?? string.Empty;
                        if (!output.StartsWith("[EXIT",     StringComparison.Ordinal) &&
                            !output.StartsWith("[ERROR]",   StringComparison.Ordinal) &&
                            !output.StartsWith("[TIMEOUT]", StringComparison.Ordinal) &&
                            !output.StartsWith("[DENIED]",  StringComparison.Ordinal))
                        {
                            var cmd = HistoryHelpers.FindCommand(history, frc.CallId, i);
                            if (cmd is not null && HistoryHelpers.MatchesPattern(cmd, shellFallbackPattern))
                                hasDepShell = true;
                        }
                    }
                }
            }

            if (hasWriteFile || hasDepShell || hasGitCommit) break;
        }

        // If the current turn has no write evidence, fall back to the session-scoped change log.
        // A successful git_commit OR a successful write_file/patch_file in any prior turn of this
        // session is accepted — the Tester is responsible for verifying the work; the Developer
        // shouldn't be blocked just because the write (or its commit) happened in a turn before
        // the handoff turn. This matters most in sandboxes where the workspace isn't its own git
        // repo (commits are skipped entirely by design) — GitCommits alone would never be
        // satisfiable there, permanently blocking any multi-turn write-then-handoff workflow.
        if (!hasWriteFile && !hasDepShell && !hasGitCommit && changeLogPath is not null)
            hasGitCommit = await CheckChangeLogForPriorWorkAsync(changeLogPath, sessionId, cancellationToken);

        if (!hasWriteFile && !hasDepShell && !hasGitCommit)
        {
            return RoutingValidationResult.Fail(
                "Handoff blocked: no evidence of real work this turn\n" +
                "(no write_file, no patch_file, no git_commit, no shell fallback matched).\n\n" +
                "You must write at least one file before handing off. Use write_file for new files\n" +
                "or patch_file for surgical edits to existing files. Code blocks in your response\n" +
                "are NOT saved to disk — you must call the tool.");
        }

        return RoutingValidationResult.Pass();
    }

    // Checks the session-scoped change log for any successful git_commit OR write_file/patch_file.
    // Used as a fallback when the current turn has no write evidence — allows handoff after a
    // write-then-verify(-then-commit) workflow that spans multiple turns.
    private static async Task<bool> CheckChangeLogForPriorWorkAsync(string logPath, string? sessionId, CancellationToken ct)
    {
        if (!File.Exists(logPath)) return false;
        try
        {
            var json = await File.ReadAllTextAsync(logPath, ct);
            var log  = JsonSerializer.Deserialize<ChangeLog>(json, JsonOptions);
            if (log is null) return false;

            return log.Entries
                .Where(e => CommandEvidence.OfSession(log, e, sessionId))
                .Any(e => e.GitCommits.Count > 0 || e.FilesWritten.Count > 0);
        }
        catch
        {
            return false;
        }
    }
}
