using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Interfaces;
using Microsoft.Extensions.AI;

namespace fuseraft.Cli;

/// <summary>
/// Human approval service for the JSON bridges (<c>fuseraft repl --vscode</c>, <c>fuseraft run --bridge</c>).
/// <see cref="ConsoleHumanApprovalService"/> writes prompts via <c>AnsiConsole</c>/<c>Console.ReadLine</c>,
/// which the webview's JSON-line parser silently discards (non-JSON stdout) and can never answer
/// (it only ever writes JSON messages to stdin) — so under <c>/hitl on</c> every shell command
/// would appear to hang with no visible prompt and then resolve as denied. This service instead
/// emits an <c>approval_request</c> JSONL event the webview renders as an inline approve/deny UI,
/// and blocks for the matching <c>approval_response</c> JSONL reply (see
/// <see cref="ReplStdinPump.ReadApprovalResponseAsync"/>).
/// </summary>
/// <param name="questions">
/// Whether the webview answers <c>question</c> events (ask_user). An extension that predates them would
/// never reply and the turn would hang, so the extension opts in with <see cref="QuestionsEnvVar"/>.
/// </param>
/// <param name="promptRoutes">
/// Whether route approvals are asked over the bridge (<c>run --bridge</c>). The REPL has no routes to approve.
/// </param>
public sealed class JsonBridgeHumanApprovalService(ReplStdinPump stdinPump, bool questions = false, bool promptRoutes = false) : IHumanApprovalService
{
    /// <summary>Set to "1" by an extension that renders <c>question</c> events and replies with <c>question_response</c>.</summary>
    public const string QuestionsEnvVar = "FUSERAFT_VSCODE_QUESTIONS";

    public bool CanAskQuestions => questions;

    public async Task<string?> PromptQuestionAsync(string question, IReadOnlyList<string> options, bool allowOther, CancellationToken ct)
    {
        return await stdinPump.ReadQuestionResponseAsync(ct,
            () => ReplJsonBridge.Emit(new { type = "question", question, options, allowOther }));
    }

    public Task<bool> PromptShellCommandAsync(string command) => AskShellAsync(command);

    public Task<bool> PromptToolActionAsync(string plugin, string action, string detail) => AskToolAsync(plugin, action, detail);

    public Task<bool> PromptFileWriteAsync(string action, string path, string oldContent, string newContent) =>
        AskFileWriteAsync(action, path, oldContent, newContent);

    // A client offers "always" and "never" only when the request carries their labels, and answers them with
    // approval_response's "answer"; the approval policy's reason rides along as "reason".
    public Task<ApprovalAnswer> PromptShellCommandAsync(string command, ApprovalOffer offer) =>
        stdinPump.ReadApprovalAnswerAsync(() => ReplJsonBridge.Emit(new
        {
            type = "approval_request", kind = "shell_command", command, callId = CurrentCallId(),
            reason = offer.Reason, always = offer.Always, never = offer.Never,
        }));

    public Task<ApprovalAnswer> PromptToolActionAsync(string plugin, string action, string detail, ApprovalOffer offer) =>
        stdinPump.ReadApprovalAnswerAsync(() => ReplJsonBridge.Emit(new
        {
            type = "approval_request", kind = "tool_action", plugin, action, detail, callId = CurrentCallId(),
            reason = offer.Reason, always = offer.Always, never = offer.Never,
        }));

    public Task<ApprovalAnswer> PromptFileWriteAsync(string action, string path, string oldContent, string newContent, ApprovalOffer offer) =>
        stdinPump.ReadApprovalAnswerAsync(() => ReplJsonBridge.Emit(new
        {
            type = "approval_request", kind = "file_write", plugin = "FileSystem", action, path, oldContent, newContent,
            callId = CurrentCallId(), reason = offer.Reason, always = offer.Always, never = offer.Never,
        }));

    // The tool call being approved, so a client can tie the prompt to the tool_call event it already showed.
    private static string? CurrentCallId() => FunctionInvokingChatClient.CurrentContext?.CallContent.CallId;

    private Task<bool> AskShellAsync(string command) =>
        stdinPump.ReadApprovalResponseAsync(
            () => ReplJsonBridge.Emit(new { type = "approval_request", kind = "shell_command", command }));

    private Task<bool> AskToolAsync(string plugin, string action, string detail) =>
        stdinPump.ReadApprovalResponseAsync(
            () => ReplJsonBridge.Emit(new { type = "approval_request", kind = "tool_action", plugin, action, detail }));

    private Task<bool> AskFileWriteAsync(string action, string path, string oldContent, string newContent) =>
        stdinPump.ReadApprovalResponseAsync(() => ReplJsonBridge.Emit(new
        {
            type = "approval_request", kind = "file_write", plugin = "FileSystem", action, path, oldContent, newContent,
        }));

    // The REPL's /hitl mode only gates Shell/FileSystem/Git/Http mutating calls (see
    // ShellPlugin's approveCommand hook and FileSystemPlugin/GitPlugin/HttpPlugin's
    // approveAction hook in ReplCommand.cs) — none of the prompts below are reachable from the
    // webview today. They default to the same "no human available" behavior as
    // NonInteractiveHumanApprovalService rather than blocking on a console prompt the webview
    // has no UI for and could never answer.
    public Task<string?> PromptContinueAsync() => Task.FromResult<string?>(null);

    public Task<string?> PromptRedirectAsync(string agentName) => Task.FromResult<string?>(null);

    public Task<string?> PromptValidatorStuckAsync(
        string agentName, string validatorName, int consecutiveFailures, string lastError) =>
        Task.FromResult<string?>(null);

    public Task<string?> PromptBlockerResolutionAsync(string agentName, string blockerMessage) =>
        Task.FromResult<string?>(null);

    public async Task<bool> PromptRouteApprovalAsync(string keyword, string sourceAgent, string targetAgent)
    {
        if (!promptRoutes) return true;
        return await stdinPump.ReadApprovalResponseAsync(
            () => ReplJsonBridge.Emit(new { type = "approval_request", kind = "route_approval", keyword, sourceAgent, targetAgent }));
    }

    public Task<string?> PromptPostSessionAsync() => Task.FromResult<string?>(null);

    public Task<string?> PromptPlanReviewAsync(string planText) => Task.FromResult<string?>(null);
}
