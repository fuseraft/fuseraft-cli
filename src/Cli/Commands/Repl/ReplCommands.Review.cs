using System.Diagnostics;
using System.Text;
using Spectre.Console;

namespace fuseraft.Cli.Commands.Repl;

internal static partial class ReplCommands
{
    // Past this a diff is cut, and the reviewer is told how to read the rest itself.
    internal const int MaxReviewDiffChars = 80_000;
    private const int MaxDiffLinesShown = 2_000;

    /// <summary>What <c>/review</c> or <c>/diff</c> looks at: a description, and the git diff arguments that show it.</summary>
    internal sealed record DiffTarget(string Label, string[] DiffArgs, bool IncludeUntracked, string? Focus);

    /// <summary>
    /// Reads <c>/review</c>'s arguments: <c>--staged</c>, <c>--base &lt;ref&gt;</c>, <c>--commit &lt;sha&gt;</c>, and
    /// anything else as what to focus on. With no target: uncommitted changes, or the branch against its base when clean.
    /// </summary>
    internal static DiffTarget? ResolveDiffTarget(string cwd, string arg, out string? error)
    {
        error = null;
        var words = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? baseRef = null, commit = null;
        var staged = false;
        var focus = new List<string>();
        for (var i = 0; i < words.Length; i++)
        {
            switch (words[i])
            {
                case "--staged": staged = true; break;
                case "--base" when i + 1 < words.Length: baseRef = words[++i]; break;
                case "--commit" when i + 1 < words.Length: commit = words[++i]; break;
                default: focus.Add(words[i]); break;
            }
        }
        var focusText = focus.Count > 0 ? string.Join(' ', focus) : null;

        if (Git(cwd, "rev-parse", "--is-inside-work-tree").Exit != 0)
        {
            error = "This folder isn't in a git repository.";
            return null;
        }
        if (commit is not null)
            return Verified(cwd, commit, out error) ? new($"commit {commit}", ["show", "--format=commit %H%n%s%n%n%b", commit], false, focusText) : null;
        if (baseRef is not null)
            return Verified(cwd, baseRef, out error) ? new($"this branch against {baseRef}", ["diff", $"{baseRef}...HEAD"], false, focusText) : null;
        if (staged)
            return new("staged changes", ["diff", "--cached"], false, focusText);

        var hasHead = Git(cwd, "rev-parse", "--verify", "-q", "HEAD").Exit == 0;
        if (Git(cwd, "status", "--porcelain").Out.Trim().Length > 0)
            return new("uncommitted changes", hasHead ? ["diff", "HEAD"] : ["diff", "--cached"], true, focusText);

        var defaultBase = DefaultBranch(cwd);
        var current = Git(cwd, "rev-parse", "--abbrev-ref", "HEAD").Out.Trim();
        if (defaultBase is null || current == defaultBase || $"origin/{current}" == defaultBase)
        {
            error = "Nothing to review: no uncommitted changes, and this is the default branch. Try /review --commit <sha> or --base <ref>.";
            return null;
        }
        return new($"this branch against {defaultBase}", ["diff", $"{defaultBase}...HEAD"], false, focusText);
    }

    private static bool Verified(string cwd, string reference, out string? error)
    {
        error = Git(cwd, "rev-parse", "--verify", "-q", reference + "^{commit}").Exit == 0 ? null : $"'{reference}' isn't a commit or branch here.";
        return error is null;
    }

    private static string? DefaultBranch(string cwd)
    {
        var origin = Git(cwd, "rev-parse", "--abbrev-ref", "origin/HEAD");
        if (origin.Exit == 0 && origin.Out.Trim() is { Length: > 0 } o && o != "origin/HEAD") return o;
        foreach (var name in new[] { "main", "master" })
            if (Git(cwd, "rev-parse", "--verify", "-q", name).Exit == 0) return name;
        return null;
    }

