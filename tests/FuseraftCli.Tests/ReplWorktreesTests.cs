using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class ReplWorktreesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-wt-").FullName;
    private readonly string? _previousHome = Environment.GetEnvironmentVariable("FUSERAFT_HOME");
    private string Repo => Path.Combine(_root, "repo");

    public ReplWorktreesTests()
    {
        Environment.SetEnvironmentVariable("FUSERAFT_HOME", Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(Repo, "src"));
        Git(Repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(Repo, "src", "a.txt"), "one\n");
        Git(Repo, "add", "-A");
        Git(Repo, "-c", "user.email=t@t", "-c", "user.name=t", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("FUSERAFT_HOME", _previousHome);
        try { Directory.Delete(_root, true); } catch { }
    }

    private static void Git(string cwd, params string[] args) => Assert.Equal(0, ReplCommands.Git(cwd, args).Exit);

    [Fact]
    public void Ensure_CreatesABranchOutsideTheProject_AndReusesIt()
    {
        var tree = ReplWorktrees.Ensure(Path.Combine(Repo, "src"), "feature-x", out var error)!;
        Assert.Null(error);
        Assert.Equal("fuseraft/feature-x", tree.Branch);
        Assert.False(tree.Path.StartsWith(Repo, StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(tree.Path, "src", "a.txt")));
        Assert.Equal(Path.Combine(tree.Path, "src"), ReplWorktrees.Mirror(tree, Path.Combine(Repo, "src")));

        var again = ReplWorktrees.Ensure(Repo, "feature-x", out _)!;
        Assert.Equal(tree.Path, again.Path);
        Assert.Equal(tree.Base, again.Base);
    }

    [Fact]
    public void BadNamesAndNonRepos_AreRefused()
    {
        Assert.Null(ReplWorktrees.Ensure(Repo, "Bad Name", out var error));
        Assert.Contains("isn't a usable worktree name", error);
        Assert.Null(ReplWorktrees.Ensure(_root, "ok", out error));
        Assert.Contains("needs a git repository", error);
    }

    [Fact]
    public void Remove_KeepsUnmergedWork_UnlessForced()
    {
        var tree = ReplWorktrees.Ensure(Repo, "w1", out _)!;
        Assert.Null(ReplWorktrees.Remove(ReplWorktrees.Ensure(Repo, "w0", out _)!, force: false));

        File.WriteAllText(Path.Combine(tree.Path, "new.txt"), "work\n");
        Assert.True(ReplWorktrees.HasWork(tree));
        Assert.Contains("so it was kept", ReplWorktrees.Remove(tree, force: false));
        Assert.True(Directory.Exists(tree.Path));

        Assert.Null(ReplWorktrees.Remove(tree, force: true));
        Assert.False(Directory.Exists(tree.Path));
        Assert.NotEqual(0, ReplCommands.Git(Repo, "rev-parse", "--verify", "-q", "refs/heads/fuseraft/w1").Exit);
    }

    [Fact]
    public void CommittedWork_CountsAsWork_AndAppliesAsUncommittedChanges()
    {
        var tree = ReplWorktrees.Ensure(Repo, "w2", out _)!;
        File.WriteAllText(Path.Combine(tree.Path, "src", "a.txt"), "two\n");
        Git(tree.Path, "-c", "user.email=t@t", "-c", "user.name=t", "-c", "commit.gpgsign=false", "commit", "-q", "-am", "edit");
        File.WriteAllText(Path.Combine(tree.Path, "added.txt"), "new file\n");
        Assert.True(ReplWorktrees.HasWork(tree));
        Assert.Contains("added.txt", ReplWorktrees.Diff(tree, stat: true));

        Assert.Null(ReplWorktrees.ApplyTo(tree, Repo));
        Assert.Equal("two\n", File.ReadAllText(Path.Combine(Repo, "src", "a.txt")));
        Assert.Equal("new file\n", File.ReadAllText(Path.Combine(Repo, "added.txt")));
        Assert.Equal("init", ReplCommands.Git(Repo, "log", "-1", "--format=%s").Out.Trim());
    }

    [Fact]
    public void ApplyingNothing_IsAnError()
    {
        var tree = ReplWorktrees.Ensure(Repo, "w3", out _)!;
        Assert.Contains("changed nothing", ReplWorktrees.ApplyTo(tree, Repo));
    }
}

public sealed class ReplBackgroundTasksTests
{
    private static BackgroundTask Job() => new()
    {
        Id = 1, Task = "fix the parser", Approve = "edits",
        Tree = new ReplWorktrees.Worktree("t", "/tmp/t", "fuseraft/t", "abc", "/tmp/repo"),
    };

    [Fact]
    public void ExecArgs_RunExecWithTheModelAndApproval()
    {
        Assert.Equal(["exec", "--approve", "all", "-o", "json", "--model", "m1", "do it"], ReplBackgroundTasks.ExecArgs("do it", "m1", "all"));
    }

    [Fact]
    public void Finish_ReadsExecsSummary()
    {
        var ok = Job();
        ReplBackgroundTasks.Finish(ok, """{"ok":true,"reply":"Fixed it.","error":null}""", 0);
        Assert.Equal(("done", "Fixed it."), (ok.Status, ok.Reply));

        var failed = Job();
        ReplBackgroundTasks.Finish(failed, """{"ok":false,"reply":null,"error":"Connection refused"}""", 1);
        Assert.Equal(("failed", "Connection refused"), (failed.Status, failed.Error));

        var garbage = Job();
        ReplBackgroundTasks.Finish(garbage, "not json", 3);
        Assert.Equal(("failed", "it exited with 3"), (garbage.Status, garbage.Error));

        var stopped = Job();
        stopped.Status = "stopped";
        ReplBackgroundTasks.Finish(stopped, """{"ok":true}""", 0);
        Assert.Equal("stopped", stopped.Status);
    }

    [Theory]
    [InlineData("fix it", "edits", "fix it", null)]
    [InlineData("--approve all run the tests", "all", "run the tests", null)]
    [InlineData("--approve nope x", "nope", "x", "--approve takes")]
    [InlineData("  ", "edits", "", "Usage")]
    public void ParseBackground_ReadsApproveAndTask(string arg, string approve, string task, string? error)
    {
        var parsed = ReplCommands.ParseBackground(arg);
        Assert.Equal(approve, parsed.Approve);
        Assert.Equal(task, parsed.Task);
        if (error is null) Assert.Null(parsed.Error); else Assert.Contains(error, parsed.Error);
    }
}
