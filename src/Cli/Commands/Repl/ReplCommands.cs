using fuseraft.Core;
using Spectre.Console;

namespace fuseraft.Cli.Commands.Repl;

internal static partial class ReplCommands
{
    internal static async Task<CommandResult> HandleAsync(
        ReplSessionContext ctx, string command, string arg, CancellationToken cancellationToken)
    {
        switch (command)
        {
            case "/exit":       return CommandResult.Exit;
            case "/help":       LoadCustomCommands(ctx.Cwd); PrintHelp(ctx.JsonMode, arg); return CommandResult.Continue;
            case "/clear":      return await CmdClearAsync(ctx);
            case "/system":     return CmdSystem(ctx, arg);
            case "/tools":      return await CmdToolsAsync(ctx, arg);
            case "/skills":     return await CmdSkillsAsync(ctx, arg, cancellationToken);
            case "/paste":      return CmdPaste(ctx.JsonMode);
            case "/save":       return await CmdSaveAsync(ctx, arg);
            case "/history":    CmdHistory(ctx); return CommandResult.Continue;
            case "/replay":     return CmdReplay(ctx, arg);
            case "/context":    await CmdContextAsync(ctx, arg); return CommandResult.Continue;
            case "/provider":   return await CmdProviderAsync(ctx, arg);
            case "/plan":       return await CmdPlanAsync(ctx, arg);
            case "/execute":    return await CmdExecuteAsync(ctx);
            case "/resume":     return CmdResume(ctx);
            case "/recover":    return CmdRecover(ctx);
            case "/events":     await CmdEventsAsync(ctx, arg); return CommandResult.Continue;
            case "/safe-mode":    return await CmdSafeModeAsync(ctx, arg);
            case "/hitl":         return await CmdHitlAsync(ctx, arg);
            case "/sandbox":      CmdSandbox(ctx); return CommandResult.Continue;
            case "/adversarial":  return CmdAdversarial(ctx, arg);
            case "/assist":       return await CmdAssistAsync(ctx, cancellationToken);
            case "/goal":         return await CmdGoalAsync(ctx, arg, cancellationToken);
            case "/image":        return CmdImage(ctx, arg);
            case "/memory":     return await CmdMemoryAsync(ctx, arg, cancellationToken);
            case "/max-tokens": return CmdMaxTokens(ctx, arg);
            case "/temperature": return CmdTemperature(ctx, arg);
            case "/top-p":       return CmdTopP(ctx, arg);
            case "/seed":        return CmdSeed(ctx, arg);
            case "/compact":    return await CmdCompactAsync(ctx, arg, cancellationToken);
            case "/explore":    return await CmdExploreAsync(ctx, arg, cancellationToken);
            case "/locate":     return await CmdLocateAsync(ctx, arg, cancellationToken);
            case "/delegate":   return await CmdDelegateAsync(ctx, arg, cancellationToken);
            case "/agents":     return CmdAgents(ctx);
            case "/agent":      return await CmdAgentAsync(ctx, arg, cancellationToken);
            case "/sessions":      await CmdSessionsAsync(ctx.JsonMode, ctx.SessionId, cancellationToken); return CommandResult.Continue;
            case "/fork":          return await CmdForkAsync(ctx, arg, cancellationToken);
            case "/title":         return await CmdTitleAsync(ctx, arg);
            case "/switch":        return await CmdSwitchAsync(ctx, arg, cancellationToken);
            case "/conversation":  CmdConversation(ctx); return CommandResult.Continue;
            case "/rewind":        return await CmdRewindAsync(ctx, arg, cancellationToken);
            case "/model":         return await CmdModelAsync(ctx, arg);
            case "/models":        return await CmdModelsAsync(ctx, cancellationToken);
            case "/reasoning":     return await CmdReasoningAsync(ctx, arg);
            case "/retry":         return CmdRetry(ctx);
            case "/last":          CmdLast(ctx); return CommandResult.Continue;
            case "/snapshot":      await CmdSnapshotAsync(ctx); return CommandResult.Continue;
            case "/run":           return await CmdRunAsync(ctx, arg, cancellationToken);
            case "/undo":          return await CmdUndoAsync(ctx);
            case "/diff":          return CmdDiff(ctx, arg);
            case "/init":          return CmdInit(ctx, arg);
            case "/cost":          return CmdCost(ctx);
            case "/style":         return CmdStyle(ctx, arg);
            case "/tasks":         return CmdTasks(ctx, arg);
            case "/apply":         return CmdApply(ctx, arg);
            case "/review":        return await CmdReviewAsync(ctx, arg, cancellationToken);
            case "/mcp":           return await CmdMcpAsync(ctx, arg, cancellationToken);
            case "/copy":          return await CmdCopyAsync(ctx, arg);
            case "/approvals":     return CmdApprovals(ctx, arg);
            case "/theme":         return CmdTheme(arg);
            case "/dock":          return CmdDock(arg);
            default:
                if (TryCustomCommand(ctx, command, arg) is { } custom) return custom;
                AnsiConsole.MarkupLine(UnknownCommandMarkup(command, AllCommandNames, ctx.Skills.Select(s => s.Frontmatter.Name)));
                return CommandResult.Continue;
        }
    }

