using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Display;
using fuseraft.Core.Interfaces;
using Spectre.Console;

namespace fuseraft.Cli;

/// <summary>
/// Console-based human approval service — reads y/n and free-form redirects from stdin.
/// </summary>
/// <remarks>
/// Questions go through <see cref="ReplInput"/>, so the full-screen REPL asks them in its panel.
/// Every prompt method wraps its console output and blocking <c>Console.ReadLine()</c> in
/// <see cref="ReplConsole.SuspendSpinner"/>. Without it, a REPL turn's background "fusing…"
/// spinner (which redraws on its own 80ms timer, uncoordinated with anything else touching
/// the console) silently erases and overwrites the prompt on its very next tick — the process
/// is still correctly blocked waiting for input, but a real user sees no visible question, just
/// what looks like an indefinite hang. See <see cref="ReplConsole.SuspendSpinner"/>'s doc
/// comment for how this was diagnosed. Harmless to call from a context with no spinner (e.g. a
/// non-interactive orchestration caller that still wires up console approval).
/// </remarks>
public sealed class ConsoleHumanApprovalService : IHumanApprovalService
{
    public Task<string?> PromptContinueAsync()
    {
        using var _ = ReplConsole.SuspendSpinner();

        var input = ReplInput.ReadLine("[dim]  ↩ Enter or y to continue  ·  type a message to redirect  ·  q to stop:[/]  ")?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(input)) return Task.FromResult<string?>(null);
        if (input.Equals("q", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("quit", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult<string?>("\x00");

        // Treat affirmative short inputs as "continue" so that a 'y' typed for
        // a preceding shell-approval prompt that was consumed before the user could
        // respond doesn't accidentally inject "y" as a redirect message.
        if (input.Equals("y", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("yes", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult<string?>(null);

        return Task.FromResult<string?>(input);
    }

    public Task<string?> PromptRedirectAsync(string agentName)
    {
        using var _ = ReplConsole.SuspendSpinner();

        var input = ReplInput.ReadLine(
            $"[bold]Redirect {Markup.Escape(agentName)}[/] " +
            $"[dim](Enter to pause session):[/]  ")?.Trim() ?? string.Empty;
        return Task.FromResult<string?>(string.IsNullOrEmpty(input) ? null : input);
    }

    public Task<string?> PromptValidatorStuckAsync(string agentName, string validatorName, int consecutiveFailures, string lastError)
    {
        using var _ = ReplConsole.SuspendSpinner();

        const int MaxErrorChars = 800;
        var error = lastError.Length > MaxErrorChars
            ? lastError[..MaxErrorChars] + "\n…(truncated)"
            : lastError;

        AnsiConsole.MarkupLine($"\n[bold {ThemeDetector.Warning}]⏸ HITL intervention required.[/]");
        AnsiConsole.MarkupLine("[dim]─────────────────────────────────────────[/]");
        AnsiConsole.MarkupLine($"  Agent:     [bold]{Markup.Escape(agentName)}[/]");
        AnsiConsole.MarkupLine($"  Validator: [bold]{Markup.Escape(validatorName)}[/] ({consecutiveFailures} consecutive failures)\n");
        AnsiConsole.MarkupLine(Markup.Escape(error));
        AnsiConsole.MarkupLine("[dim]─────────────────────────────────────────[/]");
        var input = ReplInput.ReadLine("[dim]Type a message to redirect the agent  ·  press Enter to pause:[/]  ")?.Trim() ?? string.Empty;
        return Task.FromResult<string?>(string.IsNullOrEmpty(input) ? null : input);
    }

    public Task<string?> PromptBlockerResolutionAsync(string agentName, string blockerMessage)
    {
        using var _ = ReplConsole.SuspendSpinner();

        const int MaxReasonChars = 800;
        var reason = blockerMessage.Length > MaxReasonChars
            ? blockerMessage[..MaxReasonChars] + "\n…(truncated)"
            : blockerMessage;

        AnsiConsole.MarkupLine($"\n[bold {ThemeDetector.Warning}]⏸ Agent blocked — intervention required.[/]");
        AnsiConsole.MarkupLine("[dim]─────────────────────────────────────────[/]");
        AnsiConsole.MarkupLine($"  Agent: [bold]{Markup.Escape(agentName)}[/]\n");
        AnsiConsole.MarkupLine(Markup.Escape(reason));
        AnsiConsole.MarkupLine("[dim]─────────────────────────────────────────[/]");
        var input = ReplInput.ReadLine("[dim]Type a message to unblock the agent  ·  press Enter to pause:[/]  ")?.Trim() ?? string.Empty;
        return Task.FromResult<string?>(string.IsNullOrEmpty(input) ? null : input);
    }

    public async Task<bool> PromptShellCommandAsync(string command) =>
        await PromptShellCommandAsync(command, ApprovalOffer.None) is ApprovalAnswer.Yes or ApprovalAnswer.Always;

    public Task<ApprovalAnswer> PromptShellCommandAsync(string command, ApprovalOffer offer)
    {
        using var _ = ReplConsole.SuspendSpinner();

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[{ThemeDetector.Warning}]⏸ Shell command requested:[/]");
        AnsiConsole.MarkupLine($"  [dim]{Markup.Escape(command)}[/]");
        ShowReason(offer);
        var answer = ReplInput.Approve("Allow?", offer);
        AnsiConsole.MarkupLine(Allowed(answer) ? "[dim]Command allowed.[/]" : "[dim]Command blocked.[/]");
        return Task.FromResult(answer);
    }

    public async Task<bool> PromptToolActionAsync(string plugin, string action, string detail) =>
        await PromptToolActionAsync(plugin, action, detail, ApprovalOffer.None) is ApprovalAnswer.Yes or ApprovalAnswer.Always;

    public Task<ApprovalAnswer> PromptToolActionAsync(string plugin, string action, string detail, ApprovalOffer offer)
    {
        using var _ = ReplConsole.SuspendSpinner();

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[{ThemeDetector.Warning}]⏸ {Markup.Escape(plugin)} action requested:[/]");
        AnsiConsole.MarkupLine($"  [dim]{Markup.Escape(action)} — {Markup.Escape(detail)}[/]");
        ShowReason(offer);
        var answer = ReplInput.Approve("Allow?", offer);
        AnsiConsole.MarkupLine(Allowed(answer) ? "[dim]Action allowed.[/]" : "[dim]Action blocked.[/]");
        return Task.FromResult(answer);
    }

    public async Task<bool> PromptFileWriteAsync(string action, string path, string oldContent, string newContent) =>
        await PromptFileWriteAsync(action, path, oldContent, newContent, ApprovalOffer.None) is ApprovalAnswer.Yes or ApprovalAnswer.Always;

    public Task<ApprovalAnswer> PromptFileWriteAsync(string action, string path, string oldContent, string newContent, ApprovalOffer offer)
    {
        using var _ = ReplConsole.SuspendSpinner();

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[{ThemeDetector.Warning}]⏸ FileSystem action requested:[/] [dim]{Markup.Escape(action)}[/]");
        AnsiConsole.Write(DiffRenderer.Render(DisplayPath.Relative(path, Directory.GetCurrentDirectory()), oldContent, newContent));
        ReplInput.Screen?.Keep($"{action} {path}", Tui.UnifiedDiff.Build(oldContent, newContent).Text, diff: true);
        ShowReason(offer);
        var answer = ReplInput.Approve("Allow?", offer);
        AnsiConsole.MarkupLine(Allowed(answer) ? "[dim]Action allowed.[/]" : "[dim]Action blocked.[/]");
        return Task.FromResult(answer);
    }

    private static bool Allowed(ApprovalAnswer answer) => answer is ApprovalAnswer.Yes or ApprovalAnswer.Always;

    private static void ShowReason(ApprovalOffer offer)
    {
        if (offer.Reason is { Length: > 0 } reason)
            AnsiConsole.MarkupLine($"  [{ThemeDetector.Warning}]policy:[/] [dim]{Markup.Escape(reason)}[/]");
    }

    public Task<string?> PromptPostSessionAsync()
    {
        using var _ = ReplConsole.SuspendSpinner();

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[dim]  Session complete.[/]");
        var input = ReplInput.ReadLine("[dim]  Type a follow-up message to continue  ·  press Enter to exit:[/]  ")?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(input)) return Task.FromResult<string?>(null);
        return Task.FromResult<string?>(input);
    }

    public Task<bool> PromptRouteApprovalAsync(string keyword, string sourceAgent, string targetAgent)
    {
        using var _ = ReplConsole.SuspendSpinner();

        AnsiConsole.MarkupLine(
            $"\n[bold {ThemeDetector.Warning}]⏸ Route approval required.[/]\n" +
            $"  From:    [bold]{Markup.Escape(sourceAgent)}[/]\n" +
            $"  To:      [bold]{Markup.Escape(targetAgent)}[/]\n" +
            $"  Keyword: [bold]{Markup.Escape(keyword)}[/]\n");
        return Task.FromResult(ReplInput.Confirm("[dim]Approve? (y/N):[/]  "));
    }

    public bool CanAskQuestions => true;

    public async Task<string?> PromptQuestionAsync(string question, IReadOnlyList<string> options, bool allowOther, CancellationToken ct)
    {
        using var _ = ReplConsole.SuspendSpinner();

        const string other = "Something else (type an answer)";
        const string skip  = "Skip (let the agent decide)";
        AnsiConsole.WriteLine();
        // Dismissing the TUI's picker with Esc is the same as skipping.
        var choice = await ReplInput.SelectAsync(
            $"[bold {ThemeDetector.Warning}]? {Markup.Escape(question)}[/]",
            allowOther ? [.. options, other, skip] : [.. options, skip], ct) ?? skip;

        if (choice == skip)
        {
            AnsiConsole.MarkupLine("[dim]  Skipped.[/]");
            return null;
        }
        if (choice == other)
        {
            var typed = ReplInput.ReadLine("[dim]  Your answer:[/]  ")?.Trim();
            return string.IsNullOrEmpty(typed) ? null : typed;
        }
        AnsiConsole.MarkupLine($"[dim]  → {Markup.Escape(choice)}[/]");
        return choice;
    }

    public Task<string?> PromptPlanReviewAsync(string planText)
    {
        using var _ = ReplConsole.SuspendSpinner();

        AnsiConsole.MarkupLine($"\n[bold {ThemeDetector.Warning}]⏸ Magentic Plan Review[/]");
        AnsiConsole.MarkupLine("[dim]─────────────────────────────────────────[/]");
        AnsiConsole.MarkupLine(Markup.Escape(planText));
        AnsiConsole.MarkupLine("[dim]─────────────────────────────────────────[/]");
        var input = ReplInput.ReadLine("[dim]Press Enter to approve  ·  type feedback to request revisions:[/]  ")?.Trim() ?? string.Empty;
        return Task.FromResult<string?>(string.IsNullOrEmpty(input) ? null : input);
    }
}
