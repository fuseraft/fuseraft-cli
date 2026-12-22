using System.Text.RegularExpressions;
using fuseraft.Core;
using fuseraft.Core.Images;
using fuseraft.Core.Models.Session;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>Deletes what a saved REPL chat leaves on disk: its snapshot, session folder, event log, reasoning, and images no other chat uses.</summary>
internal static partial class ReplChats
{
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("[0-9a-f]{24}\\.(png|jpg|gif|webp)")]
    private static partial Regex ImageReference();

    /// <summary>Whether <paramref name="sessionId"/> can name a chat, so it can't reach outside fuseraft's folders.</summary>
    public static bool IsValidId(string sessionId) => IdPattern().IsMatch(sessionId);

    /// <summary>Deletes one chat everywhere; false when there's no such chat.</summary>
    public static async Task<bool> DeleteAsync(string sessionId)
    {
        if (!IsValidId(sessionId)) return false;
        var snapshot = await ReplSessionSnapshot.LoadAsync(sessionId);
        var found = snapshot is not null | DeleteFiles(sessionId, snapshot?.Cwd);
        TryDelete(ReplSessionSnapshot.PathFor(sessionId));
        SweepImages();
        return found;
    }

    /// <summary>Deletes every saved chat last used before <paramref name="cutoff"/>, except <paramref name="keep"/>; returns how many.</summary>
    public static async Task<int> DeleteOlderThanAsync(DateTime cutoff, string? keep = null)
    {
        var deleted = 0;
        foreach (var chat in await ReplSessionSnapshot.ListAsync())
        {
            if (chat.LastUpdatedAt >= cutoff || chat.SessionId == keep || !IsValidId(chat.SessionId)) continue;
            DeleteFiles(chat.SessionId, chat.Cwd);
            TryDelete(ReplSessionSnapshot.PathFor(chat.SessionId));
            deleted++;
        }
        // Event logs of chats that were never saved (repl.saveChats off, then a crash) go too.
        foreach (var log in EventLogs().Where(l => File.GetLastWriteTimeUtc(l) < cutoff))
        {
            var id = Path.GetFileNameWithoutExtension(log);
            if (id != keep && !File.Exists(ReplSessionSnapshot.PathFor(id))) TryDelete(log);
        }
        // So does reasoning whose snapshot is gone.
        if (Directory.Exists(ReplReasoningStore.Root))
            foreach (var file in Directory.EnumerateFiles(ReplReasoningStore.Root, "repl-*.jsonl").Where(f => File.GetLastWriteTimeUtc(f) < cutoff))
            {
                var id = Path.GetFileNameWithoutExtension(file)["repl-".Length..];
                if (id != keep && !File.Exists(ReplSessionSnapshot.PathFor(id))) ReplReasoningStore.Delete(id);
            }
        if (deleted > 0) SweepImages();
        return deleted;
    }

    /// <summary>Deletes a chat's session folder, event log and reasoning, leaving its snapshot; true when there was anything to delete.</summary>
    public static bool DeleteFiles(string sessionId, string? cwd)
    {
        if (!IsValidId(sessionId)) return false;
        var any = ReplReasoningStore.Delete(sessionId);
        var slugs = cwd is not null ? [FuseraftPaths.ProjectSlug(cwd)] : ProjectSlugs();
        foreach (var slug in slugs)
        {
            var folder = FuseraftPaths.ExpandTilde(FuseraftPaths.ExpandSessionPaths("~/.fuseraft/sessions/{project_slug}/{session_id}", sessionId, slug))!;
            if (Directory.Exists(folder))
            {
                try { Directory.Delete(folder, recursive: true); any = true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            any |= TryDelete(FuseraftPaths.ExpandTilde(FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalReplEventsLog, sessionId, slug))!);
        }
        return any;
    }

    private static IEnumerable<string> ProjectSlugs() =>
        Directory.Exists(FuseraftPaths.GlobalLogsRoot) ? Directory.EnumerateDirectories(FuseraftPaths.GlobalLogsRoot).Select(Path.GetFileName).OfType<string>() : [];

    private static IEnumerable<string> EventLogs() =>
        ProjectSlugs().SelectMany(slug =>
        {
            var dir = Path.Combine(FuseraftPaths.GlobalLogsRoot, slug, "repl_events");
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.jsonl") : [];
        });

    // Images are shared by content, so one goes only when no saved chat refers to it.
    private static void SweepImages()
    {
        if (!Directory.Exists(ReplImageStore.Root)) return;
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(FuseraftPaths.GlobalReplSessions, "repl-*.json"))
        {
            try { foreach (Match m in ImageReference().Matches(File.ReadAllText(file))) used.Add(m.Value); }
            catch (IOException) { return; }
        }
        foreach (var image in Directory.EnumerateFiles(ReplImageStore.Root))
            if (ReplImageStore.IsValidId(Path.GetFileName(image)) && !used.Contains(Path.GetFileName(image)))
                TryDelete(image);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