    /// <summary>The reply to a command nobody defines: the skill of that name, else the closest command or skill.</summary>
    internal static string UnknownCommandMarkup(string command, IEnumerable<string> commandNames, IEnumerable<string> skillNames)
    {
        var name   = command.TrimStart('/');
        var skills = skillNames.ToList();
        var hint   = skills.FirstOrDefault(s => s.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } skill
            ? $"did you mean ${skill}? Skills start with $"
            : NearMiss.Suggest(name, commandNames.Select(c => c.TrimStart('/')).Where(c => !c.Contains(' '))) is { } near
                ? $"did you mean /{near}?"
                : NearMiss.Suggest(name, skills) is { } nearSkill
                    ? $"did you mean ${nearSkill}? Skills start with $"
                    : "type /help for commands";
        return $"[yellow]Unknown command:[/] {Markup.Escape(command)}  [dim]({Markup.Escape(hint)})[/]";
    }

    // -------------------------------------------------------------------------
    // Help
    // -------------------------------------------------------------------------

    // Single source of truth for both the console (Grid) and VS Code JSON-bridge (Markdown)
    // renderings of /help — previously two hand-maintained copies that had already drifted
    // (the JSON copy was missing /paste, /provider setup, and /events stats). One list, two
    // renderers below, means a command added to one surface can no longer be forgotten on
    // the other.
    private readonly record struct HelpEntry(string Command, string Description);
    private readonly record struct HelpSection(string Title, string Topic, HelpEntry[] Entries);

    // The full-screen terminal's own commands, and /exit, which a host's Close button does instead.
    private static readonly HashSet<string> TerminalOnly = ["/theme", "/dock", "/paste", "/exit"];

    /// <summary>The commands a host can offer, /help's entries in its order, for the bridge's <c>ready</c> event.</summary>
    internal static IEnumerable<fuseraft.Cli.Protocol.WireCommand> HostCommands =>
        AllHelpSections.SelectMany(s => s.Entries)
            .Where(e => !TerminalOnly.Contains(e.Command.Split(' ')[0]))
            .Select(e => new fuseraft.Cli.Protocol.WireCommand(e.Command, e.Description));

    /// <summary>What /help says a command does, for the TUI's suggestions: its first entry's description.</summary>
    internal static string Describe(string command) =>
        AllHelpSections.SelectMany(s => s.Entries)
            .FirstOrDefault(e => e.Command.Split(' ')[0] == command).Description ?? string.Empty;

    // The built-in sections, then the user's own commands.
    private static IEnumerable<HelpSection> AllHelpSections =>
        CustomHelpSection() is { } custom ? HelpSections.Append(custom) : HelpSections;

