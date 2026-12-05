using fuseraft.Cli.Commands;
using fuseraft.Cli.Team;
using fuseraft.Cli.Templates;

namespace FuseraftCli.Tests;

/// <summary>Every built-in template, and every shipped example, must load, route correctly and pass the template check.</summary>
public sealed class BuiltinTemplatesTests
{
    private static readonly IReadOnlyList<TeamTemplate> Builtins = TemplateLoader.Builtins();

    public static TheoryData<string, string?> TemplatesWithEndpoints()
    {
        var data = new TheoryData<string, string?>();
        foreach (var t in TemplateCatalog.BuiltinOrder)
        {
            data.Add(t, null);
            data.Add(t, "https://example.com/v1");
        }
        return data;
    }

    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (var t in TemplateCatalog.BuiltinOrder) data.Add(t);
        return data;
    }

    public static TheoryData<string> Examples()
    {
        var data = new TheoryData<string>();
        foreach (var f in Directory.GetFiles(Path.Combine(RepoRoot(), "config", "examples"), "*.yaml").Order())
            data.Add(Path.GetFileName(f));
        return data;
    }

    internal static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "templates")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new DirectoryNotFoundException("templates");
    }

    internal static Scaffold Render(string name, string? endpoint)
    {
        var template = Builtins.Single(t => t.Name == name);
        var values   = TemplateScaffolder.ResolveValues(template, "gpt-4o", endpoint, "demo", new Dictionary<string, string>());
        return TemplateScaffolder.Render(template, values, Path.Combine(Path.GetTempPath(), $"init-{name}", "team.yaml"));
    }

    [Fact]
    public void BuiltinOrder_NamesEveryEmbeddedTemplate() =>
        Assert.Equal(TemplateCatalog.BuiltinOrder.Order(), Builtins.Select(t => t.Name).Order());

    // The templates/ folder is the source; the binary embeds it. A file added on disk but not embedded
    // (or the reverse) would ship a different template from the one in the repo.
    [Fact]
    public void Embedded_MatchesTheTemplatesFolder()
    {
        var root = Path.Combine(RepoRoot(), "templates");
        foreach (var t in Builtins)
        {
            var onDisk = TemplateLoader.FromDirectory(Path.Combine(root, t.Name), TemplateSource.Path);
            Assert.Equal(onDisk.Files.Select(f => (f.RelativePath, f.Content.ReplaceLineEndings("\n"))),
                         t.Files.Select(f => (f.RelativePath, f.Content.ReplaceLineEndings("\n"))));
            Assert.Equal(onDisk.Title, t.Title);
        }
    }

    [Theory]
    [MemberData(nameof(TemplatesWithEndpoints))]
    public void Template_Compiles(string name, string? endpoint)
    {
        var cfg = Render(name, endpoint).Config;

        Assert.NotEmpty(cfg.Agents);
        var models = cfg.Models.Values.Concat(cfg.Agents.Select(a => a.Model));
        Assert.Contains(models, m => m.ModelId == "gpt-4o");
        if (endpoint is null)
            Assert.DoesNotContain(cfg.Models.Values, m => !string.IsNullOrEmpty(m.Endpoint));
        else
            Assert.Contains(cfg.Models.Values, m => m.Endpoint == endpoint);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Template_PassesTheTemplateCheckCleanly(string name) =>
        Assert.Empty(TemplatesCommands.Check(Builtins.Single(t => t.Name == name)));

    [Theory]
    [MemberData(nameof(Names))]
    public void Template_HasATitleAndDescription(string name)
    {
        var t = Builtins.Single(t => t.Name == name);
        Assert.NotEqual(t.Name, t.Title);
        Assert.False(string.IsNullOrWhiteSpace(t.Description));
    }

    // Reading and session-context rules come from fuseraft's own prompt now; a template restating
    // the old slicing advice would contradict it.
    [Theory]
    [MemberData(nameof(Names))]
    public void Template_DoesNotSayToSliceFiles(string name)
    {
        var text = string.Join('\n', Builtins.Single(t => t.Name == name).Files.Select(f => f.Content));
        Assert.DoesNotContain("never cold-read", text);
        Assert.DoesNotContain("get_file_summary first", text);
    }

    [Theory]
    [MemberData(nameof(Examples))]
    public void Example_Compiles(string file) =>
        Assert.NotEmpty(TeamConfigLoader.LoadAndCompile(Path.Combine(RepoRoot(), "config", "examples", file)).Agents);

    [Theory]
    [MemberData(nameof(Examples))]
    public void Example_InstructionsNameOnlyRealRoutes(string file) =>
        Assert.Empty(TeamLint.MissingRoutes(TeamConfigLoader.LoadAndCompile(Path.Combine(RepoRoot(), "config", "examples", file))));

    // Any example can be the starting point for init: fuseraft init --template config/examples/<file>.
    [Theory]
    [MemberData(nameof(Examples))]
    public void Example_WorksAsATemplate(string file)
    {
        var catalog  = TemplateCatalog.Discover(null, null, Builtins);
        var template = catalog.Resolve(Path.Combine(RepoRoot(), "config", "examples", file));
        Assert.DoesNotContain(TemplatesCommands.Check(template), i => i.Level == "error");
    }
}