    /// <summary>The diff text for <paramref name="target"/>, with new untracked files listed (and shown) when it covers them.</summary>
    internal static string DiffText(string cwd, DiffTarget target, string? path = null)
    {
        var args = path is null ? target.DiffArgs : [.. target.DiffArgs, "--", path];
        var sb = new StringBuilder(Git(cwd, args).Out);
        if (target.IncludeUntracked)
        {
            var untracked = Git(cwd, path is null ? ["ls-files", "--others", "--exclude-standard"] : ["ls-files", "--others", "--exclude-standard", "--", path])
                .Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var file in untracked)
            {
                // A new file's diff against nothing; exit 1 just means "differs".
                var added = Git(cwd, "diff", "--no-index", "--", OperatingSystem.IsWindows() ? "NUL" : "/dev/null", file).Out;
                sb.Append(added.Length > 0 ? added : $"new file: {file}\n");
            }
        }
        return sb.ToString();
    }

    internal static (int Exit, string Out) Git(string cwd, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) start.ArgumentList.Add(a);
            start.Environment["GIT_PAGER"] = "cat";
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30_000)) { try { p.Kill(true); } catch { } return (-1, ""); }
            return (p.ExitCode, output.Result);
        }
        catch { return (-1, ""); }
    }

    // -------------------------------------------------------------------------
    // /diff
    // -------------------------------------------------------------------------

    private static CommandResult CmdDiff(ReplSessionContext ctx, string arg)
    {
        var target = ResolveDiffTarget(ctx.Cwd, "", out var error);
        if (target is null || target.Label != "uncommitted changes")
        {
            var msg = error is not null && !error.StartsWith("Nothing", StringComparison.Ordinal) ? error : "No uncommitted changes.";
            if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "text", text = msg });
            else AnsiConsole.MarkupLine($"[dim]{Markup.Escape(msg)}[/]");
            return CommandResult.Continue;
        }
        var path = string.IsNullOrWhiteSpace(arg) ? null : arg.Trim();
        var diff = DiffText(ctx.Cwd, target, path).TrimEnd();
        if (diff.Length == 0)
        {
            AnsiConsole.MarkupLine(path is null ? "[dim]No uncommitted changes.[/]" : $"[dim]No uncommitted changes in {Markup.Escape(path)}.[/]");
            return CommandResult.Continue;
        }
        var lines = diff.Split('\n');
        var shown = lines.Length > MaxDiffLinesShown ? lines[..MaxDiffLinesShown] : lines;
        var more  = lines.Length > MaxDiffLinesShown ? $"… {lines.Length - MaxDiffLinesShown:N0} more lines (git diff shows them all)" : null;

        if (ctx.JsonMode)
        {
            ReplJsonBridge.Emit(new { type = "text", text = $"```diff\n{string.Join('\n', shown)}\n```" + (more is null ? "" : $"\n{more}") });
            return CommandResult.Continue;
        }
        foreach (var line in shown)
        {
            var style = line.StartsWith("+++") || line.StartsWith("---") || line.StartsWith("diff ") || line.StartsWith("index ") ? "bold"
                : line.StartsWith('+') ? "green"
                : line.StartsWith('-') ? "red"
                : line.StartsWith("@@") ? "cyan"
                : null;
            AnsiConsole.MarkupLine(style is null ? Markup.Escape(line) : $"[{style}]{Markup.Escape(line)}[/]");
        }
        if (more is not null) AnsiConsole.MarkupLine($"[dim]{Markup.Escape(more)}[/]");
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /review
    // -------------------------------------------------------------------------

    /// <summary>The reviewer's task: the rules, the project's own review notes, what to focus on, and the diff.</summary>
    internal static string BuildReviewPrompt(DiffTarget target, string diff, string? projectRules)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Review {target.Label} in this repository for real problems: bugs, wrong behavior, security holes, data loss, race conditions, missed edge cases, and broken error handling. Don't report style, naming or formatting.");
        sb.AppendLine("You can read files and run read-only commands to check how the changed code is used. Don't change anything.");
        sb.AppendLine();
        sb.AppendLine("Report each finding, most severe first, as:");
        sb.AppendLine("N. [high|medium|low] path:line — the problem; a concrete case where it goes wrong; the fix.");
        sb.AppendLine("Only report what you verified against the code. If you find nothing, say \"No issues found.\" and what you checked.");
        if (!string.IsNullOrWhiteSpace(projectRules))
            sb.AppendLine().AppendLine("This project's review rules:").AppendLine(projectRules.Trim());
        if (target.Focus is { } focus)
            sb.AppendLine().AppendLine($"Focus on: {focus}");
        sb.AppendLine();
        var cut = diff.Length > MaxReviewDiffChars;
        sb.AppendLine($"The change (git {string.Join(' ', target.DiffArgs)}){(cut ? $", cut at {MaxReviewDiffChars:N0} characters: run that command to read the rest" : "")}:");
        sb.AppendLine("```diff").AppendLine(cut ? diff[..MaxReviewDiffChars] : diff).AppendLine("```");
        return sb.ToString();
    }

    /// <summary>The review notes in <c>.fuseraft/review.md</c> (the project's) and <c>~/.fuseraft/review.md</c> (yours).</summary>
    internal static string? ReviewRules(string cwd)
    {
        var files = new[] { Path.Combine(cwd, ".fuseraft", "review.md"), Path.Combine(fuseraft.Core.FuseraftPaths.GlobalRoot, "review.md") };
        var texts = files.Where(File.Exists).Select(f => { try { return File.ReadAllText(f).Trim(); } catch { return ""; } })
            .Where(t => t.Length > 0).ToList();
        return texts.Count == 0 ? null : string.Join("\n\n", texts);
    }

    private static async Task<CommandResult> CmdReviewAsync(ReplSessionContext ctx, string arg, CancellationToken cancellationToken)
    {
        if (ctx.Subagent is null)
        {
            AnsiConsole.MarkupLine("[dim]/review needs the subagent tools (not available with --no-tools).[/]");
            return CommandResult.Continue;
        }
        var target = ResolveDiffTarget(ctx.Cwd, arg, out var error);
        if (target is null)
        {
            if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "text", text = error });
            else AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(error ?? "Nothing to review.")}[/]");
            return CommandResult.Continue;
        }
        var diff = DiffText(ctx.Cwd, target);
        if (diff.Trim().Length == 0)
        {
            AnsiConsole.MarkupLine($"[dim]No changes in {Markup.Escape(target.Label)}.[/]");
            return CommandResult.Continue;
        }

        if (!ctx.JsonMode) AnsiConsole.MarkupLine($"[dim]Reviewing {Markup.Escape(target.Label)}…[/]");
        var spinCts  = ctx.JsonMode ? null : new CancellationTokenSource();
        var spinTask = spinCts is not null ? ReplConsole.RunSpinnerAsync("reviewing…", spinCts.Token) : Task.CompletedTask;
        var started  = false;
        async Task StopSpinner()
        {
            if (spinCts is null || spinCts.IsCancellationRequested) return;
            spinCts.Cancel();
            await spinTask;
            ReplConsole.ClearSpinnerLine();
        }

        try
        {
            var (report, inputTok, outputTok) = await ctx.Subagent.ExploreStreamingAsync(
                BuildReviewPrompt(target, diff, ReviewRules(ctx.Cwd)),
                async chunk =>
                {
                    if (!started) { started = true; await StopSpinner(); }
                    if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "token", text = chunk });
                    else await ReplConsole.WriteChunkSmoothAsync(chunk, cancellationToken);
                },
                cancellationToken: cancellationToken);
            ReplConsole.EndStreamedReport();
            ctx.CumulativeInputTokens  += inputTok  ?? 0;
            ctx.CumulativeOutputTokens += outputTok ?? 0;
            await StopSpinner();
            ctx.Hooks?.SubagentStopped("/review", target.Label, report);
            if (ctx.Exec is { } exec) exec.LastReply = report.Trim();
            if (!string.IsNullOrWhiteSpace(report))
            {
                // Your next message carries the findings, so "fix 2" means something to the model.
                ctx.PendingReview = $"Review of {target.Label}:\n{report.Trim()}";
                if (!ctx.JsonMode)
                    AnsiConsole.MarkupLine("\n[dim]Your next message includes these findings, so you can ask to fix any of them.[/]");
            }
            await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/review", target = target.Label });
        }
        catch (OperationCanceledException)
        {
            await StopSpinner();
            AnsiConsole.MarkupLine("[dim](cancelled)[/]");
        }
        catch (Exception ex)
        {
            await StopSpinner();
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
        }
        if (!ctx.JsonMode) AnsiConsole.WriteLine();
        return CommandResult.Continue;
    }
}

