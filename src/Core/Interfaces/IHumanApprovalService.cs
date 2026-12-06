namespace fuseraft.Core.Interfaces;

/// <summary>
/// Pauses orchestration to request input from a human operator.
/// Implementations handle console, Slack, Teams, or other delivery mechanisms.
/// </summary>
public interface IHumanApprovalService
{
    /// <summary>
    /// Prompts the user after each agent turn (--hitl mode).
    /// Returns null to continue, "\x00" to quit, or a non-empty string to inject as a redirect.
    /// </summary>
    Task<string?> PromptContinueAsync();

    /// <summary>
    /// Prompts the user when an agent is stuck on a validator and cannot proceed without help.
    /// Returns a redirect message to inject, or null to abort the session.
    /// </summary>
    Task<string?> PromptRedirectAsync(string agentName);

    /// <summary>
    /// Prompts the user when a validator has blocked an agent for too many consecutive turns,
    /// displaying the validator name, failure count, and last error. Returns a redirect message
    /// to inject, or null to pause the session.
    /// </summary>
    Task<string?> PromptValidatorStuckAsync(string agentName, string validatorName, int consecutiveFailures, string lastError);

    /// <summary>
    /// Prompts the user when an agent emits BLOCKED, displaying the blocker reason and
    /// asking for a resolution message to inject. Returns the message, or null to pause.
    /// </summary>
    Task<string?> PromptBlockerResolutionAsync(string agentName, string blockerMessage);

    /// <summary>
    /// Prompts for explicit approval before a route fires.
    /// Returns true if approved; false blocks the route and re-invokes the source agent.
    /// </summary>
    Task<bool> PromptRouteApprovalAsync(string keyword, string sourceAgent, string targetAgent);

    /// <summary>
    /// Shown once after the orchestrator terminates normally (termination condition met or
    /// max iterations reached) in --hitl mode.  Gives the user a chance to inject a follow-up
    /// message and keep the session alive instead of exiting silently.
    /// Returns null to exit, "\x00" to quit explicitly, or a non-empty string to inject.
    /// </summary>
    Task<string?> PromptPostSessionAsync();

    /// <summary>
    /// Called before a shell command executes in --hitl mode.
    /// Returns true to allow the command, false to block it (the plugin returns [DENIED]).
    /// </summary>
    Task<bool> PromptShellCommandAsync(string command);

    /// <summary>
    /// Called before a FileSystem, Git, or Http write/delete tool call executes in --hitl mode —
    /// the same gate <see cref="PromptShellCommandAsync"/> provides for Shell, generalized to
    /// the other mutating plugins. <paramref name="plugin"/> is the owning plugin name
    /// ("FileSystem"/"Git"/"Http"), <paramref name="action"/> is the tool name (e.g.
    /// "write_file", "git_push", "http_post"), and <paramref name="detail"/> is a short
    /// human-readable target (a resolved path, a "src → dst" pair, or a URL).
    /// Returns true to allow the call, false to block it (the plugin returns [DENIED]).
    /// </summary>
    Task<bool> PromptToolActionAsync(string plugin, string action, string detail);

    /// <summary>
    /// Called before a FileSystem <c>write_file</c> or <c>patch_file</c> call executes in
    /// --hitl mode, once the final content that will be written is known (after
    /// normalization/validation) — the write/patch-specific counterpart to
    /// <see cref="PromptToolActionAsync"/>, carrying the actual before/after content so
    /// implementations can render a diff instead of a bare path. <paramref name="action"/>
    /// is "write_file" or "patch_file", <paramref name="path"/> the resolved file path,
    /// <paramref name="oldContent"/> the file's current content (empty string for a new
    /// file), and <paramref name="newContent"/> the content about to be written.
    /// Returns true to allow the call, false to block it (the plugin returns [DENIED]).
    /// </summary>
    Task<bool> PromptFileWriteAsync(string action, string path, string oldContent, string newContent);

    /// <summary>
    /// <see cref="PromptShellCommandAsync(string)"/>, also offering what <paramref name="offer"/> holds: "always" or
    /// "never" for a kind of action ("commands using npm"), and why a policy asks. Services with no way to offer
    /// them answer yes or no.
    /// </summary>
    async Task<ApprovalAnswer> PromptShellCommandAsync(string command, ApprovalOffer offer) =>
        await PromptShellCommandAsync(command) ? ApprovalAnswer.Yes : ApprovalAnswer.No;

    /// <summary><see cref="PromptToolActionAsync(string, string, string)"/>, also offering what <paramref name="offer"/> holds.</summary>
    async Task<ApprovalAnswer> PromptToolActionAsync(string plugin, string action, string detail, ApprovalOffer offer) =>
        await PromptToolActionAsync(plugin, action, detail) ? ApprovalAnswer.Yes : ApprovalAnswer.No;

    /// <summary><see cref="PromptFileWriteAsync(string, string, string, string)"/>, also offering what <paramref name="offer"/> holds.</summary>
    async Task<ApprovalAnswer> PromptFileWriteAsync(string action, string path, string oldContent, string newContent, ApprovalOffer offer) =>
        await PromptFileWriteAsync(action, path, oldContent, newContent) ? ApprovalAnswer.Yes : ApprovalAnswer.No;

    /// <summary>
    /// Prompts the human operator to review a Magentic manager-generated plan.
    /// Called when <c>Selection.Magentic.EnablePlanReview</c> is true.
    /// Returns null to approve the plan as-is, or a non-empty string as revision feedback
    /// which is fed back to the manager for replanning.
    /// </summary>
    Task<string?> PromptPlanReviewAsync(string planText);

    /// <summary>False where no one can answer a question (piped stdin, the webview, serve), so the ask_user tool isn't offered.</summary>
    bool CanAskQuestions => false;

    /// <summary>
    /// Asks the user a multiple-choice question for the ask_user tool. With <paramref name="allowOther"/>,
    /// the user may type an answer that isn't one of <paramref name="options"/>.
    /// Returns the answer, or null if the user dismissed the question.
    /// </summary>
    Task<string?> PromptQuestionAsync(string question, IReadOnlyList<string> options, bool allowOther, CancellationToken ct) =>
        Task.FromResult<string?>(null);
}

/// <summary>
/// How an approval was answered: no, yes this once, yes from now on for what the prompt's "always" covers, or no from
/// now on for what its "never" covers.
/// </summary>
public enum ApprovalAnswer { No, Yes, Always, Never }

/// <summary>
/// What an approval prompt offers besides yes and no. <paramref name="Always"/> and <paramref name="Never"/> describe
/// what each answer would cover ("commands using npm"), null when that answer isn't offered. <paramref name="Reason"/>
/// is why an approval policy asked, null when no policy is set.
/// </summary>
public sealed record ApprovalOffer(string? Always = null, string? Never = null, string? Reason = null)
{
    public static readonly ApprovalOffer None = new();
}
