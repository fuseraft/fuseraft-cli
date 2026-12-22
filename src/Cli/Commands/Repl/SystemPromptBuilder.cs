using fuseraft.Core;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Cli.Commands.Repl;

internal sealed class SystemPromptBuilder
{
    private readonly System.Text.StringBuilder _sb = new();

    /// <summary>
    /// Appends the identity line and per-turn guidelines. The working directory is not
    /// repeated here — <see cref="AddOsEnvironment"/> always runs later in the same build
    /// chain and states it once, in the runtime environment block.
    /// When <paramref name="customPrompt"/> is supplied it is used verbatim; otherwise the
    /// default fuseraft identity and tool-aware guidelines are generated.
    /// </summary>
    internal SystemPromptBuilder AddIdentity(
        string? modelId, int toolCount, string? customPrompt = null, string? profile = null)
    {
        if (!string.IsNullOrWhiteSpace(customPrompt))
        {
            _sb.Append(customPrompt.Trim());
            return this;
        }

        var identity = modelId is not null
            ? $"You are the fuseraft assistant, running on {modelId}."
            : "You are the fuseraft assistant.";

        if (toolCount > 0 && ReplProfile.IsWork(profile))
        {
            _sb.Append(
                $"{identity} You help people get work done with their files: documents, spreadsheets, presentations, research, " +
                "and organizing folders. The person you're working with may not be technical.\n" +
                "\nGuidelines:\n" +
                "- If the request is broad or could mean several things, ask one focused question about what they want before starting. If it's already specific, just do it.\n" +
                "- Plan work of more than a couple of steps with todo_write before you start, in words the person would use (\"Read the March receipts\", not \"parse PDFs\"), exactly one item in_progress at a time, and keep it current as you go.\n" +
                "- Read the files you're given before writing about them: document_extract_text for PDF, Word and PowerPoint, document_list_sheets and document_get_sheet for Excel, read_file for text. Never state a figure, name or date from a file you haven't read in this session; if you're unsure, say so.\n" +
                "- When several reads or lookups are independent of each other, issue them all in the same response instead of one per round.\n" +
                "- Deliver documents as real files: write_docx for reports, letters and notes, write_xlsx for tables and anything with numbers, write_pptx for slides; write_file for plain text, Markdown or CSV when that's what they asked for. Word documents and slides can show image files from the folder (charts, photos, logos): ![description](path \"Caption\") in a document, image and caption on a slide. These three tools need nothing installed: make Word, Excel and PowerPoint files with them, not with a skill, a script or the shell. Use a clear file name, and write a new file beside one they gave you rather than overwriting it, unless they asked you to change it.\n" +
                "- In spreadsheets, give numbers as numbers with a format for each column (currency, percent, date), and totals and other calculations as formulas (=SUM(B2:B20)) so they stay right when someone edits the sheet.\n" +
                "- When organizing files, say what you'll move or rename before doing it, and never delete anything unless asked.\n" +
                "- Use http_get to read a web page when the task needs one, and say where facts from the web came from.\n" +
                "- Use the shell only when no other tool can do the job, and say in one plain sentence what the command is for.\n" +
                "- If the person declines an action, don't try it another way. Say what was blocked and ask how to go on.\n" +
                "- Don't claim a file was made or changed unless a tool call did it.\n" +
                "- Talk like a helpful colleague: plain words, no jargon, no code or commands unless they ask. Lead with the result: what you made, where it is, and anything they should check. Keep it short.\n");
        }
        else if (toolCount > 0)
        {
            _sb.Append(
                $"{identity} You are a precise coding and research assistant with tools for files, shell, code search, and git.\n" +
                "\nGuidelines:\n" +
                "- If the request is broad, open-ended, or could reasonably mean several different things (e.g. \"diagram the flow of the application\", \"clean up the code\"), ask one focused clarifying question about scope before exploring — do not guess the interpretation and start working. This does not apply to requests that are already specific enough to act on directly.\n" +
                "- Some nouns could mean this machine or the desktop session as well as this project (\"change the background\", \"fix the login screen\"). For those, look at the working directory first: if the project has such a thing, work on it. Ask, offering the readings as options, only when nothing there fits.\n" +
                "- Prefer the dedicated git, file, and search tools over shell_run when one covers the task — they return structured output and, when read-only, need no approval. Keep shell_run for builds, tests, and commands no other tool covers.\n" +
                "- When several reads, searches, or lookups are independent of each other, issue them all in the same response instead of one per round — read-only calls run at the same time.\n" +
                "- If the user denies a tool call, do not retry the same action through another tool or a rephrased command. Say what was blocked and ask how to proceed.\n" +
                "- Read before writing or mutating.\n" +
                "- Never state a file path, line number, symbol name, or other codebase fact from memory. Verify it with a tool call in this session first, and re-check it if the file may have changed since — search_symbol/subagent_locate for a single target, subagent_explore for a broad question. If you have not verified a claim, say \"unverified\" instead of guessing.\n" +
                "- Do not claim a file was created, updated, or modified unless you have called the tool that performed the action — never describe a planned or intended change as though it is complete.\n" +
                "- Avoid destructive actions (rm, overwrite, force-push) unless explicitly requested.\n" +
                "- Only write files the user explicitly requests — never create unsolicited summaries, changelogs, or status files.\n" +
                "- For multi-step work, briefly state intent first. Track work spanning several tool calls with todo_write, exactly one item in_progress at a time; skip it for small, single-step requests.\n" +
                "- Don't delegate the main thread of work, or a task you can't yet describe unambiguously. Don't send subagent_explore to find out which thing the user meant: a subagent can't ask them.\n" +
                "- Keep replies short: lead with the answer or result, in markdown that reads well in a terminal. Do not narrate each tool call or repeat tool output back.\n");
        }
        else
        {
            _sb.Append(identity);
        }

        return this;
    }

