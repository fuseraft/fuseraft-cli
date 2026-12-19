using fuseraft.Cli.Templates;

namespace FuseraftCli.Tests;

public sealed class TemplateCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fuseraft-template-catalog-" + Guid.NewGuid().ToString("N")[..8]);
    private string ProjectDir => Path.Combine(_root, "project");
    private string UserDir    => Path.Combine(_root, "user");

    private static readonly IReadOnlyList<TeamTemplate> Builtins = TemplateLoader.Builtins();

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private void Template(string scopeDir, string folder, string? manifest = null)
    {
        var dir = Path.Combine(scopeDir, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "team.yaml"), TemplateLoaderTests.MinimalTeam);
        if (manifest is not null) File.WriteAllText(Path.Combine(dir, "template.yaml"), manifest);
    }

    private TemplateCatalog Discover() => TemplateCatalog.Discover(ProjectDir, UserDir, Builtins);

    [Fact]
    public void NoUserOrProjectTemplates_ListsTheBuiltinsInPickerOrder() =>
        Assert.Equal(TemplateCatalog.BuiltinOrder, Discover().Templates.Select(t => t.Name));

    [Fact]
    public void ProjectBeatsUserBeatsBuiltin()
    {
        Template(UserDir, "swe");
        Template(ProjectDir, "swe");
        Template(UserDir, "mine");

        var catalog = Discover();

        Assert.Equal(TemplateSource.Project, catalog.Find("swe")!.Source);
        Assert.Equal(TemplateSource.User, catalog.Find("mine")!.Source);
        Assert.Equal(2, catalog.Shadowed.Count(s => s.By.Source == TemplateSource.Project));
        // An overridden built-in keeps its place in the picker; the user's own templates come after.
        Assert.Equal("swe", catalog.Templates[1].Name);
        Assert.Equal("mine", catalog.Templates[^1].Name);
    }

    [Fact]
    public void BrokenTemplate_IsReportedAndTheRestStillLoad()
    {
        Template(UserDir, "broken", "colour: red");
        Template(UserDir, "fine");

        var catalog = Discover();

        Assert.NotNull(catalog.Find("fine"));
        Assert.Null(catalog.Find("broken"));
        Assert.Contains(catalog.Problems, p => p.Contains("colour"));
    }

    [Fact]
    public void TwoFoldersWithTheSameNameInOneScope_SecondIsReported()
    {
        Template(UserDir, "a", "name: same");
        Template(UserDir, "b", "name: same");

        var catalog = Discover();

        Assert.EndsWith(Path.Combine("user", "a"), catalog.Find("same")!.Location);
        Assert.Contains(catalog.Problems, p => p.Contains("named 'same'"));
    }

    [Fact]
    public void Resolve_ByNameIgnoresCase() =>
        Assert.Equal("solo", Discover().Resolve("SOLO").Name);

    [Fact]
    public void Resolve_Path_LoadsAFolderAFileOrAManifest()
    {
        Template(_root, "folder");
        var catalog = Discover();

        Assert.Equal("folder", catalog.Resolve(Path.Combine(_root, "folder")).Name);
        Assert.Equal("team", catalog.Resolve(Path.Combine(_root, "folder", "team.yaml")).Name);
        File.WriteAllText(Path.Combine(_root, "folder", "template.yaml"), "title: T");
        Assert.Equal("folder", catalog.Resolve(Path.Combine(_root, "folder", "template.yaml")).Name);
    }

    [Fact]
    public void Resolve_MissingPath_SaysNotFound() =>
        Assert.Contains("not found", Assert.Throws<TemplateException>(() => Discover().Resolve("./nope")).Message);

    [Fact]
    public void Resolve_UnknownName_ListsTemplatesAndHowToUseAPath()
    {
        var ex = Assert.Throws<TemplateException>(() => Discover().Resolve("nope"));
        Assert.Contains("Unknown template 'nope'", ex.Message);
        Assert.Contains("solo, swe", ex.Message);
        Assert.Contains("pass its path", ex.Message);
    }

    [Theory]
    [InlineData("pipeline", "use 'swe'")]
    [InlineData("greenfield", "use 'swe'")]
    [InlineData("devops", "config/examples/devops-team.yaml")]
    public void Resolve_RetiredBuiltin_SaysWhatToUseInstead(string name, string expected)
    {
        var ex = Assert.Throws<TemplateException>(() => Discover().Resolve(name));
        Assert.Contains("retired", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void RetiredNames_CanStillBeUsedByYourOwnTemplates()
    {
        Template(UserDir, "pipeline");
        Assert.Equal(TemplateSource.User, Discover().Resolve("pipeline").Source);
    }

    [Theory]
    [InlineData("swe", false)]
    [InlineData("my-team", false)]
    [InlineData("./swe", true)]
    [InlineData("~/templates/x", true)]
    [InlineData("team.yaml", true)]
    [InlineData(@"C:\t\x", true)]
    [InlineData("a/b", true)]
    public void LooksLikePath(string value, bool expected) =>
        Assert.Equal(expected, TemplateCatalog.LooksLikePath(value));

    [Fact]
    public void RunFromTheHomeFolder_TheSharedFolderIsReadOnce_AsTheUsers()
    {
        Template(UserDir, "mine");

        var catalog = TemplateCatalog.Discover(UserDir, UserDir + Path.DirectorySeparatorChar, Builtins);

        Assert.Empty(catalog.Shadowed);
        Assert.Empty(catalog.Problems);
        Assert.Equal(TemplateSource.User, Assert.Single(catalog.Templates, t => t.Source != TemplateSource.Builtin).Source);
    }
}
