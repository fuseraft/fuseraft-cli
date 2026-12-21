using System.Text.Json;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

public sealed class McpServerConfigTests
{
    [Fact]
    public void OnlyAnExplicitFalse_TurnsItOff()
    {
        Assert.True(new McpServerConfig().IsEnabled);
        Assert.True(new McpServerConfig { Enabled = true }.IsEnabled);
        Assert.False(new McpServerConfig { Enabled = false }.IsEnabled);
    }

    [Fact]
    public void ToolLists_ChooseWhatsOffered_WithoutCase()
    {
        var server = new McpServerConfig { EnabledTools = ["search", "read_page", "delete_page"], DisabledTools = ["DELETE_PAGE"] };

        Assert.True(server.Offers("Search"));
        Assert.False(server.Offers("delete_page"));
        Assert.False(server.Offers("create_page"));
        Assert.True(new McpServerConfig { DisabledTools = ["x"] }.Offers("create_page"));
    }

    [Theory]
    [InlineData(0, null, "startupTimeoutSeconds")]
    [InlineData(null, 3601, "toolTimeoutSeconds")]
    public void LimitsOutOfRange_AreNamed(int? startup, int? tool, string problem) =>
        Assert.Contains(problem, new McpServerConfig { Name = "a", StartupTimeoutSeconds = startup, ToolTimeoutSeconds = tool }.LimitProblem());

    [Fact]
    public void UnsetFields_StayOutOfTheFile()
    {
        var json = JsonSerializer.Serialize(new McpServerConfig { Name = "a", Command = "x" });

        Assert.DoesNotContain("Enabled", json);
        Assert.DoesNotContain("Timeout", json);
        Assert.DoesNotContain("IsEnabled", json);
        Assert.Contains("\"Enabled\":false", JsonSerializer.Serialize(new McpServerConfig { Enabled = false }));
    }
}
