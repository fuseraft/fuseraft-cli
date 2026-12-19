using fuseraft.Cli.Commands.Skills;
using fuseraft.Core;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class SkillGitSourceTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fuseraft_skill_git_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _home;
    private readonly string _repo;

    public SkillGitSourceTests()
    {
        _home = Path.Combine(_root, "home");
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_repo);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        SkillGitSource.DeleteClone(_root);
    }

    private string RepoUrl => new Uri(_repo).AbsoluteUri;

    private void Put(string relative, string content)
    {
        var full = Path.Combine(_repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private void PutSkill(string folder, string name, string body = "Steps.") =>
        Put(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: \"Does {name}.\"\n---\n\n{body}");

    private async Task CommitAsync(params string[] extra)
    {
        await GitAsync("init", "-q", "-b", "main");
        await GitAsync("add", "-A");
        await GitAsync("-c", "user.email=t@example.com", "-c", "user.name=t", "-c", "commit.gpgsign=false", "commit", "-qm", "skills");
        foreach (var branch in extra) await GitAsync("branch", branch);
    }

    private async Task GitAsync(params string[] args)
    {
        var r = await ProcessHelper.RunAsync("git", args, _repo);
        Assert.True(r.Succeeded, $"git {string.Join(' ', args)} failed: {r.Stderr}");
    }

    [Theory]
    [InlineData("https://example.com/org/skills.git", true)]
    [InlineData("ssh://git@example.com/org/skills.git", true)]
    [InlineData("git@example.com:org/skills.git", true)]
    [InlineData("file:///tmp/skills", true)]
    [InlineData("http://example.com/org/skills.git", false)]
    [InlineData("git://example.com/org/skills.git", false)]
    [InlineData("./skills/commit", false)]
    [InlineData("~/skills/commit", false)]
    [InlineData("git@", false)]
    public void IsGitUrl(string source, bool expected) => Assert.Equal(expected, SkillGitSource.IsGitUrl(source));

    [Theory]
    [InlineData("http://example.com/org/skills.git", true)]
    [InlineData("GIT://example.com/org/skills.git", true)]
    [InlineData("https://example.com/org/skills.git", false)]
    [InlineData("./http-skill", false)]
    public void IsUnencryptedUrl(string source, bool expected) => Assert.Equal(expected, SkillGitSource.IsUnencryptedUrl(source));

    [Fact]
    public void FindSkill_TheRootSkill()
    {
        PutSkill(".", "solo");

        Assert.Equal(Path.GetFullPath(_repo), SkillGitSource.FindSkill(_repo, null).Dir);
    }

    [Fact]
    public void FindSkill_TheOnlyNestedSkill()
    {
        PutSkill("skills/commit", "commit");

        Assert.Equal(Path.Combine(Path.GetFullPath(_repo), "skills", "commit"), SkillGitSource.FindSkill(_repo, null).Dir);
    }

    [Fact]
    public void FindSkill_SeveralSkills_AsksForAPath_AndListsThem()
    {
        PutSkill("skills/commit", "commit");
        PutSkill("skills/review", "review");

        var (dir, error) = SkillGitSource.FindSkill(_repo, null);

        Assert.Null(dir);
        Assert.Contains("Pick one with --path", error);
        Assert.Contains("skills/commit", error);
        Assert.Contains("skills/review", error);
    }

    [Theory]
    [InlineData("skills/review")]
    [InlineData("skills/review/SKILL.md")]
    [InlineData("skills/review/")]
    public void FindSkill_APath(string path)
    {
        PutSkill("skills/commit", "commit");
        PutSkill("skills/review", "review");

        Assert.Equal(Path.Combine(Path.GetFullPath(_repo), "skills", "review"), SkillGitSource.FindSkill(_repo, path).Dir);
    }

    [Theory]
    [InlineData("../home")]
    [InlineData("skills/../../home")]
    public void FindSkill_APathOutsideTheRepository_IsRefused(string path)
    {
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        File.WriteAllText(Path.Combine(_root, "home", "SKILL.md"), "---\nname: home\n---\n");

        Assert.Contains("outside the repository", SkillGitSource.FindSkill(_repo, path).Error);
    }

    [Fact]
    public void FindSkill_NoSkill()
    {
        Put("README.md", "nothing here");

        Assert.Equal("The repository has no SKILL.md.", SkillGitSource.FindSkill(_repo, null).Error);
    }

    [Fact]
    public async Task Clone_ABadUrl_SaysWhy()
    {
        var error = await SkillGitSource.CloneAsync(new Uri(Path.Combine(_root, "missing")).AbsoluteUri, null, Path.Combine(_root, "c"), CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public async Task Add_FromARepositoryWithSeveralSkills_InstallsThePathItsGiven()
    {
        PutSkill("skills/commit", "commit");
        PutSkill("skills/review", "review", "Review steps.");
        Put("skills/review/references/guide.md", "guide");
        await CommitAsync();

        Assert.Equal(1, await SkillsAddCommand.AddFromGitAsync(new SkillsAddSettings { Source = RepoUrl }, CancellationToken.None));
        Assert.Equal(0, await SkillsAddCommand.AddFromGitAsync(new SkillsAddSettings { Source = RepoUrl, Path = "skills/review" }, CancellationToken.None));

        var installed = Path.Combine(FuseraftPaths.GlobalSkills, "review");
        Assert.Contains("Review steps.", File.ReadAllText(Path.Combine(installed, "SKILL.md")));
        Assert.Equal("guide", File.ReadAllText(Path.Combine(installed, "references", "guide.md")));
        Assert.False(Directory.Exists(Path.Combine(installed, ".git")));
        Assert.False(Directory.Exists(Path.Combine(FuseraftPaths.GlobalSkills, "commit")));
    }

    [Fact]
    public async Task Add_FromABranch()
    {
        PutSkill(".", "solo", "Main steps.");
        await CommitAsync();
        await GitAsync("checkout", "-q", "-b", "next");
        PutSkill(".", "solo", "Next steps.");
        await GitAsync("-c", "user.email=t@example.com", "-c", "user.name=t", "-c", "commit.gpgsign=false", "commit", "-qam", "next");
        await GitAsync("checkout", "-q", "main");

        Assert.Equal(0, await SkillsAddCommand.AddFromGitAsync(new SkillsAddSettings { Source = RepoUrl, Ref = "next" }, CancellationToken.None));

        Assert.Contains("Next steps.", File.ReadAllText(Path.Combine(FuseraftPaths.GlobalSkills, "solo", "SKILL.md")));
    }

    [Fact]
    public async Task Add_ALinkInTheRepository_NeverBringsInAFileFromThisMachine()
    {
        if (OperatingSystem.IsWindows()) return;
        var secret = Path.Combine(_root, "secret.txt");
        File.WriteAllText(secret, "private-value");
        PutSkill(".", "linky");
        File.CreateSymbolicLink(Path.Combine(_repo, "notes.md"), secret);
        await CommitAsync();

        Assert.Equal(0, await SkillsAddCommand.AddFromGitAsync(new SkillsAddSettings { Source = RepoUrl }, CancellationToken.None));

        var notes = Path.Combine(FuseraftPaths.GlobalSkills, "linky", "notes.md");
        Assert.True(!File.Exists(notes) || !File.ReadAllText(notes).Contains("private-value"));
        Assert.True(!File.Exists(notes) || new FileInfo(notes).LinkTarget is null);
    }

    [Fact]
    public void Settings_PathAndRef_OnlyWithAGitUrl()
    {
        Assert.False(new SkillsAddSettings { Source = "./skill", Path = "x" }.Validate().Successful);
        Assert.True(new SkillsAddSettings { Source = "https://example.com/s.git", Ref = "main" }.Validate().Successful);
        Assert.True(new SkillsAddSettings { Source = "./skill" }.Validate().Successful);
    }
}
