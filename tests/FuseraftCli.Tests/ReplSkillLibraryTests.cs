using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplSkillLibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fuseraft_skill_library_" + Guid.NewGuid().ToString("N")[..8]);

    public ReplSkillLibraryTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string WriteSkill(string name, string description = "Does a thing.", string body = "## Steps\n1. Do it.")
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\nname: {name}\ndescription: \"{description}\"\n---\n\n{body}");
        return dir;
    }

    private Task<ReplSkillLibrary> Create() =>
        ReplSkillLibrary.CreateAsync(new StubClient(), NullLoggerFactory.Instance, [_root], config: null, CancellationToken.None);

    private static async Task<string?> Load(ReplSkillLibrary library, string name) =>
        (await library.Tools.Single(t => t.Name == "load_skill").InvokeAsync(new AIFunctionArguments { ["skillName"] = name }))?.ToString();

    [Fact]
    public async Task NothingChanged_NoScan_NoNotice()
    {
        WriteSkill("alpha");
        var library = await Create();

        Assert.False(await library.RefreshAsync(CancellationToken.None));
        Assert.Null(library.TakeModelNotice());
        Assert.False(library.TakeUserChanges().Any);
    }

    [Fact]
    public async Task ASkillInstalledMidChat_IsFound_AndTheModelIsToldOnce()
    {
        WriteSkill("alpha");
        var library = await Create();

        WriteSkill("beta", "Use when checking beta.");

        Assert.True(await library.RefreshAsync(CancellationToken.None));
        Assert.Equal(["alpha", "beta"], library.Skills.Select(s => s.Frontmatter.Name).Order());
        var notice = library.TakeModelNotice();
        Assert.Contains("New:", notice);
        Assert.Contains("`beta`: Use when checking beta.", notice);
        Assert.DoesNotContain("alpha", notice);
        Assert.Null(library.TakeModelNotice());
    }

    [Fact]
    public async Task AnEditedSkill_IsUpdated_AndLoadSkillReturnsTheNewBody()
    {
        WriteSkill("alpha", body: "Old steps.");
        var library = await Create();
        Assert.Contains("Old steps.", await Load(library, "alpha"));

        WriteSkill("alpha", body: "New, longer steps to follow.");
        await library.RefreshAsync(CancellationToken.None);

        Assert.Contains("Updated", library.TakeModelNotice());
        Assert.Contains("New, longer steps to follow.", await Load(library, "alpha"));
    }

    [Fact]
    public async Task ARemovedSkill_IsReportedRemoved()
    {
        WriteSkill("alpha");
        var gone = WriteSkill("beta");
        var library = await Create();

        Directory.Delete(gone, recursive: true);
        await library.RefreshAsync(CancellationToken.None);

        Assert.Equal(["alpha"], library.Skills.Select(s => s.Frontmatter.Name));
        Assert.Contains("Removed:\n- `beta`", library.TakeModelNotice());
    }

    [Fact]
    public async Task TheToolsStayTheSameObjects_SoTheRequestPrefixStaysCached()
    {
        WriteSkill("alpha");
        var library = await Create();
        var before = library.Tools.ToList();

        WriteSkill("beta");
        await library.RefreshAsync(CancellationToken.None);

        Assert.Equal(before, library.Tools);
        Assert.Equal(["load_skill", "read_skill_resource", "run_skill_script"], library.Tools.Select(t => t.Name).Order());
    }

    [Fact]
    public async Task LoadSkill_FindsASkillInstalledThisTurn_AndSaysWhatChanged()
    {
        WriteSkill("alpha");
        var library = await Create();

        WriteSkill("beta", body: "Beta steps.");
        var result = await Load(library, "beta");

        Assert.Contains("Beta steps.", result);
        Assert.Contains("[fuseraft: your skills changed]", result);
        Assert.Null(library.TakeModelNotice());
    }

    [Fact]
    public async Task AChatStartedWithNoSkills_GetsToolsOnceOneAppears()
    {
        var library = await Create();
        Assert.Empty(library.Tools);
        Assert.Null(library.Catalog);

        WriteSkill("alpha", body: "Alpha steps.");
        await library.RefreshAsync(CancellationToken.None);

        Assert.Equal(3, library.Tools.Count);
        Assert.Contains("alpha", library.Catalog);
        Assert.Contains("Alpha steps.", await Load(library, "alpha"));
    }

    [Fact]
    public async Task TheUserAndTheModelAreToldSeparately()
    {
        var library = await Create();
        WriteSkill("alpha");
        await library.RefreshAsync(CancellationToken.None);

        Assert.NotNull(library.TakeModelNotice());
        var changes = library.TakeUserChanges();
        Assert.Equal("Skills: new alpha", ReplSkillLibrary.UserLine(changes));
        Assert.False(library.TakeUserChanges().Any);
    }

    [Fact]
    public async Task MarkModelTold_MeansNoNotice()
    {
        var library = await Create();
        WriteSkill("alpha");
        await library.RefreshAsync(CancellationToken.None);

        library.MarkModelTold();

        Assert.Null(library.TakeModelNotice());
    }

    [Fact]
    public async Task Force_ScansWithNoChange()
    {
        WriteSkill("alpha");
        var library = await Create();

        Assert.True(await library.RefreshAsync(CancellationToken.None, force: true));
        Assert.Null(library.TakeModelNotice());
    }

    [Fact]
    public void Fingerprint_SeesANewResourceFile_AndAMissingRootAppearing()
    {
        var dir = WriteSkill("alpha");
        var missing = Path.Combine(_root, "later");
        var before = ReplSkillLibrary.Fingerprint([_root, missing]);

        Directory.CreateDirectory(Path.Combine(dir, "scripts"));
        File.WriteAllText(Path.Combine(dir, "scripts", "run.sh"), "echo hi");
        var afterScript = ReplSkillLibrary.Fingerprint([_root, missing]);
        Directory.CreateDirectory(missing);

        Assert.NotEqual(before, afterScript);
        Assert.NotEqual(afterScript, ReplSkillLibrary.Fingerprint([_root, missing]));
    }

    [Fact]
    public void ModelNotice_CapsALongList()
    {
        var names = Enumerable.Range(1, 25).Select(i => $"gone-{i:00}").ToList();

        var notice = ReplSkillLibrary.ModelNotice(new SkillChanges([], [], names));

        Assert.Contains("…and 5 more", notice);
        Assert.DoesNotContain("load_skill", notice);
    }

    private sealed class StubClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
