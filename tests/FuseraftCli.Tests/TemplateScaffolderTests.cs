using fuseraft.Cli.Templates;

namespace FuseraftCli.Tests;

public sealed class TemplateScaffolderTests
{
    private static readonly string Output = Path.Combine(Path.GetTempPath(), "fuseraft-scaffold-" + Guid.NewGuid().ToString("N")[..8], "config", "team.yaml");

    private static TeamTemplate Template(string team, IReadOnlyList<TemplateVariable>? variables = null, params TemplateFile[] others) =>
        new("demo", "Demo", "", TemplateSource.Path, "/tmp/demo", "team.yaml", variables ?? [],
            [new TemplateFile("team.yaml", team), .. others]);

    private static IReadOnlyDictionary<string, string?> Values(TeamTemplate t, params (string, string)[] given) =>
        TemplateScaffolder.ResolveValues(t, "gpt-4o", null, "shop", given.ToDictionary(g => g.Item1, g => g.Item2));

    [Fact]
    public void ResolveValues_BuiltinsThenDefaultsThenGiven()
    {
        var t = Template(TemplateLoaderTests.MinimalTeam, [new("testCommand", null, "npm test"), new("port", null, "80")]);

        var values = Values(t, ("PORT", "8080"));

        Assert.Equal("gpt-4o", values["model"]);
        Assert.Null(values["endpoint"]);
        Assert.Equal("shop", values["project"]);
        Assert.Equal("npm test", values["testCommand"]);
        Assert.Equal("8080", values["port"]);
    }

    [Fact]
    public void ResolveValues_UnknownGivenName_ListsTheTemplatesVariables() =>
        Assert.Contains("no variable 'colour'",
            Assert.Throws<TemplateException>(() => Values(Template(TemplateLoaderTests.MinimalTeam), ("colour", "red"))).Message);

    [Fact]
    public void ResolveValues_MissingRequired_SaysHowToPassIt()
    {
        var t  = Template(TemplateLoaderTests.MinimalTeam, [new("ticket", "Ticket ID", null)]);
        var ex = Assert.Throws<TemplateException>(() => Values(t));
        Assert.Contains("ticket (Ticket ID)", ex.Message);
        Assert.Contains("--var ticket=<value>", ex.Message);
    }

    [Fact]
    public void ResolveValues_ValueWithALineBreak_IsAnError() =>
        Assert.Contains("line break",
            Assert.Throws<TemplateException>(() => Values(Template(TemplateLoaderTests.MinimalTeam), ("project", "a\nb"))).Message);

    [Fact]
    public void Render_WritesTheTeamToTheOutputAndOtherFilesBesideIt()
    {
        var team = TemplateLoaderTests.MinimalTeam.Replace("  Worker:\n    model: default\n    tools: [FileSystem]\n    instructions: Do the work.", "  Worker: agents/worker.md");
        var t = Template(team, null, new TemplateFile("agents/worker.md", "---\nmodel: default\n---\nWork on {{project}}."));

        var scaffold = TemplateScaffolder.Render(t, Values(t), Output);

        Assert.Equal(Path.GetFullPath(Output), scaffold.Team.Path);
        Assert.Contains("modelId: gpt-4o", scaffold.Team.Content);
        Assert.DoesNotContain("endpoint", scaffold.Team.Content);
        var agent = Assert.Single(scaffold.OtherFiles);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Output))!, "agents", "worker.md"), agent.Path);
        Assert.Equal("---\nmodel: default\n---\nWork on shop.", agent.Content);
        Assert.Contains("Work on shop.", scaffold.Config.Agents.Single().Instructions);
        Assert.False(File.Exists(scaffold.Team.Path));
    }

    [Fact]
    public void Render_ATeamThatDoesNotLoad_IsATemplateErrorAndNothingIsWritten()
    {
        var t  = Template(TemplateLoaderTests.MinimalTeam.Replace("- to: end", "- to: Nobody"));
        var ex = Assert.Throws<TemplateException>(() => TemplateScaffolder.Render(t, Values(t), Output));
        Assert.Contains("doesn't produce a valid team file", ex.Message);
        Assert.Contains("Nobody", ex.Message);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Output)));
    }

    [Fact]
    public void Render_AMissingAgentFile_IsATemplateError()
    {
        var t = Template(TemplateLoaderTests.MinimalTeam.Replace("  Worker:\n    model: default\n    tools: [FileSystem]\n    instructions: Do the work.", "  Worker: agents/missing.md"));
        Assert.Contains("not found", Assert.Throws<TemplateException>(() => TemplateScaffolder.Render(t, Values(t), Output)).Message);
    }

    [Fact]
    public void Render_OutputPathThatCollidesWithAnotherFile_IsAnError()
    {
        var t = Template(TemplateLoaderTests.MinimalTeam, null, new TemplateFile("team2.yaml", "x"));
        var collide = Path.Combine(Path.GetDirectoryName(Output)!, "team2.yaml");
        Assert.Contains("choose another", Assert.Throws<TemplateException>(() => TemplateScaffolder.Render(t, Values(t), collide)).Message);
    }
}
