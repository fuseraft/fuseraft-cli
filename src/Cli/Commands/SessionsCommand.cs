using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Display;
using fuseraft.Cli.Protocol;
using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Orchestration;

namespace fuseraft.Cli.Commands;

public sealed class SessionsSettings : CommandSettings
{
    [CommandOption("-a|--all")]
    [Description("Include completed sessions (default: incomplete only).")]
    public bool All { get; set; }

    [CommandOption("-d|--delete")]
    [Description("Delete a session by ID, or 'all' to delete every completed session.")]
    public string? Delete { get; set; }

    [CommandOption("--prune")]
    [Description("Delete sessions whose config file no longer exists on disk (orphaned sessions).")]
    public bool Prune { get; set; }

    [CommandOption("--project")]
    [Description("Filter by project path fragment (e.g. 'brewer' or 'fuseraft-cli').")]
    public string? Project { get; set; }

    [CommandOption("--cleanup")]
    [Description("Delete sessions older than --older-than, removing both global checkpoints and local session directories.")]
    public bool Cleanup { get; set; }

    [CommandOption("--older-than <age>")]
    [Description("Age threshold for --cleanup (e.g. 7d, 2w, 24h). Defaults to 30d when omitted.")]
    public string? OlderThan { get; set; }

    [CommandOption("--show <id>")]
    [Description("Show one team run's messages.")]
    public string? Show { get; set; }

    [CommandOption("--repl")]
    [Description("Work on REPL chats instead of team runs: list them, or with --delete or --cleanup, delete them completely.")]
    public bool Repl { get; set; }

    [CommandOption("--export <id>")]
    [Description("Write one REPL chat as Markdown: every message, and each tool call with its arguments and the start of its result. To stdout unless --output is given.")]
    public string? Export { get; set; }

    [CommandOption("-o|--output <file>")]
    [Description("With --export: the file to write instead of stdout.")]
    public string? Output { get; init => field = FuseraftPaths.ExpandTilde(value); }

    [CommandOption("--json")]
    [Description("Print one JSON object to stdout instead of a table (see docs/protocol.md). Listing only.")]
    public bool Json { get; set; }
}

