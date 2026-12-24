using fuseraft.Cli.Commands;
using fuseraft.Core.Models.Config;
using static fuseraft.Cli.Commands.DoctorCommand;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class DoctorCommandTests
{
    [Fact]
    public void Key_FromKeychainEnvOrLocal_IsOk_OtherwiseFails()
    {
        Assert.Equal(Level.Ok, KeyCheck(new UserConfig { ModelId = "m", ApiKey = "k" }, null).Check.Level);
        Assert.Equal(Level.Ok, KeyCheck(new UserConfig { ModelId = "m", Provider = "ollama" }, null).Check.Level);
        Assert.Equal(Level.Ok, KeyCheck(new UserConfig { ModelId = "m", Endpoint = "http://localhost:1234/v1" }, null).Check.Level);

        var missing = KeyCheck(new UserConfig { ModelId = "m", ApiKeyEnvVar = "FUSERAFT_DOCTOR_TEST_UNSET" }, null).Check;
        Assert.Equal(Level.Fail, missing.Level);
        Assert.Contains("FUSERAFT_DOCTOR_TEST_UNSET isn't set", missing.Detail);

        Assert.Contains("didn't answer", KeyCheck(new UserConfig { ModelId = "m", ApiKey = "k" }, "timed out").Check.Detail);
    }

    [Fact]
    public void Key_ValueIsNeverInTheDetail()
    {
        var check = KeyCheck(new UserConfig { ModelId = "m", ApiKey = "sk-secret-value" }, null);
        Assert.Equal("sk-secret-value", check.Key);
        Assert.DoesNotContain("sk-secret", check.Check.Detail);
    }

    [Fact]
    public void Hooks_WithAMissingProgram_Fail()
    {
        var hooks = new HooksConfig
        {
            TurnEnd = [new HookCommand { Command = ["sh", "-c", "true"] }],
            SessionStart = [new HookCommand { Command = ["definitely-not-a-real-program-xyz"] }],
            PreCompact = [new HookCommand { Command = [] }],
        };
        var checks = HookChecks(hooks).ToList();
        Assert.Equal(Level.Ok, checks.Single(c => c.Name == "Hook turnEnd").Level);
        Assert.Contains("isn't on PATH", checks.Single(c => c.Name == "Hook sessionStart").Detail);
        Assert.Equal(Level.Fail, checks.Single(c => c.Name == "Hook preCompact").Level);
    }

    [Fact]
    public void McpServers_AreCheckedByCommandOrUrl()
    {
        var checks = McpChecks([
            new McpServerConfig { Name = "web", Transport = "http", Url = "https://example.com/mcp" },
            new McpServerConfig { Name = "local", Command = "sh" },
            new McpServerConfig { Name = "gone", Command = "definitely-not-a-real-program-xyz" },
            new McpServerConfig { Name = "off", Command = "definitely-not-a-real-program-xyz", Enabled = false },
        ]).ToList();
        Assert.Equal([Level.Ok, Level.Ok, Level.Fail, Level.Info], checks.Select(c => c.Level));
    }

    [Fact]
    public async Task UnreachableEndpoint_IsAFailureWithAFix()
    {
        var home = Directory.CreateTempSubdirectory("fuseraft-doctor-").FullName;
        var previous = Environment.GetEnvironmentVariable("FUSERAFT_HOME");
        try
        {
            File.WriteAllText(Path.Combine(home, "settings.json"),
                """{ "provider": { "modelId": "local-model", "endpoint": "http://127.0.0.1:9/v1" } }""");
            Environment.SetEnvironmentVariable("FUSERAFT_HOME", home);
            var checks = await RunChecksAsync(home, offline: false, CancellationToken.None);
            var endpoint = checks.Single(c => c.Name == "Endpoint");
            Assert.Equal(Level.Fail, endpoint.Level);
            Assert.Contains("Couldn't reach", endpoint.Detail);

            var offline = await RunChecksAsync(home, offline: true, CancellationToken.None);
            Assert.DoesNotContain(offline, c => c.Name == "Endpoint");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FUSERAFT_HOME", previous);
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public void LspChecks_FindEachServersProgram()
    {
        var checks = DoctorCommand.LspChecks(new fuseraft.Core.Models.Config.LspConfig
        {
            Servers = new() { ["python"] = ["fuseraft-no-such-lsp", "--stdio"], ["go"] = [], ["c"] = ["/bin/sh"] },
        }).ToList();
        Assert.Contains("isn't on PATH", checks.Single(c => c.Name == "LSP python").Detail);
        Assert.Contains("No command", checks.Single(c => c.Name == "LSP go").Detail);
        if (!OperatingSystem.IsWindows())
            Assert.Equal("/bin/sh", checks.Single(c => c.Name == "LSP c").Detail);
    }
}
