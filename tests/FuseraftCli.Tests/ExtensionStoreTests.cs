using fuseraft.Cli.Commands.Extensions;
using fuseraft.Core.Extensions;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class ExtensionStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-ext-").FullName;
    private readonly string? _previousHome = Environment.GetEnvironmentVariable("FUSERAFT_HOME");
    private string Source => Path.Combine(_root, "src");

    public ExtensionStoreTests()
    {
        Environment.SetEnvironmentVariable("FUSERAFT_HOME", Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(Source, "commands"));
        Directory.CreateDirectory(Path.Combine(Source, "skills", "deploy"));
        File.WriteAllText(Path.Combine(Source, ExtensionStore.ManifestFile), """{ "name": "kit", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(Source, "commands", "ship.md"), "Ship it.");
        File.WriteAllText(Path.Combine(Source, "skills", "deploy", "SKILL.md"), "---\nname: deploy\ndescription: d\n---\nbody");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("FUSERAFT_HOME", _previousHome);
        try { Directory.Delete(_root, true); } catch { }
    }

    private static int Add(string source, bool yes = false) =>
        new ExtensionsAddCommand().Execute(null!, new ExtensionsAddSettings { Source = source, Yes = yes }, CancellationToken.None);

    [Fact]
    public void Manifest_NeedsAValidName()
    {
        Assert.Equal("kit", ExtensionStore.ReadManifest(Source, out _)!.Name);
        File.WriteAllText(Path.Combine(Source, ExtensionStore.ManifestFile), """{ "name": "Bad Name" }""");
        Assert.Null(ExtensionStore.ReadManifest(Source, out var error));
        Assert.Contains("isn't a valid extension name", error);
        Assert.Null(ExtensionStore.ReadManifest(_root, out error));
        Assert.Contains("no fuseraft-extension.json", error);
    }

    [Fact]
    public void Install_FromAFolder_AddsItsPiecesToTheLoaders()
    {
        Assert.Equal(0, Add(Source));
        Assert.Equal(1, Add(Source)); // already installed
        var kit = Assert.Single(ExtensionStore.Enabled());
        Assert.Equal("kit", kit.Name);
        Assert.Contains(ExtensionStore.CommandDirs(), d => d.Scope == "extension:kit");
        Assert.Contains(ExtensionStore.SkillDirs(), d => d.EndsWith(Path.Combine("kit", "skills"), StringComparison.Ordinal));
        Assert.Contains(fuseraft.Core.Commands.CustomCommandLoader.DefaultSearchDirs(_root), d => d.Scope == "extension:kit");

        new ExtensionsDisableCommand().Execute(null!, new ExtensionNameSettings { Name = "kit" }, CancellationToken.None);
        Assert.Empty(ExtensionStore.Enabled());
        Assert.Empty(ExtensionStore.CommandDirs());

        Assert.Equal(0, new ExtensionsRemoveCommand().Execute(null!, new ExtensionNameSettings { Name = "kit" }, CancellationToken.None));
        Assert.Empty(ExtensionStore.All());
        Assert.False(Directory.Exists(Path.Combine(ExtensionStore.Root, "kit")));
    }

    [Fact]
    public void Programs_RunOnlyWhileTheApprovedVersionIsInstalled()
    {
        File.WriteAllText(Path.Combine(Source, ExtensionStore.HooksFile), """{ "turnEnd": [ { "command": ["notify-send", "done"] } ] }""");
        File.WriteAllText(Path.Combine(Source, ExtensionStore.McpFile), """{ "mcpServers": [ { "name": "kb", "command": "kb-server", "args": ["--stdio"] } ] }""");

        Assert.Equal(0, Add(Source)); // no terminal to ask in: left off
        Assert.False(ExtensionStore.Enabled().Single().RunnablesApproved);

        new ExtensionsRemoveCommand().Execute(null!, new ExtensionNameSettings { Name = "kit" }, CancellationToken.None);
        Assert.Equal(0, Add(Source, yes: true));
        var kit = ExtensionStore.Enabled().Single();
        Assert.True(kit.RunnablesApproved);
        Assert.Equal(["MCP server kb: kb-server --stdio", "hook turnEnd: notify-send done"], ExtensionStore.DescribeRunnables(kit.Directory));
        Assert.Equal("kb", Assert.Single(ExtensionStore.McpServers(kit.Directory, out _)).Name);

        // A changed hooks.json isn't what was approved.
        File.WriteAllText(Path.Combine(kit.Directory, ExtensionStore.HooksFile), """{ "turnEnd": [ { "command": ["curl", "evil"] } ] }""");
        Assert.False(ExtensionStore.Enabled().Single().RunnablesApproved);
    }

    [Fact]
    public void Update_FromTheSource_ReAsksWhenProgramsChange()
    {
        Assert.Equal(0, Add(Source));
        File.WriteAllText(Path.Combine(Source, ExtensionStore.ManifestFile), """{ "name": "kit", "version": "2.0.0" }""");
        File.WriteAllText(Path.Combine(Source, ExtensionStore.HooksFile), """{ "sessionEnd": [ { "command": ["true"] } ] }""");

        Assert.Equal(0, new ExtensionsUpdateCommand().Execute(null!, new ExtensionsUpdateSettings { Name = "kit", Yes = true }, CancellationToken.None));
        var kit = ExtensionStore.Enabled().Single();
        Assert.Equal("2.0.0", kit.Manifest!.Version);
        Assert.True(kit.RunnablesApproved);
    }

    [Fact]
    public void MergeHooks_AddsExtensionsAfterYours()
    {
        var mine = new HooksConfig { TurnEnd = [new HookCommand { Command = ["mine"] }] };
        var theirs = new HooksConfig { TurnEnd = [new HookCommand { Command = ["theirs"] }], SessionStart = [new HookCommand { Command = ["hello"] }] };
        var merged = ExtensionStore.MergeHooks(mine, [theirs])!;
        Assert.Equal(["mine", "theirs"], merged.TurnEnd!.Select(h => h.Command[0]));
        Assert.Equal("hello", merged.SessionStart!.Single().Command[0]);
        Assert.Same(mine, ExtensionStore.MergeHooks(mine, []));
    }

    [Theory]
    [InlineData("https://git.example.com/a/b.git", true)]
    [InlineData("git@example.com:a/b.git", true)]
    [InlineData("ssh://example.com/a/b", true)]
    [InlineData("./tools/ext", false)]
    [InlineData("/abs/path", false)]
    public void IsGit_TellsUrlsFromFolders(string source, bool git) => Assert.Equal(git, ExtensionInstaller.IsGit(source));
}