    private static readonly HelpSection[] HelpSections =
    [
        new("Chats", "chats", [
            new("/help", "Show this help"),
            new("/clear", "Start a new chat (the current one stays saved)"),
            new("/sessions", "List resumable sessions with IDs and turn counts"),
            new("/switch <id>", "Save the current session and load another saved session in its place"),
            new("/title [name]", "Show the chat's title, or name it (the Chats list shows the title instead of the first message); /title --clear goes back to the first message. Runs at once, even mid-reply"),
            new("/fork", "Snapshot the current session to a new ID so you can branch from this point"),
            new("/fork switch", "Fork and immediately become the fork (continue under the new ID)"),
            new("/history", "Show condensed conversation history"),
            new("/replay [n|all]", "Re-display the last n turns in full (default 3) — the same view shown automatically when a session is resumed"),
            new("/conversation", "List all turns with numbers so you can pick a rewind point"),
            new("/rewind <n>", "Keep turns 1…n and discard the rest"),
            new("/rewind -<n>", "Step back n turns from the current position"),
            new("/retry", "Resend the last message (useful when the response was poor)"),
            new("/last", "Re-print the last assistant response"),
            new("/copy [code]", "Copy the last reply, or a code block from it, to the clipboard"),
            new("/save", "Save transcript to repl-<id>.md in the current directory"),
            new("/save <file>", "Save transcript to the specified file"),
            new("/exit", "Exit the REPL"),
        ]),
        new("Getting work done", "work", [
            new("/init [notes]", "Explore the project and write its AGENTS.md (or improve the one there), with your approval of the file"),
            new("/goal <objective>", "Work until an independent audit confirms the objective is met (--max N audits, default 5; /goal resume continues an unfinished one; a goal paused on a question continues with your next message, /goal drop abandons it)"),
            new("/review [--staged|--base <ref>|--commit <sha>] [focus]", "Review uncommitted changes (or the branch against its base, a commit, or staged changes) with a read-only subagent; your next message carries its findings"),
            new("/diff [path]", "Show the uncommitted changes (staged, unstaged and new files) without asking the model"),
            new("/undo", "Revert files written, patched, copied, moved, or deleted in the most recent turn (repeatable; walks back one turn at a time — not the same as /rewind, which only affects conversation history)"),
            new("/image <path> [message]", "Send an image (PNG, JPEG, GIF, WebP) with your message — or just mention it inline as @shot.png. Needs a vision-capable model"),
            new("/paste", "Enter paste mode (multi-line input; type .done or press Ctrl+D to finish)"),
            new("/assist", "Diagnose the conversation and inject a corrective message"),
            new("/run <task>", "Run a task using fuseraft run and inject the result as conversation context"),
            new("/run <file>", "Load task from a file and run it (prompts for config if multiple exist)"),
        ]),
        new("Plans", "plans", [
            new("/plan <task>", "Create a structured plan (JSON steps, no tool calls)"),
            new("/plan", "Show the current stored plan"),
            new("/execute", "Run each plan step sequentially with postcondition checks"),
            new("/resume", "Retry the halted step and continue remaining steps"),
            new("/recover", "Inject failure context and retry the halted step with agent awareness"),
            new("/adversarial", "Show adversarial mode status"),
            new("/adversarial on", "Enable critic agent to review each /execute step"),
            new("/adversarial off", "Disable critic agent"),
        ]),
        new("Subagents", "agents", [
            new("/explore <query>", "Run a subagent exploration loop and return a prose summary"),
            new("/locate <symbol>", "Run a subagent symbol lookup; returns path:line result"),
            new("/delegate <task>", "Hand a self-contained subtask to a write-capable subagent (files, shell, git) and return its summary"),
            new("/delegate --background [--approve edits|all] <task>", "Hand a task to a fuseraft exec run in its own git worktree; you're told when it finishes"),
            new("/tasks [id] | /tasks drop <id>", "List background tasks, show one's reply and changed files, or discard one and its worktree"),
            new("/apply <id>", "Bring a finished background task's changes into your working tree, uncommitted, then remove its worktree"),
            new("/agents", "List user-defined subagents (Markdown files in .fuseraft/agents/ or .agents/agents/) and any load problems"),
            new("/agent <name> <task>", "Run one of your subagents directly on a task and show its report"),
        ]),
        new("Tools, skills and MCP", "tools", [
            new("/tools", "List active tools by category"),
            new("/skills", "List the skills this chat can use; a skill installed, edited or removed mid-chat is picked up on its own"),
            new("/skills reload", "Scan the skill folders now"),
            new("/tools disable <category>", "Disable a tool category (FileSystem Shell Search Git Http)"),
            new("/tools enable <category>", "Re-enable a disabled tool category"),
            new("/tools restrict <plugin> <tag…>", "Allow only tools tagged with one of <tag…> for that plugin (e.g. /tools restrict Git read), using the same capability vocabulary as orchestration's AgentConfig.Capabilities"),
            new("/tools unrestrict <plugin>", "Remove a plugin's capability restriction"),
            new("/mcp", "List connected MCP servers and their tools"),
            new("/mcp add", "Interactive wizard to connect an MCP server (persists for future sessions)"),
            new("/mcp add --session-only", "Same, but don't persist past this session"),
            new("/mcp remove <name>", "Stop offering a connected server's tools to the model"),
            new("/mcp log <name>", "Show what a stdio server wrote to stderr lately (its own log)"),
            new("/mcp reconnect <name>", "Connect a server again as it was, after it stopped"),
        ]),
        new("Safety", "safety", [
            new("/safe-mode", "Show safe mode status"),
            new("/safe-mode on", "Block Shell, Git, Http tools (by owning plugin, including Extended-bucket tools)"),
            new("/safe-mode off", "Restore prior category disables"),
            new("/sandbox", "Show where files and shell commands are confined: the folders the tools may use, and whether commands run in a container"),
            new("/hitl", "Show HITL (human-in-the-loop) mode status"),
            new("/hitl on", "Require y/N approval before each shell command, and before each FileSystem write/delete, Git write, or write-ish Http call"),
            new("/hitl smart", "Like on, but a small model lets through calls a built-in rule finds safe and asks about the rest"),
            new("/hitl policy <rule>", "Like smart, with your own rule in plain words; /hitl policy off removes it"),
            new("/hitl off", "Run those calls without approval (\"never\" answers still block)"),
            new("/approvals", "List the \"always\" and \"never\" answers given to HITL approvals: saved ones (commands by program, Git, Http and MCP tools) and this session's; /approvals clear forgets them"),
        ]),
        new("Model and context", "context", [
            new("/context", "Show context window usage (actual once a turn has run, else estimated), per-category breakdown, and cumulative session token usage"),
            new("/context pin <path>", "Never trim tool results for paths containing this text; /context pin alone lists pins"),
            new("/context unpin <path>", "Remove a pin"),
            new("/context drop <path>", "Take the tool results for paths containing this text out of what the model sees (the history keeps them)"),
            new("/compact", "Summarise conversation into a handoff doc and reset history"),
            new("/compact <focus>", "Same, but tailor the summary toward the next session's focus"),
            new("/model", "Show current model and reasoning effort"),
            new("/model <id> [effort]", "Switch model; optional effort is provider-specific, e.g. none, low, medium, high, xhigh, max"),
            new("/models", "List models available from the current provider"),
            new("/reasoning", "Show current reasoning effort"),
            new("/reasoning <effort>", "Set reasoning effort for the current model (provider-specific)"),
            new("/max-tokens <n>", "Set max output tokens for each response"),
            new("/max-tokens reset", "Restore provider default max output tokens"),
            new("/temperature <n>", "Set sampling temperature (0.0–2.0, lower = more deterministic)"),
            new("/temperature reset", "Restore provider default temperature"),
            new("/top-p <n>", "Set nucleus sampling top-p (0.0–1.0)"),
            new("/top-p reset", "Restore provider default top-p"),
            new("/seed <n>", "Fix the sampling seed for reproducible output (provider support varies)"),
            new("/seed reset", "Clear the sampling seed"),
            new("/system", "Show current system prompt"),
            new("/system <prompt>", "Set a new system prompt"),
            new("/provider", "Show current provider, model, and API key"),
            new("/provider setup", "Reconfigure provider, model, and API key"),
            new("/cost", "Show this chat's tokens and what they cost in dollars"),
        ]),
        new("Memory", "memory", [
            new("/memory", "List all stored memories"),
            new("/memory show <name>", "Show full body of a memory"),
            new("/memory delete <name>", "Delete a stored memory"),
            new("/memory save", "Extract and save memories from the current session now"),
        ]),
        new("Output", "output", [
            new("/style [name]", "List the output styles, or switch this chat to one (default, concise, explanatory, learning, or yours in ~/.fuseraft/styles)"),
            new("/theme [name]", "List color themes, switch to one for this session, or /theme save <name> to save the current colors as a theme file (full-screen REPL)"),
            new("/dock [top|bottom]", "Show where the prompt is, or move it to the top or bottom of the screen for this session (full-screen REPL)"),
            new("/events", "Show session event stats (turns, tool calls, top tools, per-turn actual input/output tokens)"),
            new("/events stats", "Same as /events"),
            new("/snapshot", "Write a full debug snapshot (context, tools, history, plan) to a temp file"),
        ]),
        new("Shell", "shell", [
            new("!<command>", "Run a shell command directly (e.g. !git status) — not sent to the model, not added to conversation history"),
            new("!!", "Repeat the last ! command"),
            new("!cd <dir>", "Change the shell escape's working directory (persists across ! commands); !cd, !cd -, and !cd ~ also work"),
        ]),
    ];

