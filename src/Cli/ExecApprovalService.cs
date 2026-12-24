using System.Collections.Concurrent;
using fuseraft.Core.Interfaces;

namespace fuseraft.Cli;

/// <summary>What <c>fuseraft exec</c> lets the model do without asking, since no one is there to ask.</summary>
public enum ExecApproveMode { ReadOnly, Edits, All }

/// <summary>
/// Approvals for <c>fuseraft exec</c>: never prompts, answers from <see cref="Mode"/>, and keeps every refusal so the
/// run's summary can say what the model wasn't allowed to do. Read-only shell commands never reach it (exec turns on
/// the read-only auto-approval).
/// </summary>
public sealed class ExecApprovalService(ExecApproveMode mode) : IHumanApprovalService
{
    private readonly ConcurrentQueue<string> _denied = new();

    public ExecApproveMode Mode { get; } = mode;

    /// <summary>The actions refused so far, each as "tool: target".</summary>
    public IReadOnlyList<string> Denied => [.. _denied];

    /// <summary>Parses <c>--approve</c>; null for anything it doesn't know.</summary>
    public static ExecApproveMode? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "read-only" or "readonly" => ExecApproveMode.ReadOnly,
        "edits"                                 => ExecApproveMode.Edits,
        "all"                                   => ExecApproveMode.All,
        _                                       => null,
    };

    public Task<bool> PromptShellCommandAsync(string command) =>
        Decide(Mode == ExecApproveMode.All, "shell_run", command);

    public Task<bool> PromptToolActionAsync(string plugin, string action, string detail) =>
        Decide(Mode == ExecApproveMode.All || (Mode == ExecApproveMode.Edits && plugin == "FileSystem"), action, detail);

    public Task<bool> PromptFileWriteAsync(string action, string path, string oldContent, string newContent) =>
        Decide(Mode != ExecApproveMode.ReadOnly, action, path);

    private Task<bool> Decide(bool allowed, string action, string detail)
    {
        if (!allowed) _denied.Enqueue($"{action}: {(detail.Length > 200 ? detail[..200] + "…" : detail)}");
        return Task.FromResult(allowed);
    }

    public Task<string?> PromptContinueAsync() => Task.FromResult<string?>(null);
    public Task<string?> PromptRedirectAsync(string agentName) => Task.FromResult<string?>(null);
    public Task<string?> PromptValidatorStuckAsync(string agentName, string validatorName, int consecutiveFailures, string lastError) =>
        Task.FromResult<string?>(null);
    public Task<string?> PromptBlockerResolutionAsync(string agentName, string blockerMessage) => Task.FromResult<string?>(null);
    public Task<bool> PromptRouteApprovalAsync(string keyword, string sourceAgent, string targetAgent) => Task.FromResult(false);
    public Task<string?> PromptPostSessionAsync() => Task.FromResult<string?>(null);
}