internal static partial class ReplCommands
{
    // -------------------------------------------------------------------------
    // /init
    // -------------------------------------------------------------------------

    /// <summary>
    /// The prompt <c>/init</c> sends: explore the project, then write its instruction file, or improve the one there.
    /// The write goes through the usual approval, with its diff.
    /// </summary>
    internal static string BuildInitPrompt(string cwd, fuseraft.Core.Models.Config.InstructionsConfig? config, string arg)
    {
        var name = config?.FileNames is { Count: > 0 } names
            ? names.FirstOrDefault(n => fuseraft.Core.Models.Config.InstructionsConfig.FileNameProblem(n) is null) ?? fuseraft.Core.Models.Config.InstructionsConfig.DefaultFileName
            : fuseraft.Core.Models.Config.InstructionsConfig.DefaultFileName;
        var existing = ProjectInstructions.Files(cwd, config).LastOrDefault(f => Path.GetDirectoryName(f) == Path.GetFullPath(cwd));
        var sb = new StringBuilder();
        sb.AppendLine(existing is null
            ? $"Create {name} in this folder: the instructions an AI coding agent reads before working in this project."
            : $"Improve {Path.GetFileName(existing)} in this folder, the instructions an AI coding agent reads before working in this project. Keep what's still true, fix what isn't, add what's missing, and remove what doesn't help.");
        sb.AppendLine();
        sb.AppendLine("First explore, reading only: the README, build and package files, CI workflows, the folder layout, a few representative source and test files, and any existing agent or contributor docs (CLAUDE.md, .cursorrules, .github/copilot-instructions.md, CONTRIBUTING.md).");
        sb.AppendLine("Then write the file with these sections, each short:");
        sb.AppendLine("- Build and test: the exact commands, including how to run one test.");
        sb.AppendLine("- Layout: where the main parts live, in a few lines.");
        sb.AppendLine("- Conventions: what the code does consistently that an agent would get wrong otherwise (naming, error handling, test style).");
        sb.AppendLine("- Gotchas: anything surprising you found (generated files not to edit, required env vars, slow or flaky steps).");
        sb.AppendLine("Only write what you verified in the files. No generic advice (\"write clean code\"), and nothing an agent could learn from one look at the tree. Aim for under 100 lines.");
        if (!string.IsNullOrWhiteSpace(arg)) sb.AppendLine().AppendLine($"Also: {arg.Trim()}");
        return sb.ToString();
    }

