using Microsoft.Extensions.AI;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Mcp;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>A server's tool lists, tool timeout and enabled flag, as the manager applies them.</summary>
public sealed class McpSessionManagerToolListTests
{
    private static AIFunction Tool(string name) => AIFunctionFactory.Create(() => "ok", name);

    private static AIFunction Slow(string name) => AIFunctionFactory.Create(async (CancellationToken ct) =>
    {
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        return "late";
    }, name);

    [Fact]
    public void Offered_KeepsOnlyWhatTheListsAllow()
    {
        var server = new McpServerConfig { Name = "wiki", EnabledTools = ["search", "read_page"], DisabledTools = ["read_page"] };

        var offered = McpSessionManager.Offered(server, [Tool("search"), Tool("read_page"), Tool("delete_page")]);

        Assert.Equal(["search"], offered.Select(t => t.Name));
    }

    [Fact]
    public void UnknownToolNames_PointsOutTypos()
    {
        var server = new McpServerConfig { Name = "wiki", EnabledTools = ["search", "serach"], DisabledTools = ["Search"] };

        Assert.Equal(["serach"], McpSessionManager.UnknownToolNames(server, [Tool("search")]));
    }

    [Fact]
    public async Task ToolTimeout_AbandonsASlowCall_WithAnError()
    {
        var server = new McpServerConfig { Name = "wiki", ToolTimeoutSeconds = 1 };
        var tool = Assert.Single(McpSessionManager.Offered(server, [Slow("search")]));

        var started = DateTime.UtcNow;
        var result = await tool.InvokeAsync(new AIFunctionArguments());

        Assert.Contains("didn't answer within 1 s", result?.ToString());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ToolTimeout_LeavesTheUsersCancelAlone()
    {
        var tool = Assert.Single(McpSessionManager.Offered(new McpServerConfig { Name = "wiki", ToolTimeoutSeconds = 30 }, [Slow("search")]));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await tool.InvokeAsync(new AIFunctionArguments(), cancel.Token));
    }

    [Fact]
    public async Task Initialize_TurnedOffServer_IsRegisteredEmpty_WithoutStarting()
    {
        var registry = new PluginRegistry();
        await using var manager = new McpSessionManager();

        await manager.InitializeAsync([new McpServerConfig { Name = "wiki", Command = "no-such-mcp-server", Enabled = false }], registry);

        Assert.True(registry.TryGetAIFunctions("wiki", out var tools));
        Assert.Empty(tools);
        Assert.False(manager.IsRunning("wiki"));
    }

    [Fact]
    public async Task Connect_BadLimit_IsRefusedBeforeStarting()
    {
        await using var manager = new McpSessionManager();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.ConnectSingleAsync(new McpServerConfig { Name = "wiki", Command = "no-such-mcp-server", ToolTimeoutSeconds = 0 }));

        Assert.Contains("toolTimeoutSeconds", error.Message);
        Assert.Null(manager.StderrLines("wiki"));
    }
}
