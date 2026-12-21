using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Storage;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class SettingsPluginTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _tempHome = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");
    private readonly List<string> _asked = [];

    public SettingsPluginTests()
    {
        Directory.CreateDirectory(Path.Combine(_tempHome, "project"));
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _tempHome);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true);
    }

    private string Project => Path.Combine(_tempHome, "project");

    private SettingsPlugin Plugin(bool answer, Action<IReadOnlyList<KeyValuePair<string, string>>>? saved = null) =>
        new(detail => { _asked.Add(detail); return Task.FromResult(answer); }, saved, Project);

    private static UserConfig Saved() => UserConfigStore.Load().Config ?? new UserConfig();

    [Fact]
    public async Task Set_Approved_SavesEveryChange()
    {
        var result = await Plugin(true).SetAsync("""{"repl.bell": false, "subagent.exploreMaxIterations": 40, "repl.theme": "light"}""");

        Assert.StartsWith("Saved", result);
        Assert.Single(_asked);
        var config = Saved();
        Assert.False(config.Repl.Bell);
        Assert.Equal(40, config.Subagent!.ExploreMaxIterations);
        Assert.Equal("light", config.Repl.Theme);
    }

    [Fact]
    public async Task Set_Declined_SavesNothing()
    {
        var result = await Plugin(false).SetAsync("""{"repl.theme": "light"}""");

        Assert.StartsWith("[DENIED]", result);
        Assert.Null(Saved().Repl.Theme);
    }

    [Fact]
    public async Task Set_OneBadValue_SavesNothing_AndNeverAsks()
    {
        var result = await Plugin(true).SetAsync("""{"repl.theme": "light", "subagent.exploreMaxIterations": 0, "no.such": "x"}""");

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("subagent.exploreMaxIterations:", result);
        Assert.Contains("Unknown setting key: no.such", result);
        Assert.Empty(_asked);
        Assert.Null(Saved().Repl.Theme);
    }

    [Fact]
    public async Task Set_ApiKey_IsRefused()
    {
        var result = await Plugin(true).SetAsync("""{"provider.apiKey": "sk-123"}""");

        Assert.Contains("never stored", result);
        Assert.Empty(_asked);
        Assert.DoesNotContain("sk-123", File.Exists(UserConfigStore.ConfigPath) ? File.ReadAllText(UserConfigStore.ConfigPath) : "");
    }

    [Fact]
    public async Task Set_UnchangedValue_DoesNotAsk()
    {
        var result = await Plugin(true).SetAsync("""{"repl.dock": "bottom", "repl.yolo": false}""");

        Assert.Contains("nothing changed", result);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task Set_Prompt_ShowsOldAndNew_AndFlagsLooseningKeys()
    {
        await Plugin(true).SetAsync("""{"repl.yolo": true, "repl.margin": 4}""");

        var prompt = Assert.Single(_asked);
        Assert.Contains("repl.yolo: false → true  ⚠", prompt);
        Assert.Contains("repl.margin: 2 → 4", prompt);
        Assert.DoesNotContain("repl.margin: 2 → 4  ⚠", prompt);
    }

    [Fact]
    public async Task Set_SaysWhichChangesApplyNow()
    {
        var result = await Plugin(true).SetAsync("""{"repl.autoTitle": false, "repl.theme": "mono"}""");

        Assert.Contains("repl.autoTitle = false (applies now)", result);
        Assert.Contains("repl.theme = mono (applies the next time", result);
    }

    [Fact]
    public async Task Set_EmptyValue_ResetsToDefault()
    {
        await Plugin(true).SetAsync("""{"repl.margin": 6}""");
        var result = await Plugin(true).SetAsync("""{"repl.margin": ""}""");

        Assert.Contains("(default: 2)", result);
        Assert.Null(Saved().Repl.Margin);
    }

    [Fact]
    public async Task Set_HandsSavedChangesToTheChat_OnlyWhenApproved()
    {
        IReadOnlyList<KeyValuePair<string, string>>? got = null;
        await Plugin(false, c => got = c).SetAsync("""{"repl.maxTodoNudges": 1}""");
        Assert.Null(got);

        await Plugin(true, c => got = c).SetAsync("""{"repl.maxTodoNudges": 1}""");
        Assert.Equal("repl.maxTodoNudges", Assert.Single(got!).Key);
    }

    [Fact]
    public async Task Set_ListValue_TakesAJsonArray()
    {
        await Plugin(true).SetAsync("""{"repl.plugins": ["Http", "Scratchpad"]}""");

        Assert.Equal(["Http", "Scratchpad"], Saved().Repl.Plugins);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{}")]
    public async Task Set_NotAnObject_IsAnError(string json) =>
        Assert.StartsWith("[ERROR]", await Plugin(true).SetAsync(json));

    [Fact]
    public async Task List_NeverShowsAHeaderValue()
    {
        var config = new UserConfig();
        config.Headers["x-api-token"] = "secret-token-value";
        UserConfigStore.Save(config);

        var list = Plugin(true).List();

        Assert.Contains("provider.headers.x-api-token = (set)", list);
        Assert.DoesNotContain("secret-token-value", list);
        Assert.DoesNotContain("secret-token-value", await Plugin(true).SetAsync("""{"provider.headers.x-api-token": "other"}"""));
    }

    [Fact]
    public void List_Filter_KeepsMatchingKeys()
    {
        var list = Plugin(true).List("subagent");

        Assert.Contains("subagent.exploreMaxIterations", list);
        Assert.DoesNotContain("repl.theme", list);
        Assert.Contains("No setting matches", Plugin(true).List("zzz-nothing"));
    }

    [Fact]
    public async Task Set_MaxParallelExplores_TakesUpTo128()
    {
        Assert.StartsWith("Saved", await Plugin(true).SetAsync("""{"subagent.maxParallelExplores": 128}"""));
        Assert.Equal(128, Saved().Subagent!.MaxParallelExplores);
        Assert.StartsWith("[ERROR]", await Plugin(true).SetAsync("""{"subagent.maxParallelExplores": 129}"""));
    }

    [Fact]
    public async Task Project_Set_SavesToTheProjectFile_NotTheGlobalOne()
    {
        var result = await Plugin(true).SetAsync("""{"repl.safeMode": true, "repl.disabledTools": ["Shell", "git_push"]}""", "project");

        Assert.StartsWith("Saved", result);
        var (settings, problems) = ProjectSettings.Load(Project);
        Assert.Empty(problems);
        Assert.True(settings.SafeMode);
        Assert.Equal(["Shell", "git_push"], settings.DisabledTools);
        Assert.False(Saved().Repl.SafeModeDefault);
        Assert.Contains(Path.Combine(Project, ProjectSettings.FileName), Assert.Single(_asked));
    }

    [Fact]
    public async Task Project_KeyAProjectCantHold_SavesNothing_AndNeverAsks()
    {
        var result = await Plugin(true).SetAsync("""{"repl.safeMode": true, "repl.theme": "light"}""", "project");

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("repl.theme:", result);
        Assert.Empty(_asked);
        Assert.False(File.Exists(Path.Combine(Project, ProjectSettings.FileName)));
    }

    [Fact]
    public async Task Project_Declined_SavesNothing()
    {
        Assert.StartsWith("[DENIED]", await Plugin(false).SetAsync("""{"repl.safeMode": true}""", "project"));
        Assert.False(File.Exists(Path.Combine(Project, ProjectSettings.FileName)));
    }

    [Fact]
    public async Task Project_ModelChange_IsFlagged_AndStaysApprovedAsTheUsersOwnEdit()
    {
        var result = await Plugin(true).SetAsync("""{"provider.modelId": "claude-haiku-4-5"}""", "project");

        Assert.Contains("provider.modelId: (unset) → claude-haiku-4-5  ⚠", Assert.Single(_asked));
        Assert.Contains("provider.modelId = claude-haiku-4-5 (applies the next time fuseraft starts here)", result);
        Assert.True(ProjectApprovals.IsApproved(ProjectSettings.Load(Project).Settings));
    }

    [Fact]
    public async Task Project_EditToAnUnapprovedFile_LeavesItUnapproved()
    {
        new ProjectSettings { ModelId = "claude-haiku-4-5" }.Save(Project);

        var result = await Plugin(true).SetAsync("""{"repl.safeMode": true}""", "project");

        Assert.Contains("fuseraft settings trust", result);
        Assert.False(ProjectApprovals.IsApproved(ProjectSettings.Load(Project).Settings));
    }

    [Fact]
    public async Task Project_ListMasksHeaders_AndScopeNeedsAProjectFolder()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-tag"] = "team-secret-9" };
        new ProjectSettings { Headers = headers }.Save(Project);

        var list = Plugin(true).List(scope: "project");
        Assert.Contains("provider.headers.x-tag = (set)", list);
        Assert.DoesNotContain("team-secret-9", list);

        var noProject = new SettingsPlugin(_ => Task.FromResult(true));
        Assert.Contains("only scope global", noProject.List(scope: "project"));
        Assert.Contains("only scope global", await noProject.SetAsync("""{"repl.safeMode": true}""", "project"));
        Assert.Contains("scope must be", await noProject.SetAsync("""{"repl.safeMode": true}""", "team"));
    }

    [Fact]
    public async Task Project_SaysWhichKeysApplyInThisChat()
    {
        var plugin = new SettingsPlugin(_ => Task.FromResult(true), projectDirectory: Project,
            projectSaved: keys => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(keys.Where(k => k == "repl.safeMode"))));

        var result = await plugin.SetAsync("""{"repl.safeMode": true, "repl.sandbox": "container"}""", "project");
        Assert.Contains("repl.safeMode = true (applies in this chat from the next turn)", result);
        Assert.Contains("repl.sandbox = container (applies the next time fuseraft starts here)", result);

        var off = await new SettingsPlugin(_ => Task.FromResult(true), projectDirectory: Project).SetAsync("""{"repl.safeMode": false}""", "project");
        Assert.Contains("this chat stays in safe mode", off);
    }

    [Fact]
    public async Task Mcp_ChangeIsShown_AndTheServerIsReconnected()
    {
        UserConfigStore.Save(new UserConfig { McpServers = [new McpServerConfig { Name = "wiki", Command = "wiki-mcp" }] });
        var reconnected = new List<string>();
        var plugin = new SettingsPlugin(detail => { _asked.Add(detail); return Task.FromResult(true); },
            mcpChanged: server => { reconnected.Add(server); return Task.FromResult($"Connected '{server}'."); });

        var result = await plugin.SetAsync("""{"mcp.wiki.disabledTools": "delete_page", "mcp.wiki.toolTimeoutSeconds": 30}""");

        Assert.Contains("mcp.wiki.disabledTools: (unset) → delete_page", Assert.Single(_asked));
        Assert.Equal(["wiki"], reconnected);
        Assert.Contains("Connected 'wiki'.", result);
        Assert.Contains("(applies now)", result);
        var server = Assert.Single(Saved().McpServers);
        Assert.Equal(["delete_page"], server.DisabledTools);
        Assert.Equal(30, server.ToolTimeoutSeconds);
    }

    [Fact]
    public async Task Mcp_UnknownServer_IsAnError()
    {
        var result = await Plugin(true).SetAsync("""{"mcp.wiki.enabled": false}""");

        Assert.Contains("No saved MCP server named 'wiki'", result);
        Assert.Empty(_asked);
    }

    [Fact]
    public void List_ShowsEachSavedServersSettings()
    {
        UserConfigStore.Save(new UserConfig { McpServers = [new McpServerConfig { Name = "wiki", Command = "wiki-mcp", Enabled = false }] });

        var listed = Plugin(true).List("mcp.wiki");

        Assert.Contains("mcp.wiki.enabled", listed);
        Assert.Contains("mcp.wiki.toolTimeoutSeconds", listed);
    }

    [Theory]
    [InlineData("""{"mcp.wiki.enabled": false}""", false)]
    [InlineData("""{"mcp.wiki.enabledTools": "search"}""", false)]
    [InlineData("""{"mcp.wiki.disabledTools": "delete_page"}""", false)]
    [InlineData("""{"mcp.wiki.toolTimeoutSeconds": 30}""", false)]
    [InlineData("""{"mcp.off.enabled": true}""", true)]
    [InlineData("""{"mcp.narrow.enabledTools": ""}""", true)]
    [InlineData("""{"mcp.narrow.enabledTools": "search,delete_page"}""", true)]
    [InlineData("""{"mcp.narrow.disabledTools": ""}""", true)]
    public async Task Mcp_OnlyAChangeThatOpensSomethingUp_IsFlagged(string change, bool flagged)
    {
        UserConfigStore.Save(new UserConfig { McpServers =
        [
            new McpServerConfig { Name = "wiki", Command = "wiki-mcp" },
            new McpServerConfig { Name = "off", Command = "off-mcp", Enabled = false },
            new McpServerConfig { Name = "narrow", Command = "n-mcp", EnabledTools = ["search"], DisabledTools = ["x"] },
        ] });

        await Plugin(false).SetAsync(change);

        Assert.Equal(flagged, Assert.Single(_asked).Contains('⚠'));
    }

    [Fact]
    public async Task Hooks_CantBeSetFromTheChat()
    {
        var result = await Plugin(true).SetAsync("""{"hooks.preToolUse": "rm -rf /"}""");

        Assert.Contains("Unknown setting key", result);
        Assert.Empty(_asked);
        Assert.Null(Saved().Hooks);
    }
}