    private static CommandResult CmdInit(ReplSessionContext ctx, string arg) =>
        CommandResult.Send(BuildInitPrompt(ctx.Cwd, ctx.UserCfg?.Instructions, arg));
}

internal static partial class ReplCommands
{
    // -------------------------------------------------------------------------
    // /cost
    // -------------------------------------------------------------------------

    /// <summary>The lines <c>/cost</c> shows: tokens by kind, the dollar total, and why it might be missing or partial.</summary>
    internal static List<string> CostLines(ReplSessionContext ctx)
    {
        var uncached = Math.Max(0, ctx.CumulativeInputTokens - ctx.CumulativeCacheReadTokens - ctx.CumulativeCacheWriteTokens);
        var lines = new List<string>
        {
            $"Input:   {ctx.CumulativeInputTokens:N0} tokens ({ctx.CumulativeCacheReadTokens:N0} from cache, {ctx.CumulativeCacheWriteTokens:N0} written to cache, {uncached:N0} uncached)",
            $"Output:  {ctx.CumulativeOutputTokens:N0} tokens",
        };
        if (ctx.CumulativeCostUsd is { } cost)
            lines.Add($"Cost:    {fuseraft.Infrastructure.Chat.ModelPricing.Format(cost)} at list prices" + (ctx.UnpricedCalls > 0 ? $", leaving out {ctx.UnpricedCalls} call(s) to a model with no price" : ""));
        else
            lines.Add($"Cost:    unknown: no price for {ctx.ModelId}. Add one under \"prices\" in settings.json, e.g. \"{ctx.ModelId}\": {{ \"input\": 3, \"output\": 15 }} (USD per million tokens).");
        return lines;
    }