    // The first screen of /help: what a newcomer needs in their first hour, by what they want to do.
    private static readonly (string Group, string Command, string Description)[] Everyday =
    [
        ("Get started",   "/init",     "write AGENTS.md so the model knows this project"),
        ("",              "/model",    "show or switch the model"),
        ("Get work done", "/goal",     "keep working until an independent check says it's done"),
        ("",              "/review",   "review your uncommitted changes"),
        ("",              "/retry",    "ask again when an answer was poor"),
        ("Check & undo",  "/diff",     "see what changed"),
        ("",              "/undo",     "put back the files the last turn changed"),
        ("",              "/rewind",   "drop the last turns from the conversation (files stay)"),
        ("Chats",         "/clear",    "start a new chat (this one stays saved)"),
        ("",              "/sessions", "earlier chats; /switch <id> to continue one"),
        ("",              "/compact",  "summarise a long chat to free up context"),
        ("Approvals",     "/hitl",     "ask before each change, or let safe ones through (smart)"),
    ];

    private const string PrefixLine = "Type to chat.  @file attaches a file · $skill runs a skill · !cmd runs a shell command";

    /// <summary>The commands the short /help names, for the check that each still exists.</summary>
    internal static IEnumerable<string> EverydayCommands => Everyday.Select(e => e.Command);