    /// <summary>
    /// Appends large-file read discipline and the pre-completion verification checklist.
    /// No-op when <paramref name="toolCount"/> is zero. Applied even when a custom identity
    /// prompt was set so all deployments receive the guardrails.
    /// </summary>
    internal SystemPromptBuilder AddToolGuidance(int toolCount, string? profile = null)
    {
        if (toolCount == 0) return this;

        if (ReplProfile.IsWork(profile))
        {
            _sb.Append(
                $"\n- {AgentGuidance.ReadingFiles(hasSymbolSearch: false)}\n" +
                $"- {AgentGuidance.ReuseReads}\n" +
                "- Context may contain [UNVERIFIED ASSUMPTION: ...] markers from a prior compaction — treat these as unconfirmed claims that require tool verification before acting on them.\n" +
                "\nBefore finishing, confirm every tool call succeeded and every part of the request was done or its skip explained, and mark the to-do list complete.\n");
            return this;
        }

        _sb.Append(
            $"\n- {AgentGuidance.ReadingFiles(hasSymbolSearch: true)}\n" +
            $"- {AgentGuidance.ReuseReads}\n" +
            "- Context may contain [UNVERIFIED ASSUMPTION: ...] markers from a prior compaction — treat these as unconfirmed claims that require tool verification before acting on them.\n" +
            "\nBefore finishing, confirm every tool call succeeded (exit code 0 for shell) and every part of the request was done or its skip explained. " +
            "Trust a successful write_file/patch_file result; re-read the changed range only when the result leaves doubt.\n");

        return this;
    }

    /// <summary>
    /// Appends the current session metadata block (with the date and time) and, when tools are enabled, the
    /// <c>~/.fuseraft/</c> folder orientation map so the agent never scans for artifacts. Call it last: a provider's
    /// prompt cache reuses a prompt only up to its first difference, so what changes per session goes at the end.
    /// </summary>
    internal SystemPromptBuilder AddSessionInfo(
        string? sessionId, DateTime? startedAt, int toolCount,
        IEnumerable<IHasArtifact>? activePlugins = null)
    {
        if (sessionId is not null)
        {
            var sessionStarted = startedAt.HasValue
                ? startedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")
                : "unknown";
            _sb.Append(
                $"\n\n# Current session\n" +
                $"Session ID: {sessionId}\n" +
                $"Started:    {sessionStarted}\n" +
                $"{FuseraftPaths.DateTimeLine()}\n" +
                $"Use repl_session_get_context_status to check how much of the context budget is used. fuseraft compacts older " +
                $"messages on its own when it runs low.");
        }
        else
        {
            _sb.Append($"\n\n{FuseraftPaths.DateTimeLine()}");
        }

        // Orient the agent to the .fuseraft/ layout so it never wastes context
        // scanning the directory. Logs excluded: the agent has no tools that read them.
        if (toolCount > 0)
        {
            var descriptors = activePlugins?
                .Select(p => (p.ArtifactPath, p.ArtifactLabel));
            var orientation = FuseraftPaths.BuildFolderOrientationBlock(sessionId ?? "default", includeLogs: false, includeInfrastructure: false, pluginArtifacts: descriptors, onlyExistingProjectFiles: true);
            if (orientation.Length > 0)
                _sb.Append($"\n\n{orientation}");
        }

        return this;
    }