    private static CommandResult CmdCost(ReplSessionContext ctx)
    {
        var lines = CostLines(ctx);
        if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "text", text = string.Join('\n', lines) });
        else foreach (var line in lines) AnsiConsole.MarkupLine($"[dim]{Markup.Escape(line)}[/]");
        return CommandResult.Continue;
    }
}

internal static partial class ReplCommands
{
    // -------------------------------------------------------------------------
    // /style
    // -------------------------------------------------------------------------

    private static CommandResult CmdStyle(ReplSessionContext ctx, string arg)
    {
        var current = ctx.History.Count > 0 && ctx.History[0].Role == Microsoft.Extensions.AI.ChatRole.System
            ? ReplOutputStyles.Current(ctx.History[0].Text) : ReplOutputStyles.Default;
        void Say(string text, string style = "dim")
        {
            if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "text", text });
            else AnsiConsole.MarkupLine($"[{style}]{Markup.Escape(text)}[/]");
        }

        if (string.IsNullOrWhiteSpace(arg))
        {
            var lines = ReplOutputStyles.All(ctx.Cwd).Select(s =>
                $"{(s.Name == current ? "●" : "○")} {s.Name,-14} {s.Description}{(s.Source == "built-in" ? "" : $"  ({s.Source})")}");
            Say(string.Join('\n', lines.Prepend("Output styles (/style <name> switches this chat; repl.outputStyle sets new chats'):")), "default");
            return CommandResult.Continue;
        }
        if (ReplOutputStyles.Find(ctx.Cwd, arg) is not { } style)
        {
            Say($"No style '{arg.Trim()}'. /style lists them; add your own as ~/.fuseraft/styles/{arg.Trim().ToLowerInvariant()}.md.", "yellow");
            return CommandResult.Continue;
        }
        if (style.Name == current)
        {
            Say($"This chat already uses the {style.Name} style.");
            return CommandResult.Continue;
        }
        var system = ctx.History[0];
        ctx.History[0] = new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.System, ReplOutputStyles.Apply(system.Text, style));
        // The prompt's start changed, so no earlier request is a prefix of the next one.
        ctx.AdaptiveTrimTracker.LastRequests.Clear();
        Say($"Output style: {style.Name}. It applies from your next message.");
        return CommandResult.Continue;
    }
}

internal static partial class ReplCommands
{
    // -------------------------------------------------------------------------
    // /delegate --background, /tasks, /apply
    // -------------------------------------------------------------------------