    /// <summary>Every /help topic, in order: the sections' short names.</summary>
    internal static IEnumerable<string> HelpTopics => AllHelpSections.Select(s => s.Topic);

    /// <summary>The sections /help <paramref name="arg"/> shows: all, a topic, or the entries of one command; null when it names none.</summary>
    private static IReadOnlyList<HelpSection>? HelpFor(string arg)
    {
        var topic = arg.Trim();
        if (topic.Equals("all", StringComparison.OrdinalIgnoreCase)) return [.. AllHelpSections];
        if (AllHelpSections.FirstOrDefault(s => s.Topic.Equals(topic, StringComparison.OrdinalIgnoreCase)
                                                || s.Title.Equals(topic, StringComparison.OrdinalIgnoreCase)) is { Entries: not null } section)
            return [section];
        var command = "/" + topic.TrimStart('/');
        var entries = AllHelpSections.SelectMany(s => s.Entries)
            .Where(e => e.Command.Split(' ')[0].Equals(command, StringComparison.OrdinalIgnoreCase)).ToArray();
        return entries.Length > 0 ? [new HelpSection(command, topic, entries)] : null;
    }

    /// <summary>The reply to /help <paramref name="arg"/> naming no topic or command: the closest, and the topics there are.</summary>
    internal static string UnknownHelpTopic(string arg) =>
        $"No help topic or command '{arg}'." +
        (NearMiss.Suggest(arg.TrimStart('/'), HelpTopics.Concat(AllCommandNames.Select(c => c.TrimStart('/')))) is { } near
            ? $" Did you mean /help {near}?" : "") +
        $" Topics: {string.Join(", ", HelpTopics)}.";

