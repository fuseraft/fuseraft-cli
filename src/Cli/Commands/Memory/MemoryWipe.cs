using Spectre.Console;
using fuseraft.Cli.Commands.Context;
using fuseraft.Core;

namespace fuseraft.Cli.Commands.Memory;

/// <summary><c>memory delete --everything</c>: clears generated history in <c>~/.fuseraft/</c> for every project, never settings, keys, schedules or skills.</summary>
internal static class MemoryWipe
{
    private sealed record WipeCategory(string Name, string Description, string[] Dirs, string[] Files);

    private static List<WipeCategory> Categories() =>
    [
        new("logs",
            "REPL/provider-error/app logs and context snapshots, for every project",
            [FuseraftPaths.GlobalLogsRoot], []),
        new("memories",
            "Persistent REPL/agent memories, and repository memory left by older versions",
            [FuseraftPaths.GlobalMemoryRoot, .. KnowledgeToWipe(FuseraftPaths.GlobalKnowledgeRoot).Dirs],
            KnowledgeToWipe(FuseraftPaths.GlobalKnowledgeRoot).Files),
        new("sessions",
            "Session checkpoints, REPL session snapshots, and postmortem snapshots, for every project",
            [FuseraftPaths.GlobalSessions, FuseraftPaths.GlobalReplSessions, FuseraftPaths.GlobalSnapshotsRoot], []),
        new("run state",
            "Orchestration run state — evidence graphs and change logs",
            [FuseraftPaths.GlobalStateRoot], []),
        new("crash dumps",
            "Crash dump JSON files",
            [FuseraftPaths.GlobalCrashDumps], []),
        new("scratchpad",
            "Global agent scratchpad files",
            [FuseraftPaths.GlobalScratchpad], []),
        new("skill curation log",
            "Skill auto-curation history",
            [], [FuseraftPaths.GlobalSkillCurationLog]),
    ];

    /// <summary>
    /// What to clear in the global knowledge folder: everything but <c>objectives/</c>. Objectives live in a project's
    /// <c>.fuseraft/knowledge/objectives</c>, so the only ones here were made by running fuseraft in the home folder,
    /// and they're that project's files, which a wipe never touches.
    /// </summary>
    internal static (string[] Dirs, string[] Files) KnowledgeToWipe(string knowledgeRoot)
    {
        if (!Directory.Exists(knowledgeRoot)) return ([], []);
        var objectives = Path.GetFullPath(Path.Combine(knowledgeRoot, "objectives"));
        var dirs = Directory.EnumerateDirectories(knowledgeRoot).Where(d => Path.GetFullPath(d) != objectives).ToArray();
        return (dirs, [.. Directory.EnumerateFiles(knowledgeRoot)]);
    }

    private static (int Files, long Bytes) Stat(WipeCategory c)
    {
        int files = 0; long bytes = 0;

        foreach (var dir in c.Dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                files++;
                try { bytes += new FileInfo(f).Length; } catch { /* file vanished mid-scan */ }
            }
        }

        foreach (var file in c.Files)
        {
            if (!File.Exists(file)) continue;
            files++;
            try { bytes += new FileInfo(file).Length; } catch { /* file vanished mid-scan */ }
        }

        return (files, bytes);
    }

    public static int Run(bool yes)
    {
        var categories = Categories();
        var stats      = categories.ToDictionary(c => c.Name, Stat);

        var totalFiles = stats.Values.Sum(s => s.Files);
        var totalBytes = stats.Values.Sum(s => s.Bytes);

        if (totalFiles == 0)
        {
            AnsiConsole.MarkupLine("[green]Nothing to clear — the global fuseraft store is already empty.[/]");
            return 0;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("[bold]Category[/]")
            .AddColumn("[bold]Files[/]").AddColumn("[bold]Size[/]")
            .AddColumn("[bold]Description[/]");

        foreach (var c in categories)
        {
            var (files, bytes) = stats[c.Name];
            if (files == 0) continue;
            table.AddRow(
                $"[bold]{Markup.Escape(c.Name)}[/]",
                files.ToString("N0"),
                ContextHelpers.FormatSize(bytes),
                $"[dim]{Markup.Escape(c.Description)}[/]");
        }

        AnsiConsole.MarkupLine("[bold red]--everything[/] clears this history for [bold]every project[/]:");
        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine($"[dim]{totalFiles:N0} file(s), {ContextHelpers.FormatSize(totalBytes)} total.[/]");
        AnsiConsole.MarkupLine(
            "[dim]Never touched: provider config, API keys, schedule definitions, installed skills, " +
            "and this project's own .fuseraft/ directory.[/]");

        if (!yes)
        {
            if (Console.IsInputRedirected)
            {
                AnsiConsole.MarkupLine("[red]✗ Refusing to delete everything in a non-interactive session without --yes.[/]");
                return 1;
            }

            AnsiConsole.WriteLine();
            if (!AnsiConsole.Confirm(
                    "[bold red]Delete all of this now, for every project on this machine? This cannot be undone.[/]", false))
            {
                AnsiConsole.MarkupLine("[dim]Aborted. Nothing was deleted.[/]");
                return 0;
            }
        }

        int deletedFiles = 0;
        long reclaimedBytes = 0;
        var errors = new List<string>();

        foreach (var c in categories)
        {
            foreach (var dir in c.Dirs)
            {
                if (!Directory.Exists(dir)) continue;
                var (files, bytes) = Stat(new WipeCategory(c.Name, c.Description, [dir], []));
                try   { Directory.Delete(dir, recursive: true); deletedFiles += files; reclaimedBytes += bytes; }
                catch (Exception ex) { errors.Add($"{dir}: {ex.Message}"); }
            }

            foreach (var file in c.Files)
            {
                if (!File.Exists(file)) continue;
                var size = new FileInfo(file).Length;
                try   { File.Delete(file); deletedFiles++; reclaimedBytes += size; }
                catch (Exception ex) { errors.Add($"{file}: {ex.Message}"); }
            }
        }

        AnsiConsole.MarkupLine(
            $"[green]✓ Deleted {deletedFiles:N0} file(s) ({ContextHelpers.FormatSize(reclaimedBytes)} reclaimed).[/]");

        if (errors.Count == 0) return 0;

        AnsiConsole.MarkupLine($"[yellow]{errors.Count} path(s) could not be deleted:[/]");
        foreach (var e in errors) AnsiConsole.MarkupLine($"  [dim]{Markup.Escape(e)}[/]");
        return 1;
    }
}