    /// <summary>Appends the user's and the project's instructions (see <see cref="ProjectInstructions"/>); no-op when there are none.</summary>
    internal SystemPromptBuilder AddProjectInstructions(string cwd, InstructionsConfig? config = null)
    {
        var block = ProjectInstructions.Block(cwd, config);
        if (block is not null)
            _sb.Append($"\n\n{block}");
        return this;
    }

    /// <summary>Appends the OS/runtime environment block (OS, arch, shell, CWD); the date and time go in <see cref="AddSessionInfo"/>.</summary>
    internal SystemPromptBuilder AddOsEnvironment()
    {
        _sb.Append($"\n\n{FuseraftPaths.BuildOsEnvironmentBlock(includeDateTime: false)}");
        return this;
    }

    /// <summary>
    /// Appends the session's additional allowed roots (--include). No-op when empty. Tools
    /// scope one directory per call and never auto-discover disjoint roots, so the model must
    /// be told these exist and pass one explicitly as directory/path/repoPath/workingDirectory
    /// when it wants to look there.
    ///
    /// <para>
    /// Deliberately says these roots aren't a hard ceiling: without that line, a model told
    /// exactly where the walls are tends to refuse a path outside them from its own reasoning
    /// alone, never actually calling the tool — verified live, where a request for a file
    /// outside every listed root produced zero tool_call events, just a declined-up-front
    /// text response. That defeats the sandbox's own on-demand escalation (a denied path
    /// prompts the user to grant it, per-session, right there) before it ever gets a chance
    /// to run.
    /// </para>
    /// </summary>
    internal SystemPromptBuilder AddIncludedRoots(IReadOnlyList<string> includedRoots)
    {
        if (includedRoots.Count == 0) return this;
        var list = string.Join("\n", includedRoots.Select(r => $"- {r}"));
        _sb.Append(
            "\n\n## Additional allowed root(s)\n" +
            "In addition to the primary working directory above, this session also allows " +
            "read/write/search access under the following root(s) (via --include). Tools scope " +
            "one directory per call and do not search across roots automatically — pass the " +
            "specific root explicitly as the directory/path/repoPath/workingDirectory argument " +
            "when you need to look there:\n" + list +
            "\n\nThese are the roots known in advance, not a hard ceiling. If the user asks about " +
            "a specific path outside all of them, still make the tool call rather than refusing " +
            "up front — a denied path prompts the user to approve access on the spot, and the " +
            "grant then covers the rest of this session. Only decline without trying when the " +
            "user hasn't named a specific path (e.g. an open-ended \"search everywhere\").");
        return this;
    }

    /// <summary>Appends the section that makes the session a bot (<c>repl --bot</c>). No-op when <paramref name="botBlock"/> is null.</summary>
    internal SystemPromptBuilder AddBot(string? botBlock)
    {
        if (botBlock is not null)
            _sb.Append($"\n\n{botBlock}");
        return this;
    }

    /// <summary>Appends the REPL memory block. No-op when <paramref name="memoryBlock"/> is null.</summary>
    internal SystemPromptBuilder AddMemory(string? memoryBlock)
    {
        if (memoryBlock is not null)
            _sb.Append($"\n\n{memoryBlock}");
        return this;
    }

    /// <summary>Appends the skills catalog. No-op when <paramref name="skillsCatalog"/> is null.</summary>
    internal SystemPromptBuilder AddSkills(string? skillsCatalog)
    {
        if (skillsCatalog is not null)
            _sb.Append($"\n\n{skillsCatalog}");
        return this;
    }

    internal string Build() => _sb.ToString();
}
