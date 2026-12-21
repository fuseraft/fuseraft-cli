using fuseraft.Cli.Commands;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

/// <summary>The mcp.&lt;server&gt;.&lt;field&gt; keys of a saved MCP server.</summary>
public sealed class SettingsSetMcpTests
{
    private static UserConfig Config() => new()
    {
        McpServers = [new McpServerConfig { Name = "wiki", Command = "wiki-mcp" }, new McpServerConfig { Name = "jira", Command = "jira-mcp" }],
    };

    [Fact]
    public void EachField_IsSetOnThatServerOnly()
    {
        var config = Config();

        Assert.Null(SettingsSetCommand.Apply(config, "mcp.WIKI.enabled", "false"));
        Assert.Null(SettingsSetCommand.Apply(config, "mcp.wiki.enabledTools", "search, read_page"));
        Assert.Null(SettingsSetCommand.Apply(config, "mcp.wiki.disabledTools", "delete_page"));
        Assert.Null(SettingsSetCommand.Apply(config, "mcp.wiki.startupTimeoutSeconds", "120"));
        Assert.Null(SettingsSetCommand.Apply(config, "mcp.wiki.toolTimeoutSeconds", "30"));

        var wiki = config.McpServers[0];
        Assert.False(wiki.IsEnabled);
        Assert.Equal(["search", "read_page"], wiki.EnabledTools);
        Assert.Equal(["delete_page"], wiki.DisabledTools);
        Assert.Equal((120, 30), (wiki.StartupTimeoutSeconds!.Value, wiki.ToolTimeoutSeconds!.Value));
        Assert.Equal(new McpServerConfig { Name = "jira", Command = "jira-mcp" }.Command, config.McpServers[1].Command);
        Assert.True(config.McpServers[1].IsEnabled);
    }

    [Fact]
    public void BackToDefaults_LeavesNothingBehind()
    {
        var config = Config();
        SettingsSetCommand.Apply(config, "mcp.wiki.enabled", "false");
        SettingsSetCommand.Apply(config, "mcp.wiki.enabledTools", "search");

        SettingsSetCommand.Apply(config, "mcp.wiki.enabled", "true");
        SettingsSetCommand.Apply(config, "mcp.wiki.enabledTools", "");

        Assert.Null(config.McpServers[0].Enabled);
        Assert.Null(config.McpServers[0].EnabledTools);
    }

    [Theory]
    [InlineData("mcp.wiki.toolTimeoutSeconds", "0", "from 1 to 3600")]
    [InlineData("mcp.wiki.enabled", "yes", "true/false")]
    [InlineData("mcp.nope.enabled", "false", "No saved MCP server named 'nope'")]
    [InlineData("mcp.wiki.command", "rm", "Unknown setting key")]
    public void BadChanges_AreRefused(string key, string value, string problem) =>
        Assert.Contains(problem, SettingsSetCommand.Apply(Config(), key, value));

    [Fact]
    public void Catalog_ListsFiveKeysPerSavedServer()
    {
        var keys = SettingsCatalog.AllFor(Config()).Select(s => s.Key).Where(k => k.StartsWith("mcp.")).ToList();

        Assert.Equal(10, keys.Count);
        Assert.Contains("mcp.jira.disabledTools", keys);
        Assert.Equal("true", SettingsCatalog.Find("mcp.wiki.enabled")!.Default);
    }
}