/// <summary>
/// Lists and manages persisted session checkpoints.
/// </summary>
public sealed class SessionsCommand(ISessionStore sessionStore) : AsyncCommand<SessionsSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SessionsSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Json && (settings.Prune || settings.Cleanup || settings.Delete is not null))
            return WireProtocol.WriteError("--json applies only to listing sessions, not --prune, --cleanup, or --delete.");

        if (settings.Output is not null && settings.Export is null)
        {
            Console.Error.WriteLine("--output goes with --export.");
            return 1;
        }

        if (settings.Export is { } exportId)
        {
            if (settings.Json || settings.Show is not null || settings.Repl || settings.Prune || settings.Cleanup || settings.Delete is not null)
            {
                Console.Error.WriteLine("--export can't be combined with --json, --show, --repl, --prune, --cleanup, or --delete.");
                return 1;
            }
            return await ExportReplAsync(exportId, settings.Output, cancellationToken);
        }

        if (settings.Show is { } showId)
        {
            var session = await TryLoadAsync(showId, cancellationToken);
            if (session is null)
            {
                if (settings.Json) return WireProtocol.WriteError($"Session not found: {showId}");
                AnsiConsole.MarkupLine($"[red]✗ Session not found:[/] {Markup.Escape(showId)}");
                return 1;
            }
            if (settings.Json) return WireProtocol.WriteItem(WireSessionDetail.From(session, RoutesOf(session.ConfigPath)));

            AnsiConsole.MarkupLine($"[bold]{Markup.Escape(session.SessionId)}[/]  [dim]{Markup.Escape(StringHelpers.Truncate(session.Task, 80))}[/]");
            foreach (var msg in session.Messages.Where(m => m.AgentName != AgentNames.Orchestrator))
                MessageRenderer.RenderMessage(msg, TimeSpan.Zero, showToolCalls: false);
            return 0;
        }

        if (settings.Repl)
        {
            if (settings.Prune)
            {
                AnsiConsole.MarkupLine("[red]✗ --repl can't be combined with --prune; use --cleanup --older-than or --delete.[/]");
                return 1;
            }
            if (settings.Delete is { } chatId)
            {
                if (!Repl.ReplChats.IsValidId(chatId))
                {
                    AnsiConsole.MarkupLine($"[red]✗ '{Markup.Escape(chatId)}' isn't a chat ID.[/]");
                    return 1;
                }
                if (!await Repl.ReplChats.DeleteAsync(chatId))
                {
                    AnsiConsole.MarkupLine($"[yellow]No saved chat {Markup.Escape(chatId)}.[/]");
                    return 1;
                }
                AnsiConsole.MarkupLine($"[green]✓ Deleted chat {Markup.Escape(chatId)}[/] [dim]with its log, tool output, reasoning and unused images.[/]");
                return 0;
            }
            if (settings.Cleanup)
            {
                var chatAge = ParseAge(settings.OlderThan);
                var count = await Repl.ReplChats.DeleteOlderThanAsync(DateTime.UtcNow - chatAge);
                AnsiConsole.MarkupLine($"[green]✓ Deleted {count} chat(s) unused for {FormatAge(chatAge)}.[/]");
                return 0;
            }
            return await ListReplAsync(settings, cancellationToken);
        }

        // Prune orphaned sessions (config file no longer exists on disk).
        if (settings.Prune)
        {
            var all = await sessionStore.ListIndexAsync(cancellationToken);
            var orphaned = all
                .Where(s => string.IsNullOrEmpty(s.ConfigPath) || !File.Exists(s.ConfigPath))
                .ToList();

            var pruned = 0;
            foreach (var s in orphaned)
            {
                using var claim = Claim(s.SessionId, s.WorkingDirectory);
                if (claim is null) continue;
                await sessionStore.DeleteAsync(s.SessionId, cancellationToken);
                pruned++;
            }

            if (pruned == 0)
            {
                AnsiConsole.MarkupLine("[green]✓ No orphaned sessions found.[/]");
                return 0;
            }

            AnsiConsole.MarkupLine($"[green]✓ Pruned {pruned} orphaned session(s).[/]");
            return 0;
        }

        // Cleanup mode — age-based deletion of checkpoints + local session directories
        if (settings.Cleanup)
        {
            var age    = ParseAge(settings.OlderThan);
            var cutoff = DateTime.UtcNow - age;
            var all    = await sessionStore.ListIndexAsync(cancellationToken);

            IEnumerable<SessionIndexEntry> candidates = all
                .Where(s => s.LastUpdatedAt < cutoff);

            if (!string.IsNullOrWhiteSpace(settings.Project))
                candidates = candidates.Where(s => s.WorkingDirectory is { } wd &&
                    wd.Contains(settings.Project, StringComparison.OrdinalIgnoreCase));

            var toDelete    = candidates.ToList();
            var ignoreRules = Core.FuseraftIgnoreRules.Load();

            if (toDelete.Count == 0)
            {
                AnsiConsole.MarkupLine($"[green]✓ No sessions older than {FormatAge(age)} found.[/]");
                return 0;
            }

            int localDirsRemoved = 0, deleted = 0;
            foreach (var s in toDelete)
            {
                string? globalDir = null;
                using (var claim = Claim(s.SessionId, s.WorkingDirectory))
                {
                    if (claim is null) continue;
                    await sessionStore.DeleteAsync(s.SessionId, cancellationToken);
                    deleted++;

                    if (s.WorkingDirectory is { Length: > 0 })
                    {
                        var slug         = FuseraftPaths.ProjectSlug(s.WorkingDirectory);
                        var sessionsRoot  = FuseraftPaths.GlobalProjectSessions(slug);
                        globalDir        = Path.Combine(sessionsRoot, s.SessionId);
                        if (Directory.Exists(globalDir))
                        {
                            if (ignoreRules.HasRules)
                                DeleteEphemeral(globalDir, sessionsRoot, "sessions", ignoreRules);
                            else
                                DeleteAllButTheLease(globalDir);
                            localDirsRemoved++;
                        }
                    }
                }
                // The lock file goes once it's let go (Windows won't delete a locked file). A resume that takes it after
                // that finds the checkpoint gone, so it never drives the session.
                if (globalDir is not null && !ignoreRules.HasRules) RemoveLeftLease(globalDir);
                if (globalDir is not null && Directory.Exists(globalDir) && !Directory.EnumerateFileSystemEntries(globalDir).Any())
                    Directory.Delete(globalDir, recursive: false);
            }

            if (deleted == 0)
            {
                AnsiConsole.MarkupLine($"[green]✓ No sessions older than {FormatAge(age)} found.[/]");
                return 0;
            }

            AnsiConsole.MarkupLine(
                $"[green]✓ Deleted {deleted} session(s) older than {FormatAge(age)}" +
                (localDirsRemoved > 0 ? $" ({localDirsRemoved} local director{(localDirsRemoved == 1 ? "y" : "ies")} removed)" : string.Empty) +
                ".[/]");
            return 0;
        }

        // Delete mode
        if (settings.Delete is { } target)
        {
            if (target.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                var all = await sessionStore.ListIndexAsync(cancellationToken);
                var completed = all.Where(s => s.IsComplete).ToList();

                var removed = 0;
                foreach (var s in completed)
                {
                    using var claim = Claim(s.SessionId, s.WorkingDirectory);
                    if (claim is null) continue;
                    await sessionStore.DeleteAsync(s.SessionId, cancellationToken);
                    removed++;
                }

                if (removed == 0)
                {
                    AnsiConsole.MarkupLine("[yellow]No completed sessions to delete.[/]");
                    return 0;
                }

                AnsiConsole.MarkupLine($"[green]✓ Deleted {removed} completed session(s).[/]");
                return 0;
            }

            var checkpoint = await TryLoadAsync(target, cancellationToken);
            if (checkpoint is null)
            {
                AnsiConsole.MarkupLine($"[red]✗ Session not found:[/] {Markup.Escape(target)}");
                return 1;
            }

            using (var claim = Claim(target, checkpoint.WorkingDirectory))
            {
                if (claim is null)
                {
                    AnsiConsole.MarkupLine($"[red]✗ Session {Markup.Escape(target)} is running in another process.[/] Stop it first, then delete it.");
                    return 1;
                }
                await sessionStore.DeleteAsync(target, cancellationToken);
            }
            AnsiConsole.MarkupLine($"[green]✓ Deleted session {Markup.Escape(target)}.[/]");
            return 0;
        }

        // List mode — uses the lightweight index; no message history loaded.
        var sessions = await sessionStore.ListIndexAsync(cancellationToken);

        IEnumerable<SessionIndexEntry> visible = settings.All
            ? sessions
            : sessions.Where(s => !s.IsComplete);

        if (!string.IsNullOrWhiteSpace(settings.Project))
            visible = visible.Where(s => s.WorkingDirectory is { } wd &&
                wd.Contains(settings.Project, StringComparison.OrdinalIgnoreCase));

        var list = visible.ToList();

        if (settings.Json)
            return WireProtocol.WriteList(list.Select(WireSession.From));

        if (list.Count == 0)
        {
            AnsiConsole.MarkupLine(settings.All
                ? "[dim]No sessions found.[/]"
                : "[dim]No incomplete sessions found. Use [bold]--all[/] to see completed sessions.[/]");
            return 0;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("[bold]Session ID[/]")
            .AddColumn("[bold]Status[/]")
            .AddColumn("[bold]Turns[/]")
            .AddColumn("[bold]Project[/]")
            .AddColumn("[bold]Started[/]")
            .AddColumn("[bold]Last Updated[/]")
            .AddColumn("[bold]Task[/]");

        foreach (var s in list)
        {
            var status = s.IsComplete
                ? "[green]complete[/]"
                : "[yellow]incomplete[/]";

            var project = ProjectLabel(s.WorkingDirectory);

            table.AddRow(
                $"[bold]{s.SessionId}[/]",
                status,
                s.TurnCount.ToString(),
                Markup.Escape(project),
                s.StartedAt.ToString("yyyy-MM-dd HH:mm"),
                s.LastUpdatedAt.ToString("yyyy-MM-dd HH:mm"),
                Markup.Escape(StringHelpers.Truncate(s.Task, 55)));
        }

        AnsiConsole.Write(table);

        if (!settings.All)
            AnsiConsole.MarkupLine(
                $"[dim]{list.Count} incomplete session(s). " +
                $"Resume with: [bold]fuseraft run --resume <id>[/][/]");

        return 0;
    }

    // The store rejects a malformed ID with ArgumentException; to the user that's just "not found".
    private async Task<SessionCheckpoint?> TryLoadAsync(string sessionId, CancellationToken ct)
    {
        try { return await sessionStore.LoadAsync(sessionId, ct); }
        catch (ArgumentException) { return null; }
    }

    // On stderr, so a caller reading the Markdown from stdout never mistakes an error for a transcript.
    // Deleting a session holds it, as a run does, so a resume can't start on it part way through; null while a process
    // drives it. Checking first and then deleting left a gap a resume could start in.
    private static IDisposable? Claim(string sessionId, string? workingDirectory) =>
        SessionLease.TryAcquire(sessionId, FuseraftPaths.ProjectSlug(workingDirectory is { Length: > 0 } wd ? wd : Directory.GetCurrentDirectory()),
            "fuseraft sessions (deleting)", out _);

    private static readonly string[] LeaseFiles = ["owner.lock", "owner.json"];

    private static void DeleteAllButTheLease(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir).Where(f => !LeaseFiles.Contains(Path.GetFileName(f))))
            File.Delete(file);
        foreach (var sub in Directory.EnumerateDirectories(dir))
            Directory.Delete(sub, recursive: true);
    }

    private static void RemoveLeftLease(string dir)
    {
        foreach (var name in LeaseFiles)
            try { File.Delete(Path.Combine(dir, name)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
    }

    private static async Task<int> ExportReplAsync(string sessionId, string? output, CancellationToken ct)
    {
        // The ID names a file in the sessions directory, so nothing that could lead out of it is taken.
        if (sessionId.Length == 0 || !sessionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            Console.Error.WriteLine($"Not a chat ID: {sessionId}");
            return 1;
        }
        var chat = await ReplSessionSnapshot.LoadAsync(sessionId, ct);
        if (chat is null)
        {
            Console.Error.WriteLine($"REPL chat not found: {sessionId}");
            return 1;
        }
        var markdown = Repl.ReplTranscriptExport.Render(chat.RestoreHistory(), chat.ModelId, chat.SessionId, chat.Cwd, DateTimeOffset.Now,
            chat.Title ?? chat.AutoTitle, ReplReasoningStore.Load(chat.SessionId));
        if (output is not null)
        {
            Repl.ReplTranscriptExport.Save(output, markdown);
            Console.Error.WriteLine($"Transcript saved to {Path.GetFullPath(output)}");
            return 0;
        }
        // Raw UTF-8, not through Console.Out, whose encoding follows the console's code page.
        await using var stdout = Console.OpenStandardOutput();
        await stdout.WriteAsync(System.Text.Encoding.UTF8.GetBytes(markdown), ct);
        return 0;
    }

    private static async Task<int> ListReplAsync(SessionsSettings settings, CancellationToken ct)
    {
        IEnumerable<ReplSessionSnapshot> chats = await ReplSessionSnapshot.ListAsync(ct);
        if (!string.IsNullOrWhiteSpace(settings.Project))
            chats = chats.Where(s => s.Cwd.Contains(settings.Project, StringComparison.OrdinalIgnoreCase));

        var list = chats.Select(WireReplSession.From).ToList();
        if (settings.Json)
            return WireProtocol.WriteList(list);

        if (list.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No REPL chats found.[/]");
            return 0;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("[bold]Session ID[/]")
            .AddColumn("[bold]Chat[/]")
            .AddColumn("[bold]Turns[/]")
            .AddColumn("[bold]Project[/]")
            .AddColumn("[bold]Model[/]")
            .AddColumn("[bold]Last Updated[/]");

        foreach (var s in list)
            table.AddRow(
                $"[bold]{s.SessionId}[/]",
                Markup.Escape(StringHelpers.Truncate(s.Title ?? s.AutoTitle ?? s.FirstUserMessage.ReplaceLineEndings(" "), 45)),
                s.TurnIndex.ToString(),
                Markup.Escape(ProjectLabel(s.Cwd)),
                Markup.Escape(s.ModelId),
                s.LastUpdatedAt.ToString("yyyy-MM-dd HH:mm"));

        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine($"[dim]{list.Count} chat(s). Resume with: [bold]fuseraft repl --resume <id>[/][/]");
        return 0;
    }

    private static TimeSpan ParseAge(string? age)
    {
        if (string.IsNullOrWhiteSpace(age)) return TimeSpan.FromDays(30);
        var s = age.Trim().ToLowerInvariant();
        if (s.EndsWith('w') && int.TryParse(s[..^1], out var weeks)) return TimeSpan.FromDays(weeks * 7);
        if (s.EndsWith('d') && int.TryParse(s[..^1], out var days))  return TimeSpan.FromDays(days);
        if (s.EndsWith('h') && int.TryParse(s[..^1], out var hours)) return TimeSpan.FromHours(hours);
        if (int.TryParse(s, out var n)) return TimeSpan.FromDays(n);
        return TimeSpan.FromDays(30);
    }

    private static string FormatAge(TimeSpan age) =>
        age.TotalDays >= 1 ? $"{(int)age.TotalDays}d" : $"{(int)age.TotalHours}h";

    /// <summary>Returns the last two path components, e.g. "fuseraft/brewer".</summary>
    private static string ProjectLabel(string? workingDir)
    {
        if (string.IsNullOrEmpty(workingDir)) return "—";
        var parts = workingDir.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
            ? string.Join("/", parts[^2..])
            : parts[^1];
    }

    /// <summary>
    /// Deletes files inside <paramref name="dir"/> that are marked ephemeral by
    /// <paramref name="rules"/>, then removes empty subdirectories bottom-up.
    /// Virtual paths are formed as: <c>{virtualPrefix}/{relativeTo(projectRoot, file)}</c>.
    /// </summary>
    private static void DeleteEphemeral(
        string dir, string projectRoot, string virtualPrefix, Core.FuseraftIgnoreRules rules)
    {
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var rel         = Path.GetRelativePath(projectRoot, file).Replace('\\', '/');
            var virtualPath = $"{virtualPrefix}/{rel}";
            // The lease this cleanup holds: Windows won't delete its lock file while it's open.
            if (rules.IsEphemeral(virtualPath) && !(LeaseFiles.Contains(Path.GetFileName(file)) && Path.GetDirectoryName(file) == dir))
                File.Delete(file);
        }

        // Remove empty subdirectories bottom-up (longest path first = deepest first).
        foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories)
            .OrderByDescending(d => d.Length))
        {
            if (Directory.Exists(sub) && !Directory.EnumerateFileSystemEntries(sub).Any())
                Directory.Delete(sub, recursive: false);
        }
    }

    // The team file may have moved or changed since the run; then the text is shown as it was.
    private static IReadOnlyCollection<string> RoutesOf(string? configPath)
    {
        if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath)) return [];
        try { return RouteLine.Signals(OrchestratorConfigLoader.LoadConfig(configPath)); }
        catch (Exception) { return []; }
    }
}
