using fuseraft.Core.Interfaces;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>Passes every question to <paramref name="inner"/>, first running the approvalRequested hooks for the ones a tool asks.</summary>
internal sealed class HookedApprovalService(IHumanApprovalService inner) : IHumanApprovalService
{
    /// <summary>Set once the session's hooks are known; null runs none.</summary>
    public ReplHooks? Hooks { get; set; }

    private void Asked(string kind, string summary) => Hooks?.ApprovalRequested(kind, summary);

    public Task<string?> PromptContinueAsync() => inner.PromptContinueAsync();
    public Task<string?> PromptRedirectAsync(string agentName) => inner.PromptRedirectAsync(agentName);
    public Task<string?> PromptValidatorStuckAsync(string agentName, string validatorName, int consecutiveFailures, string lastError) =>
        inner.PromptValidatorStuckAsync(agentName, validatorName, consecutiveFailures, lastError);
    public Task<string?> PromptBlockerResolutionAsync(string agentName, string blockerMessage) => inner.PromptBlockerResolutionAsync(agentName, blockerMessage);
    public Task<bool> PromptRouteApprovalAsync(string keyword, string sourceAgent, string targetAgent) =>
        inner.PromptRouteApprovalAsync(keyword, sourceAgent, targetAgent);
    public Task<string?> PromptPostSessionAsync() => inner.PromptPostSessionAsync();

    public Task<bool> PromptShellCommandAsync(string command)
    {
        Asked("shell", command);
        return inner.PromptShellCommandAsync(command);
    }

    public Task<bool> PromptToolActionAsync(string plugin, string action, string detail)
    {
        Asked("tool", $"{plugin} {action}");
        return inner.PromptToolActionAsync(plugin, action, detail);
    }

    public Task<bool> PromptFileWriteAsync(string action, string path, string oldContent, string newContent)
    {
        Asked("file", $"{action} {path}");
        return inner.PromptFileWriteAsync(action, path, oldContent, newContent);
    }

    public Task<ApprovalAnswer> PromptShellCommandAsync(string command, ApprovalOffer offer)
    {
        Asked("shell", command);
        return inner.PromptShellCommandAsync(command, offer);
    }

    public Task<ApprovalAnswer> PromptToolActionAsync(string plugin, string action, string detail, ApprovalOffer offer)
    {
        Asked("tool", $"{plugin} {action}");
        return inner.PromptToolActionAsync(plugin, action, detail, offer);
    }

    public Task<ApprovalAnswer> PromptFileWriteAsync(string action, string path, string oldContent, string newContent, ApprovalOffer offer)
    {
        Asked("file", $"{action} {path}");
        return inner.PromptFileWriteAsync(action, path, oldContent, newContent, offer);
    }

    public bool CanAskQuestions => inner.CanAskQuestions;

    public Task<string?> PromptQuestionAsync(string question, IReadOnlyList<string> options, bool allowOther, CancellationToken ct)
    {
        Asked("question", question);
        return inner.PromptQuestionAsync(question, options, allowOther, ct);
    }
}