    private static string MoreLine =>
        $"More: /help all · /help <topic>: {string.Join(", ", HelpTopics)} · /help <command>";

    private static void PrintHelp(bool jsonMode, string arg = "")
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            PrintShortHelp(jsonMode);
            return;
        }
        if (HelpFor(arg) is not { } sections)
        {
            if (jsonMode) ReplJsonBridge.Emit(new { type = "text", text = UnknownHelpTopic(arg) });
            else AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(UnknownHelpTopic(arg))}[/]");
            return;
        }

        if (jsonMode)
        {
            var sb = new System.Text.StringBuilder("## REPL Commands\n");
            foreach (var section in sections)
            {
                sb.Append("\n### ").Append(section.Title).Append('\n');
                foreach (var entry in section.Entries)
                    sb.Append("- `").Append(entry.Command).Append("` — ").Append(entry.Description).Append('\n');
            }
            ReplJsonBridge.Emit(new { type = "text", text = sb.ToString().TrimEnd() });
            return;
        }

        AnsiConsole.MarkupLine("[bold]REPL commands[/]");
        AnsiConsole.WriteLine();

        foreach (var section in sections)
        {
            AnsiConsole.MarkupLine($"  [dim]{Markup.Escape(section.Title)}[/]");

            var grid = new Grid();
            grid.AddColumn(new GridColumn().NoWrap().Padding(new Padding(2, 0, 4, 0)));
            grid.AddColumn(new GridColumn().Padding(new Padding(0, 0, 0, 0)));
            foreach (var entry in section.Entries)
                grid.AddRow($"[bold cyan]{Markup.Escape(entry.Command)}[/]", Markup.Escape(entry.Description));
            AnsiConsole.Write(grid);
            AnsiConsole.WriteLine();
        }
        foreach (var problem in CustomCommandProblems)
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(problem)}[/]");
    }

    private static void PrintShortHelp(bool jsonMode)
    {
        if (jsonMode)
        {
            var sb = new System.Text.StringBuilder().Append(PrefixLine).Append("\n\n");
            foreach (var (group, command, description) in Everyday)
            {
                if (group.Length > 0) sb.Append("\n**").Append(group).Append("**\n");
                sb.Append("- `").Append(command).Append("` — ").Append(description).Append('\n');
            }
            sb.Append('\n').Append(MoreLine);
            ReplJsonBridge.Emit(new { type = "text", text = sb.ToString() });
            return;
        }

        AnsiConsole.MarkupLine($"[dim]{Markup.Escape(PrefixLine)}[/]");
        AnsiConsole.WriteLine();
        var grid = new Grid();
        grid.AddColumn(new GridColumn().NoWrap().Padding(new Padding(2, 0, 2, 0)));
        grid.AddColumn(new GridColumn().NoWrap().Padding(new Padding(0, 0, 2, 0)));
        grid.AddColumn(new GridColumn().Padding(new Padding(0, 0, 0, 0)));
        foreach (var (group, command, description) in Everyday)
            grid.AddRow($"[dim]{Markup.Escape(group)}[/]", $"[bold cyan]{Markup.Escape(command)}[/]", Markup.Escape(description));
        AnsiConsole.Write(grid);
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"[dim]{Markup.Escape(MoreLine)}[/]");
        AnsiConsole.MarkupLine("[dim]Leave with /exit or Ctrl+D.[/]");
        foreach (var problem in CustomCommandProblems)
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(problem)}[/]");
    }
}
