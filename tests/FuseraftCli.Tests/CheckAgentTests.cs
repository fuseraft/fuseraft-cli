using System.Text.Json;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Config;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure.Agents;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration.Tracking;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class CheckAgentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fuseraft-check-" + Guid.NewGuid().ToString("N")[..8]);
    private string LogPath => Path.Combine(_dir, ".fuseraft", "changes.json");

    public CheckAgentTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private (CheckAgent Agent, ChangeTracker Tracker, List<string> Asked) Build(string command, SecurityConfig? security = null)
    {
        var asked = new List<string>();
        var registry = new PluginRegistry().RegisterDefaults().Configure(
            security ?? new SecurityConfig { FileSystemSandboxPath = _dir },
            shellCommandApprover: c => { asked.Add(c); return Task.FromResult(false); });
        Assert.True(registry.TryGet("Shell", out var shell));
        var tracker = new ChangeTracker(LogPath);
        var agent = new CheckAgent("Tests", new CheckRun(new CheckConfig { Run = command, TimeoutSeconds = 30 }, "end", "Coder"), (ShellPlugin)shell!, tracker);
        return (agent, tracker, asked);
    }

    private static string LastLine(string text) => text.TrimEnd().Split('\n')[^1];

    [Fact]
    public async Task ACommandThatExitsZero_HandsOffOnThePassedRoute_AndIsRecordedAsSucceeded()
    {
        if (OperatingSystem.IsWindows()) return;
        var (agent, tracker, _) = Build("echo all good");
        tracker.BeginTurn("Tests", 0);

        var response = await agent.RunAsync([new ChatMessage(ChatRole.User, "go")]);
        await tracker.FlushTurnAsync("Tests", 0);

        Assert.Equal("end", LastLine(response.Text));
        Assert.Contains("all good", response.Text);
        Assert.Equal("Tests", response.Messages[^1].AuthorName);
        var run = Assert.Single(Assert.Single((await ReadLog()).Entries).CommandsRun);
        Assert.True(run.Succeeded);
        Assert.Equal("echo all good", run.Command);
    }

    [Fact]
    public async Task ACommandThatFails_HandsOffOnTheFailedRoute_WithItsOutput()
    {
        if (OperatingSystem.IsWindows()) return;
        var (agent, tracker, _) = Build("echo 'test_add FAILED'; exit 2");
        tracker.BeginTurn("Tests", 0);

        var response = await agent.RunAsync([new ChatMessage(ChatRole.User, "go")]);
        await tracker.FlushTurnAsync("Tests", 0);

        Assert.Equal("Coder", LastLine(response.Text));
        Assert.Contains("failed (exit 2)", response.Text);
        Assert.Contains("test_add FAILED", response.Text);
        Assert.False(Assert.Single(Assert.Single((await ReadLog()).Entries).CommandsRun).Succeeded);
    }

    [Fact]
    public async Task TheCommand_IsntPutToThePersonForApproval_ButTheShellPolicyStillApplies()
    {
        var security = new SecurityConfig { FileSystemSandboxPath = _dir, ShellPolicy = new ShellPolicy { Deny = ["curl"] } };
        var (allowed, _, asked) = Build("echo hi", security);
        var (denied, _, _) = Build("curl https://example.com", security);

        var ok = await allowed.RunAsync([new ChatMessage(ChatRole.User, "go")]);
        var blocked = await denied.RunAsync([new ChatMessage(ChatRole.User, "go")]);

        Assert.Empty(asked);
        Assert.Equal("end", LastLine(ok.Text));
        Assert.Equal("Coder", LastLine(blocked.Text));
        Assert.Contains("deny pattern", blocked.Text);
    }

    [Fact]
    public async Task LongOutput_KeepsItsEnd()
    {
        if (OperatingSystem.IsWindows()) return;
        var (agent, _, _) = Build("seq 1 5000; echo SUMMARY-LINE");

        var response = await agent.RunAsync([new ChatMessage(ChatRole.User, "go")]);

        Assert.Contains("SUMMARY-LINE", response.Text);
        Assert.DoesNotContain("\n1\n", response.Text);
    }

    private async Task<ChangeLog> ReadLog() =>
        JsonSerializer.Deserialize<ChangeLog>(await File.ReadAllTextAsync(LogPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new ChangeLog();
}
