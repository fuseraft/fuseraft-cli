using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplCommandsReviewTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), $"fuseraft-review-{Guid.NewGuid():N}");

    public ReplCommandsReviewTests()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "one\n");
        Git("add", "a.txt");
        Commit("init");
    }

    public void Dispose()
    {
        try { Directory.Delete(_repo, recursive: true); } catch { }
    }

    private void Git(params string[] args) => Assert.Equal(0, ReplCommands.Git(_repo, args).Exit);

    private void Commit(string message) =>
        Git("-c", "user.email=t@t", "-c", "user.name=t", "-c", "commit.gpgsign=false", "commit", "-q", "-a", "-m", message);

    [Fact]
    public void CleanDefaultBranch_HasNothingToReview()
    {
        Assert.Null(ReplCommands.ResolveDiffTarget(_repo, "", out var error));
        Assert.Contains("Nothing to review", error);
    }

    [Fact]
    public void Uncommitted_IncludesUntrackedFiles()
    {
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "two\n");
        File.WriteAllText(Path.Combine(_repo, "new.txt"), "fresh\n");

        var target = ReplCommands.ResolveDiffTarget(_repo, "check errors", out _)!;
        var diff = ReplCommands.DiffText(_repo, target);

        Assert.Equal("uncommitted changes", target.Label);
        Assert.Equal("check errors", target.Focus);
        Assert.Contains("+two", diff);
        Assert.Contains("+fresh", diff);
    }

    [Fact]
    public void CleanFeatureBranch_ReviewsAgainstTheDefaultBranch()
    {
        Git("checkout", "-q", "-b", "feature");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "feature\n");
        Commit("change");

        var target = ReplCommands.ResolveDiffTarget(_repo, "", out _)!;

        Assert.Equal("this branch against main", target.Label);
        Assert.Contains("+feature", ReplCommands.DiffText(_repo, target));
    }

    [Fact]
    public void FlagsPickStagedBaseOrCommit_AndBadRefsAreReported()
    {
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "staged\n");
        Git("add", "a.txt");
        Assert.Equal("staged changes", ReplCommands.ResolveDiffTarget(_repo, "--staged", out _)!.Label);
        Assert.Equal("commit HEAD", ReplCommands.ResolveDiffTarget(_repo, "--commit HEAD", out _)!.Label);
        Assert.Null(ReplCommands.ResolveDiffTarget(_repo, "--base nope", out var error));
        Assert.Contains("isn't a commit", error);
    }

    [Fact]
    public void NotARepository_IsReported()
    {
        var plain = Directory.CreateTempSubdirectory("fuseraft-norepo-").FullName;
        try
        {
            Assert.Null(ReplCommands.ResolveDiffTarget(plain, "", out var error));
            Assert.Contains("git repository", error);
        }
        finally { Directory.Delete(plain, true); }
    }

    [Fact]
    public void Prompt_CarriesRulesFocusAndDiff_AndCutsALongDiff()
    {
        var target = new ReplCommands.DiffTarget("uncommitted changes", ["diff", "HEAD"], true, "the parser");
        var prompt = ReplCommands.BuildReviewPrompt(target, "+x\n", "No new dependencies.");
        Assert.Contains("No new dependencies.", prompt);
        Assert.Contains("Focus on: the parser", prompt);
        Assert.Contains("```diff\n+x", prompt);

        var cut = ReplCommands.BuildReviewPrompt(target, new string('a', ReplCommands.MaxReviewDiffChars + 10), null);
        Assert.Contains("run that command to read the rest", cut);
        Assert.True(cut.Length < ReplCommands.MaxReviewDiffChars + 3_000);
    }

    [Fact]
    public void InitPrompt_CreatesOrImproves_TheConfiguredFile()
    {
        Assert.StartsWith("Create AGENTS.md", ReplCommands.BuildInitPrompt(_repo, null, ""));

        var config = new fuseraft.Core.Models.Config.InstructionsConfig { FileNames = ["CLAUDE.md"] };
        Assert.StartsWith("Create CLAUDE.md", ReplCommands.BuildInitPrompt(_repo, config, "mention the db"));
        Assert.Contains("Also: mention the db", ReplCommands.BuildInitPrompt(_repo, config, "mention the db"));

        File.WriteAllText(Path.Combine(_repo, "AGENTS.md"), "# old");
        Assert.StartsWith("Improve AGENTS.md", ReplCommands.BuildInitPrompt(_repo, null, ""));
    }
}
