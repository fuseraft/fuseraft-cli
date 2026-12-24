using System.Diagnostics;
using System.Text.Json;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>A task handed to the background: a <c>fuseraft exec</c> run in its own worktree.</summary>
internal sealed class BackgroundTask
{
    public required int Id { get; init; }
    public required string Task { get; init; }
    public required ReplWorktrees.Worktree Tree { get; init; }
    public required string Approve { get; init; }
    public DateTime StartedAt { get; } = DateTime.UtcNow;
    public Process? Process { get; set; }
    public string Status { get; set; } = "running";
    public string? Reply { get; set; }
    public string? Error { get; set; }
    public bool Announced { get; set; }

    public string Label => Task.Length > 60 ? Task[..57] + "…" : Task;
}

/// <summary>Starts, tracks and finishes the session's background tasks.</summary>
internal static class ReplBackgroundTasks
{
    /// <summary>The <c>fuseraft exec</c> arguments that run <paramref name="task"/>.</summary>
    internal static List<string> ExecArgs(string task, string model, string approve) =>
        ["exec", "--approve", approve, "-o", "json", "--model", model, task];

    public static BackgroundTask? Start(ReplSessionContext ctx, string task, string approve, out string? error)
    {
        error = null;
        var id = ctx.BackgroundTasks.Count == 0 ? 1 : ctx.BackgroundTasks.Max(t => t.Id) + 1;
        var tree = ReplWorktrees.Ensure(ctx.Cwd, $"task-{ctx.SessionId}-{id}", out error);
        if (tree is null) return null;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) { error = "Couldn't find the fuseraft program to run the task with."; return null; }
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = ReplWorktrees.Mirror(tree, ctx.Cwd), UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in ExecArgs(task, ctx.ModelId, approve)) start.ArgumentList.Add(arg);

        var job = new BackgroundTask { Id = id, Task = task, Tree = tree, Approve = approve };
        try { job.Process = Process.Start(start); }
        catch (Exception ex) { error = $"Couldn't start the task: {ex.Message}"; ReplWorktrees.Remove(tree, force: true); return null; }
        if (job.Process is null) { error = "Couldn't start the task."; ReplWorktrees.Remove(tree, force: true); return null; }
        job.Process.StandardInput.Close();
        var output = job.Process.StandardOutput.ReadToEndAsync();
        _ = job.Process.StandardError.ReadToEndAsync();
        ctx.BackgroundTasks.Add(job);
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await job.Process.WaitForExitAsync();
            Finish(job, await output, job.Process.ExitCode);
        });
        return job;
    }

    /// <summary>Records how the run ended, from exec's JSON summary.</summary>
    internal static void Finish(BackgroundTask job, string stdout, int exitCode)
    {
        if (job.Status == "stopped") return;
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            job.Reply = root.TryGetProperty("reply", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            job.Error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            job.Status = root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True ? "done" : "failed";
        }
        catch (JsonException)
        {
            job.Status = "failed";
            job.Error = exitCode == 0 ? "it printed no summary" : $"it exited with {exitCode}";
        }
    }

    /// <summary>The line announcing a finished task, once; null when there's nothing new.</summary>
    public static IEnumerable<string> TakeAnnouncements(ReplSessionContext ctx)
    {
        foreach (var job in ctx.BackgroundTasks.Where(j => j.Status is "done" or "failed" && !j.Announced))
        {
            job.Announced = true;
            yield return job.Status == "done"
                ? $"Background task {job.Id} finished: {job.Label}. /tasks {job.Id} shows what it did; /apply {job.Id} brings its changes here."
                : $"Background task {job.Id} failed: {job.Label}{(job.Error is null ? "" : $" ({job.Error})")}. /tasks {job.Id} has more.";
        }
    }

    /// <summary>Stops the tasks still running when the session ends; their worktrees are kept.</summary>
    public static int StopAll(ReplSessionContext ctx)
    {
        var stopped = 0;
        foreach (var job in ctx.BackgroundTasks.Where(j => j.Status == "running"))
        {
            job.Status = "stopped";
            try { job.Process?.Kill(entireProcessTree: true); stopped++; } catch { }
        }
        return stopped;
    }
}