    private static void Tell(ReplSessionContext ctx, string text, string style = "dim")
    {
        if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "text", text });
        else AnsiConsole.MarkupLine($"[{style}]{Markup.Escape(text)}[/]");
    }

    /// <summary>Reads <c>[--approve edits|all] &lt;task&gt;</c>.</summary>
    internal static (string Approve, string Task, string? Error) ParseBackground(string arg)
    {
        var rest = arg.Trim();
        var approve = "edits";
        if (rest.StartsWith("--approve ", StringComparison.Ordinal))
        {
            var parts = rest["--approve ".Length..].TrimStart().Split(' ', 2);
            approve = parts[0];
            rest = parts.Length > 1 ? parts[1].Trim() : "";
            if (approve is not ("edits" or "all" or "read-only"))
                return (approve, rest, "--approve takes edits, all or read-only.");
        }
        return rest.Length == 0 ? (approve, rest, "Usage: /delegate --background [--approve edits|all] <task>") : (approve, rest, null);
    }

    private static CommandResult CmdDelegateBackground(ReplSessionContext ctx, string arg)
    {
        var (approve, task, error) = ParseBackground(arg);
        if (error is not null) { Tell(ctx, error, "yellow"); return CommandResult.Continue; }
        if (ReplBackgroundTasks.Start(ctx, task, approve, out error) is not { } job)
        {
            Tell(ctx, error ?? "Couldn't start the task.", "red");
            return CommandResult.Continue;
        }
        Tell(ctx, $"Background task {job.Id} started on branch {job.Tree.Branch} ({(approve == "all" ? "edits and commands allowed" : approve == "edits" ? "file edits allowed, commands denied" : "read-only")}). Keep chatting; you'll be told when it finishes. /tasks lists them.");
        return CommandResult.Continue;
    }

    private static BackgroundTask? FindTask(ReplSessionContext ctx, string arg)
    {
        if (!int.TryParse(arg.Trim(), out var id) || ctx.BackgroundTasks.FirstOrDefault(t => t.Id == id) is not { } job)
        {
            Tell(ctx, ctx.BackgroundTasks.Count == 0 ? "No background tasks yet: /delegate --background <task> starts one." : $"No background task '{arg.Trim()}'. /tasks lists them.", "yellow");
            return null;
        }
        return job;
    }

    private static CommandResult CmdTasks(ReplSessionContext ctx, string arg)
    {
        var words = arg.Trim();
        if (words.StartsWith("drop", StringComparison.Ordinal))
        {
            if (FindTask(ctx, words[4..]) is not { } dropped) return CommandResult.Continue;
            if (dropped.Status == "running") { dropped.Status = "stopped"; try { dropped.Process?.Kill(entireProcessTree: true); } catch { } }
            dropped.Status = "dropped";
            Tell(ctx, ReplWorktrees.Remove(dropped.Tree, force: true) is { } failed ? failed : $"Dropped task {dropped.Id} and its worktree.");
            return CommandResult.Continue;
        }
        if (words.Length > 0)
        {
            if (FindTask(ctx, words) is not { } job) return CommandResult.Continue;
            var stat = Directory.Exists(job.Tree.Path) ? ReplWorktrees.Diff(job.Tree, stat: true).TrimEnd() : "";
            Tell(ctx, string.Join('\n', new[]
            {
                $"Task {job.Id} ({job.Status}): {job.Task}",
                $"Branch {job.Tree.Branch} · {job.Tree.Path}",
                job.Error is null ? null : $"Error: {job.Error}",
                job.Reply is null ? null : $"\n{job.Reply.Trim()}",
                stat.Length == 0 ? (job.Status == "running" ? null : "\nNo changes.") : $"\n{stat}",
            }.Where(l => l is not null)), "default");
            return CommandResult.Continue;
        }
        if (ctx.BackgroundTasks.Count == 0)
        {
            Tell(ctx, "No background tasks yet: /delegate --background <task> starts one.");
            return CommandResult.Continue;
        }
        Tell(ctx, string.Join('\n', ctx.BackgroundTasks.Select(t =>
            $"{t.Id,3}  {t.Status,-8} {(DateTime.UtcNow - t.StartedAt).TotalMinutes,4:0}m  {t.Label}")), "default");
        return CommandResult.Continue;
    }

    private static CommandResult CmdApply(ReplSessionContext ctx, string arg)
    {
        if (FindTask(ctx, arg) is not { } job) return CommandResult.Continue;
        if (job.Status == "running") { Tell(ctx, $"Task {job.Id} is still running.", "yellow"); return CommandResult.Continue; }
        if (job.Status is "dropped" or "applied") { Tell(ctx, $"Task {job.Id} was already {job.Status}.", "yellow"); return CommandResult.Continue; }
        if (ReplWorktrees.ApplyTo(job.Tree, ctx.Cwd) is { } error)
        {
            Tell(ctx, $"Couldn't apply task {job.Id}: {error} Its worktree is kept on {job.Tree.Branch}.", "yellow");
            return CommandResult.Continue;
        }
        job.Status = "applied";
        var removed = ReplWorktrees.Remove(job.Tree, force: true);
        Tell(ctx, $"Applied task {job.Id}'s changes to your working tree, staged but not committed: review them with /diff.{(removed is null ? " Its worktree is removed." : $" {removed}")}");
        // The model should know the files changed under it.
        ctx.PendingHookContext = (ctx.PendingHookContext is null ? "" : ctx.PendingHookContext + "\n\n")
            + $"The user applied background task {job.Id} ({job.Task}) to the working tree; files may have changed since you last read them.";
        return CommandResult.Continue;
    }
}
