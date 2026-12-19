using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary><c>git_diff</c>'s paths and range, <c>git_log</c>'s paths, and <c>git_blame</c>, against a real repository.</summary>
public sealed class GitPluginHistoryTests : IDisposable
{
    private readonly string _repo = Directory.CreateTempSubdirectory("fuseraft_githist_").FullName;

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
            File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_repo, recursive: true);
    }

    private async Task GitAsync(params string[] args)
    {
        var r = await ProcessHelper.RunAsync("git", args, _repo);
        Assert.True(r.Succeeded, $"git {string.Join(' ', args)} failed: {r.Stderr}");
    }

    private void Put(string relative, string content)
    {
        var full = Path.Combine(_repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    // Three commits: "first" adds a.txt, b.txt and .env; "second" changes a.txt line 2; "third" changes b.txt.
    private async Task<GitPlugin> RepoAsync(string? sandboxRoot = null)
    {
        await GitAsync("init", "-q");
        await GitAsync("config", "user.email", "t@example.com");
        await GitAsync("config", "user.name", "Tess");
        await GitAsync("config", "commit.gpgsign", "false");

        Put("a.txt", "a1\na2\na3\n");
        Put("b.txt", "b1\n");
        Put("src/.env", "TOKEN=blame-secret-marker\n");
        await GitAsync("add", "-A");
        await GitAsync("commit", "-qm", "first");
        Put("a.txt", "a1\na2-second\na3\n");
        await GitAsync("commit", "-qam", "second");
        Put("b.txt", "b1-third\n");
        await GitAsync("commit", "-qam", "third");

        return new GitPlugin(sandboxRoot: sandboxRoot ?? _repo, denyPatterns: DefaultSecurityPolicy.MergeFileSystemDeny(null));
    }

    [Fact]
    public async Task Diff_Paths_ShowOnlyThoseFiles()
    {
        var git = await RepoAsync();
        Put("a.txt", "a1\na2-second\na3\nworking-a\n");
        Put("b.txt", "b1-third\nworking-b\n");

        var diff = await git.DiffAsync(paths: "a.txt");

        Assert.Contains("working-a", diff);
        Assert.DoesNotContain("working-b", diff);
    }

    [Fact]
    public async Task Diff_Range_ComparesCommits()
    {
        var git = await RepoAsync();

        var diff = await git.DiffAsync(range: "HEAD~2 HEAD~1");

        Assert.Contains("+a2-second", diff);
        Assert.DoesNotContain("b1-third", diff);
        Assert.Contains("+b1-third", await git.DiffAsync(range: "HEAD~1..HEAD", paths: "b.txt"));
    }

    [Fact]
    public async Task Diff_AnOptionInRange_IsRefused_AndWritesNothing()
    {
        var git = await RepoAsync();
        var leak = Path.Combine(_repo, "leak.txt");

        var result = await git.DiffAsync(range: $"HEAD~2 --output={leak}");

        Assert.Contains("[DENIED]", result);
        Assert.False(File.Exists(leak));
    }

    [Fact]
    public async Task Diff_APathStartingWithADash_StaysAPath()
    {
        var git = await RepoAsync();
        var leak = Path.Combine(_repo, "leak.txt");

        await git.DiffAsync(range: "HEAD~2", paths: $"--output={leak}");

        Assert.False(File.Exists(leak));
    }

    [Fact]
    public async Task Log_Paths_KeepOnlyCommitsTouchingThem()
    {
        var git = await RepoAsync();

        var log = await git.LogAsync(paths: "b.txt");

        Assert.Contains("third", log);
        Assert.Contains("first", log);
        Assert.DoesNotContain("second", log);
    }

    [Fact]
    public async Task Log_PathsAfterARefThatAlreadyHasPathspecs_StillWork()
    {
        var git = await RepoAsync();

        var log = await git.LogAsync(@ref: "HEAD -- a.txt", paths: "b.txt");

        Assert.Contains("second", log);
        Assert.Contains("third", log);
    }

    [Fact]
    public async Task Blame_ALineRange_ShowsWhoChangedThoseLines()
    {
        var git = await RepoAsync();

        var blame = await git.BlameAsync("a.txt", startLine: 2, endLine: 3);

        Assert.Contains("a2-second", blame);
        Assert.Contains("a3", blame);
        Assert.Contains("Tess", blame);
        // Match line content, not the whole line: a commit hash can contain "a1".
        Assert.DoesNotMatch(@"(?m)\) a1$", blame);
    }

    [Fact]
    public async Task Blame_AtARef_ShowsTheFileAsItWas()
    {
        var git = await RepoAsync();

        var blame = await git.BlameAsync("a.txt", @ref: "HEAD~2");

        Assert.Contains("a2", blame);
        Assert.DoesNotContain("a2-second", blame);
    }

    [Fact]
    public async Task Blame_AProtectedFile_IsRefused()
    {
        var git = await RepoAsync();

        var blame = await git.BlameAsync("src/.env");

        Assert.Contains("[DENIED]", blame);
        Assert.DoesNotContain("blame-secret-marker", blame);
    }

    [Fact]
    public async Task Blame_AFileOutsideTheSandbox_IsRefused()
    {
        Directory.CreateDirectory(Path.Combine(_repo, "src"));
        var git = await RepoAsync(sandboxRoot: Path.Combine(_repo, "src"));

        var blame = await git.BlameAsync("../a.txt", repoPath: Path.Combine(_repo, "src"));

        Assert.Contains("outside the configured sandbox", blame);
        Assert.DoesNotContain("a2-second", blame);
    }

    [Fact]
    public async Task Blame_AnOptionAsRef_AndABackwardsRange_AreRefused()
    {
        var git = await RepoAsync();

        Assert.Contains("[DENIED]", await git.BlameAsync("a.txt", @ref: "--contents=/etc/passwd"));
        Assert.Contains("endLine can't come before startLine", await git.BlameAsync("a.txt", startLine: 3, endLine: 1));
    }
}
