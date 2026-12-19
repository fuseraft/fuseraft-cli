using fuseraft.Cli.Templates;

namespace FuseraftCli.Tests;

public sealed class TemplateLoaderTests : IDisposable
{
    internal const string MinimalTeam = """
        team: Demo
        models:
          default:
            modelId: {{model}}
            endpoint: {{endpoint}}
        agents:
          Worker:
            model: default
            tools: [FileSystem]
            instructions: Do the work.
        flow:
          start: Worker
          steps:
            Worker:
              - to: end
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "fuseraft-template-loader-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string Folder(string name, params (string Path, string Content)[] files)
    {
        var dir = Path.Combine(_root, name);
        foreach (var (rel, content) in files)
        {
            var full = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void FolderWithOnlyTeamYaml_IsATemplateNamedAfterTheFolder()
    {
        var t = TemplateLoader.FromDirectory(Folder("review-team", ("team.yaml", MinimalTeam)), TemplateSource.User);

        Assert.Equal("review-team", t.Name);
        Assert.Equal("review-team", t.Title);
        Assert.Equal("team.yaml", t.TeamFile);
        Assert.Empty(t.Variables);
        Assert.Equal(TemplateSource.User, t.Source);
    }

    [Fact]
    public void TrailingSlash_StillNamesTheTemplateAfterTheFolder() =>
        Assert.Equal("review-team", TemplateLoader.FromDirectory(Folder("review-team", ("team.yaml", MinimalTeam)) + Path.DirectorySeparatorChar, TemplateSource.Path).Name);

    [Fact]
    public void Manifest_SetsNameTitleDescriptionAndVariables()
    {
        var t = TemplateLoader.FromDirectory(Folder("x",
            ("template.yaml", """
                name: reviewers
                title: Review Team
                description: Two reviewers.
                variables:
                  testCommand:
                    description: How to run the tests
                    default: npm test
                  ticket:
                    description: Ticket ID
                  port:
                    default: 8080
                """),
            ("team.yaml", MinimalTeam)), TemplateSource.Path);

        Assert.Equal("reviewers", t.Name);
        Assert.Equal("Review Team", t.Title);
        Assert.Equal("Two reviewers.", t.Description);
        Assert.Collection(t.Variables,
            v => { Assert.Equal("testCommand", v.Name); Assert.Equal("npm test", v.Default); Assert.False(v.Required); },
            v => { Assert.Equal("ticket", v.Name); Assert.True(v.Required); },
            v => Assert.Equal("8080", v.Default));
    }

    [Fact]
    public void OtherFiles_KeepTheirRelativePaths_AndDocsAndDotFilesAreSkipped()
    {
        var t = TemplateLoader.FromDirectory(Folder("x",
            ("team.yaml", MinimalTeam),
            ("agents/reviewer.md", "---\nrole: r\n---\nReview."),
            ("README.md", "how to use"),
            ("LICENSE", "MIT"),
            (".gitignore", "x"),
            (".git/config", "x"),
            ("docs/README.md", "kept: only the root README is documentation")), TemplateSource.Path);

        Assert.Equal(["agents/reviewer.md", "docs/README.md", "team.yaml"], t.Files.Select(f => f.RelativePath).Order());
        Assert.Equal(["agents/reviewer.md", "docs/README.md"], t.OtherFiles.Select(f => f.RelativePath).Order());
    }

    [Fact]
    public void TeamFile_CanBeNamedInTheManifest()
    {
        var t = TemplateLoader.FromDirectory(Folder("x", ("template.yaml", "teamFile: crew.yaml"), ("crew.yaml", MinimalTeam)), TemplateSource.Path);
        Assert.Equal("crew.yaml", t.Team.RelativePath);
    }

    [Theory]
    [InlineData("colour: blue", "unknown field 'colour'")]
    [InlineData("name: My Team", "can't name a template")]
    [InlineData("teamFile: missing.yaml", "'missing.yaml' doesn't exist")]
    [InlineData("teamFile: sub/team.yaml", "not in a subfolder")]
    [InlineData("variables:\n  model:\n    default: x", "'model' is built in")]
    [InlineData("variables:\n  test-cmd:\n    default: x", "a variable name is")]
    [InlineData("name: a\nName: b", "same field written twice")]
    public void BadManifest_IsAnError(string manifest, string expected)
    {
        var dir = Folder("x", ("template.yaml", manifest), ("team.yaml", MinimalTeam));
        Assert.Contains(expected, Assert.Throws<TemplateException>(() => TemplateLoader.FromDirectory(dir, TemplateSource.Path)).Message);
    }

    [Fact]
    public void NoTeamFile_IsAnError() =>
        Assert.Contains("no team file",
            Assert.Throws<TemplateException>(() => TemplateLoader.FromDirectory(Folder("x", ("notes.md", "x")), TemplateSource.Path)).Message);

    [Fact]
    public void FolderNameThatIsNotASlug_NeedsAManifestName() =>
        Assert.Contains("set 'name:'",
            Assert.Throws<TemplateException>(() => TemplateLoader.FromDirectory(Folder("My Team", ("team.yaml", MinimalTeam)), TemplateSource.Path)).Message);

    [Fact]
    public void LoneFile_IsATemplateThatWritesOnlyThatFile()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "Research-Team.yaml");
        File.WriteAllText(file, MinimalTeam);

        var t = TemplateLoader.FromFile(file);

        Assert.Equal("research-team", t.Name);
        Assert.Equal(TemplateSource.Path, t.Source);
        Assert.Single(t.Files);
        Assert.Equal("Research-Team.yaml", t.Team.RelativePath);
    }

    [Fact]
    public void LoneFile_BringsTheAgentFilesItNamesFromItsFolder()
    {
        var dir = Folder("examples",
            ("team.yaml", MinimalTeam.Replace("  Worker:\n    model: default\n    tools: [FileSystem]\n    instructions: Do the work.", "  Worker: agents/worker.md")),
            ("agents/worker.md", "---\nmodel: default\n---\nWork."));

        var t = TemplateLoader.FromFile(Path.Combine(dir, "team.yaml"));

        Assert.Equal(["agents/worker.md"], t.OtherFiles.Select(f => f.RelativePath));
    }

    [Fact]
    public void Builtins_AreEmbedded() =>
        Assert.Contains(TemplateLoader.Builtins(), t => t.Name == "solo" && t.Source == TemplateSource.Builtin);
}
