using System.Text.Json;
using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

/// <summary>Hooks run as real programs; Unix only, since they're shell scripts.</summary>
public sealed class ReplHooksTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");
    private readonly List<string> _warnings = [];
    private int _calls;

    public ReplHooksTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private HookCommand Script(string name, string body, string? match = null, int? timeout = null) =>
        new() { Match = match, Command = [ExecutableScript.Write(Path.Combine(_dir, name), body)], TimeoutSeconds = timeout };

    private ReplHooks Hooks(HooksConfig config) => new(config, _dir, "session-1", w => { lock (_warnings) _warnings.Add(w); });

    private AIFunction Tool(string name = "shell_run") => AIFunctionFactory.Create((string command) => { _calls++; return $"ran {command}"; }, name);

    private static AIFunctionArguments Args(string command) => new() { ["command"] = command };

    [Fact]
    public async Task PreToolUse_ExitTwo_BlocksTheCall_WithItsReason()
    {
        if (OperatingSystem.IsWindows()) return;
        var tool = Hooks(new() { PreToolUse = [Script("deny.sh", "grep -q 'rm -rf' && { echo 'no recursive deletes' >&2; exit 2; }\nexit 0\n")] }).Wrap(Tool());

        var blocked = await tool.InvokeAsync(Args("rm -rf build"));
        var allowed = await tool.InvokeAsync(Args("ls"));

        Assert.StartsWith("[DENIED]", blocked?.ToString());
        Assert.Contains("no recursive deletes", blocked?.ToString());
        Assert.Equal("ran ls", allowed?.ToString());
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task PreToolUse_GetsTheToolAndArgumentsOnStdin()
    {
        if (OperatingSystem.IsWindows()) return;
        var seen = Path.Combine(_dir, "seen.json");
        var tool = Hooks(new() { PreToolUse = [Script("log.sh", $"cat > '{seen}'\n")] }).Wrap(Tool());

        await tool.InvokeAsync(Args("ls"));

        using var payload = JsonDocument.Parse(File.ReadAllText(seen));
        Assert.Equal("pre-tool-use", payload.RootElement.GetProperty("type").GetString());
        Assert.Equal("shell_run", payload.RootElement.GetProperty("tool").GetString());
        Assert.Equal("ls", payload.RootElement.GetProperty("arguments").GetProperty("command").GetString());
    }

    [Fact]
    public async Task ABrokenHook_WarnsAndLetsTheCallRun()
    {
        if (OperatingSystem.IsWindows()) return;
        var tool = Hooks(new()
        {
            PreToolUse = [Script("crash.sh", "echo boom >&2; exit 1\n"), new HookCommand { Command = [Path.Combine(_dir, "missing")] }],
        }).Wrap(Tool());

        Assert.Equal("ran ls", (await tool.InvokeAsync(Args("ls")))?.ToString());
        Assert.Contains(_warnings, w => w.Contains("exited with 1: boom"));
        Assert.Contains(_warnings, w => w.Contains("couldn't start"));
    }

    [Fact]
    public async Task ASlowHook_IsStopped_AndTheCallRuns()
    {
        if (OperatingSystem.IsWindows()) return;
        var tool = Hooks(new() { PreToolUse = [Script("slow.sh", "sleep 30\n", timeout: 1)] }).Wrap(Tool());

        var started = DateTime.UtcNow;
        Assert.Equal("ran ls", (await tool.InvokeAsync(Args("ls")))?.ToString());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
        Assert.Contains(_warnings, w => w.Contains("stopped after 1 s"));
    }

    [Fact]
    public async Task PostToolUse_ExitTwo_AddsItsNoteToTheResult()
    {
        if (OperatingSystem.IsWindows()) return;
        var tool = Hooks(new() { PostToolUse = [Script("fmt.sh", "grep -q 'ran ls' && { echo 'formatted 2 files' >&2; exit 2; }\n")] }).Wrap(Tool());

        var result = (await tool.InvokeAsync(Args("ls")))?.ToString();

        Assert.StartsWith("ran ls", result);
        Assert.Contains("says: formatted 2 files", result);
    }

    [Fact]
    public void OnlyMatchingTools_AreWrapped()
    {
        var hooks = Hooks(new() { PreToolUse = [new HookCommand { Match = "write_file|patch_*", Command = ["true"] }] });
        var read = Tool("read_file");

        Assert.Same(read, hooks.Wrap(read));
        Assert.NotSame(Tool("patch_file"), hooks.Wrap(Tool("patch_file")));
        Assert.True(ReplHooks.Matches("SHELL_*", "shell_run"));
        Assert.True(ReplHooks.Matches(null, "anything"));
        Assert.False(ReplHooks.Matches("shell", "shell_run"));
    }

    [Fact]
    public async Task TurnEnd_GetsCodexsNotifyPayload_AsItsLastArgument()
    {
        if (OperatingSystem.IsWindows()) return;
        var seen = Path.Combine(_dir, "notify.json");
        var hooks = Hooks(new() { TurnEnd = [Script("notify.sh", $"printf '%s' \"$1\" > '{seen}.tmp' && mv '{seen}.tmp' '{seen}'\n")] });

        hooks.TurnEnded(3, "fix the build", "Fixed it.");

        for (var i = 0; i < 100 && !File.Exists(seen); i++) await Task.Delay(50);
        using var payload = JsonDocument.Parse(File.ReadAllText(seen));
        Assert.Equal("agent-turn-complete", payload.RootElement.GetProperty("type").GetString());
        Assert.Equal("session-1", payload.RootElement.GetProperty("thread-id").GetString());
        Assert.Equal("Fixed it.", payload.RootElement.GetProperty("last-assistant-message").GetString());
        Assert.Equal("fix the build", payload.RootElement.GetProperty("input-messages")[0].GetString());
    }
}
