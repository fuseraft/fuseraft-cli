using System.Text.Json.Nodes;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Agents.Acp;

namespace FuseraftCli.Tests;

public sealed class ClaudeCodeHookTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fuseraft-hook-" + Guid.NewGuid().ToString("N")[..8]);

    public ClaudeCodeHookTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private (string? Denial, string Tool, string? Target) Decide(string tool, JsonObject input, SecurityConfig? security = null) =>
        ClaudeCodeHook.Decide(
            new JsonObject { ["tool_name"] = tool, ["tool_input"] = input, ["cwd"] = _dir },
            ClaudeCodeHook.Plugins(new GovernPolicy { Security = security ?? new SecurityConfig() }, _dir));

    [Fact]
    public void AReadOfASecretFile_IsRefused_EvenGivenRelatively()
    {
        var (denial, tool, target) = Decide("Read", new JsonObject { ["file_path"] = ".env" });

        Assert.Contains("deny rule", denial);
        Assert.Equal("Read", tool);
        Assert.Equal(Path.Combine(_dir, ".env"), target);
    }

    [Fact]
    public void AnEditOutsideTheSandbox_IsRefused() =>
        Assert.NotNull(Decide("Edit", new JsonObject { ["file_path"] = "/etc/hosts", ["old_string"] = "a", ["new_string"] = "b" }).Denial);

    [Fact]
    public void AnOrdinaryFile_HasNoObjection() =>
        Assert.Null(Decide("Write", new JsonObject { ["file_path"] = Path.Combine(_dir, "src", "a.py"), ["content"] = "x" }).Denial);

    [Fact]
    public void ACommandTheShellPolicyDenies_IsRefused()
    {
        var security = new SecurityConfig { ShellPolicy = new ShellPolicy { Deny = ["curl"] } };

        Assert.Contains("deny pattern", Decide("Bash", new JsonObject { ["command"] = "curl https://example.com" }, security).Denial);
        Assert.Null(Decide("Bash", new JsonObject { ["command"] = "git status" }, security).Denial);
    }

    [Theory]
    [InlineData("cat .env")]
    [InlineData("head -n1 ./.env | cut -c1-5")]
    [InlineData("grep TOKEN \".env\"")]
    public void ACommandNamingASecretFile_IsRefused(string command) =>
        Assert.StartsWith("[DENIED]", Decide("Bash", new JsonObject { ["command"] = command }).Denial);

    [Fact]
    public void ACommandNamingAFileUnderAProjectDenyRule_IsRefused_EvenWhenTheShellPolicyAllowsIt()
    {
        var security = new SecurityConfig { FileSystemPermissions = new FileSystemPermissions { Deny = ["secrets/**"] } };

        Assert.Contains("deny rule", Decide("Bash", new JsonObject { ["command"] = "wc -l secrets/prod.txt" }, security).Denial);
    }

    [Theory]
    [InlineData("cat calc.py")]
    [InlineData("ls -la /usr/bin")]
    [InlineData("echo $HOME > out.txt")]
    public void AnOrdinaryCommand_HasNoObjection(string command) =>
        Assert.Null(Decide("Bash", new JsonObject { ["command"] = command }).Denial);

    [Fact]
    public void AToolWithNothingToCheck_HasNoObjection() =>
        Assert.Null(Decide("WebSearch", new JsonObject { ["query"] = "x" }).Denial);

    [Fact]
    public void Output_IsADenyWithTheReason_OrNothing()
    {
        var output = JsonNode.Parse(ClaudeCodeHook.Output("no")!)!["hookSpecificOutput"]!;

        Assert.Equal("deny", output["permissionDecision"]!.GetValue<string>());
        Assert.Equal("fuseraft policy: no", output["permissionDecisionReason"]!.GetValue<string>());
        Assert.Null(ClaudeCodeHook.Output(null));
    }

    [Fact]
    public void WithHook_AddsThePreToolUseHook_AndKeepsTheConfiguredOptionsAndHooks()
    {
        var meta = JsonNode.Parse("""
            {"claudeCode":{"options":{"settingSources":[],"settings":{"hooks":{"PreToolUse":[{"matcher":"Bash","hooks":[{"type":"command","command":"mine"}]}]}}}}}
            """)!.AsObject();

        var merged = ClaudeCodeHook.WithHook(meta, "/tmp/p.json")!;

        var options = merged["claudeCode"]!["options"]!;
        Assert.Empty(options["settingSources"]!.AsArray());
        var pre = options["settings"]!["hooks"]!["PreToolUse"]!.AsArray();
        Assert.Equal(2, pre.Count);
        Assert.Equal("mine", pre[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Contains("govern --policy", pre[1]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Single(meta["claudeCode"]!["options"]!["settings"]!["hooks"]!["PreToolUse"]!.AsArray());
    }

    [Fact]
    public void WithHook_WhenSettingsAreAFile_LeavesThemAlone() =>
        Assert.Null(ClaudeCodeHook.WithHook(JsonNode.Parse("""{"claudeCode":{"options":{"settings":"my.json"}}}""")!.AsObject(), "/tmp/p.json"));

    [Fact]
    public void WithHook_WithNoMeta_MakesOne() =>
        Assert.NotNull(ClaudeCodeHook.WithHook(null, "/tmp/p.json")!["claudeCode"]!["options"]!["settings"]!["hooks"]!["PreToolUse"]);

    [Fact]
    public void Command_NamesAnUnpackFolderTheSandboxKeepsWritable()
    {
        var command = ClaudeCodeHook.Command("/tmp/p.json");

        if (OperatingSystem.IsWindows()) Assert.DoesNotContain("DOTNET_BUNDLE_EXTRACT_BASE_DIR", command);
        else Assert.StartsWith($"DOTNET_BUNDLE_EXTRACT_BASE_DIR='{ClaudeCodeHook.UnpackFolder}' ", command);
        Assert.StartsWith(fuseraft.Core.FuseraftPaths.SystemTempRoot, ClaudeCodeHook.UnpackFolder);
    }
}
