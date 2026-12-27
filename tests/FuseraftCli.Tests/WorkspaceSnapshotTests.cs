using fuseraft.Infrastructure.Agents.Acp;

namespace FuseraftCli.Tests;

public sealed class WorkspaceSnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fuseraft-snap-" + Guid.NewGuid().ToString("N")[..8]);

    public WorkspaceSnapshotTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string P(string name) => Path.Combine(_dir, name);

    private static void Touch(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        // Some filesystems keep a coarse write time; move it on so a rewrite of the same size is seen.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
    }

    [Fact]
    public async Task ChangesSince_FindsWrittenNewAndDeletedFiles_AndNotUntouchedOnes()
    {
        Touch(P("keep.txt"), "a");
        Touch(P("edit.txt"), "a");
        Touch(P("gone.txt"), "a");
        var before = (await WorkspaceSnapshot.TakeAsync(_dir))!;

        Touch(P("edit.txt"), "b");
        Touch(P("src/new.txt"), "n");
        File.Delete(P("gone.txt"));
        var changes = (await WorkspaceSnapshot.TakeAsync(_dir))!.ChangesSince(before);

        Assert.Equal(
            [(P("edit.txt"), false), (P("gone.txt"), true), (P(Path.Combine("src", "new.txt")), false)],
            changes.Select(c => (c.Path, c.Deleted)).OrderBy(c => c.Path, StringComparer.Ordinal));
    }

    [Fact]
    public async Task AWalk_SkipsDependencyAndBuildFolders()
    {
        Touch(P("node_modules/pkg/index.js"), "x");
        Touch(P("bin/app.dll"), "x");
        Touch(P("main.js"), "x");

        var snapshot = (await WorkspaceSnapshot.TakeAsync(_dir))!;

        Assert.Equal(1, snapshot.Count);
    }

    [Fact]
    public async Task InARepository_IgnoredFilesArentWatched()
    {
        if (!GitAvailable()) return;
        Git("init", "-q");
        Touch(P(".gitignore"), "*.log\n");
        Touch(P("app.py"), "x");
        var before = (await WorkspaceSnapshot.TakeAsync(_dir))!;

        Touch(P("debug.log"), "noise");
        Touch(P("app.py"), "y");
        var changes = (await WorkspaceSnapshot.TakeAsync(_dir))!.ChangesSince(before);

        Assert.Equal([P("app.py")], changes.Select(c => c.Path));
    }

    private static bool GitAvailable()
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", "--version") { RedirectStandardOutput = true, UseShellExecute = false });
            p!.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private void Git(params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = _dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(start)!;
        p.WaitForExit();
    }
}
