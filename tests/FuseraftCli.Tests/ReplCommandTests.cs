using System.Text.Json;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

// ResumeFailed's tests swap ReplJsonBridge.Writer, which the bridge tests in this collection share.
[Collection("FuseraftHomeEnv")]
public sealed class ReplCommandTests
{
    [Fact]
    public void ResumeFailed_InTheBridge_IsAnErrorEventThePanelShows()
    {
        var original = ReplJsonBridge.Writer;
        var writer = new StringWriter();
        ReplJsonBridge.Writer = writer;
        int code;
        try { code = ReplCommand.ResumeFailed("No saved session found with ID 'gone'.", jsonMode: true); }
        finally { ReplJsonBridge.Writer = original; }

        Assert.Equal(1, code);
        using var doc = JsonDocument.Parse(writer.ToString().Trim());
        Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
        Assert.Contains("'gone'", doc.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public void ReadyEvent_KeepsEveryFieldVsCodeReads_AndAddsProtocolVersion()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(
            ReplCommand.ReadyEvent("abc123", "model-x", "My chat", null), WireProtocol.JsonOpts));
        var root = doc.RootElement;

        // replPanelProvider.ts and media/repl.js read type, sessionId, model, title, autoTitle, midTurnCommands.
        Assert.Equal("ready", root.GetProperty("type").GetString());
        Assert.Equal("abc123", root.GetProperty("sessionId").GetString());
        Assert.Equal("model-x", root.GetProperty("model").GetString());
        Assert.Equal("My chat", root.GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("autoTitle").ValueKind);
        Assert.Contains("/title", root.GetProperty("midTurnCommands").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(WireProtocol.Version, root.GetProperty("protocolVersion").GetInt32());
    }

    [Fact]
    public void ReadyEvent_NamesTheBot_OrNull()
    {
        using var bot = JsonDocument.Parse(JsonSerializer.Serialize(
            ReplCommand.ReadyEvent("abc123", "model-x", null, null, "ci-medic"), WireProtocol.JsonOpts));
        Assert.Equal("ci-medic", bot.RootElement.GetProperty("bot").GetString());

        using var plain = JsonDocument.Parse(JsonSerializer.Serialize(
            ReplCommand.ReadyEvent("abc123", "model-x", null, null), WireProtocol.JsonOpts));
        Assert.Equal(JsonValueKind.Null, plain.RootElement.GetProperty("bot").ValueKind);
    }

    [Fact]
    public void ReadyEvent_NamesTheProfile_CodingByDefault()
    {
        using var work = JsonDocument.Parse(JsonSerializer.Serialize(
            ReplCommand.ReadyEvent("abc123", "model-x", null, null, profile: "work"), WireProtocol.JsonOpts));
        Assert.Equal("work", work.RootElement.GetProperty("profile").GetString());

        using var plain = JsonDocument.Parse(JsonSerializer.Serialize(
            ReplCommand.ReadyEvent("abc123", "model-x", null, null), WireProtocol.JsonOpts));
        Assert.Equal("coding", plain.RootElement.GetProperty("profile").GetString());
    }

    [Fact]
    public void ReadyEvent_ListsHelpCommandsForAHostMenu_WithoutTerminalOnlyOnes()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(
            ReplCommand.ReadyEvent("abc123", "model-x", null, null), WireProtocol.JsonOpts));
        var commands = doc.RootElement.GetProperty("commands").EnumerateArray()
            .Select(c => (Usage: c.GetProperty("usage").GetString()!, Description: c.GetProperty("description").GetString()!))
            .ToList();

        Assert.Contains(commands, c => c.Usage == "/help" && c.Description.Length > 0);
        Assert.Contains(commands, c => c.Usage == "/model <id> [effort]");
        Assert.DoesNotContain(commands, c => c.Usage.StartsWith("/theme") || c.Usage.StartsWith("/dock")
                                          || c.Usage.StartsWith("/paste") || c.Usage == "/exit");
    }

    [Fact]
    public void HostModel_CompletesAConfigThatHasSettingsButNoModel()
    {
        var saved = new UserConfig { Repl = new() { Bell = false } };

        var cfg = ReplCommand.WithHostModel(saved, " claude-x ", "anthropic");

        Assert.Same(saved, cfg);
        Assert.Equal("claude-x", cfg!.ModelId);
        Assert.Equal("anthropic", cfg.Provider);
    }

    [Fact]
    public void HostModel_LeavesAConfiguredModelAlone()
    {
        var saved = new UserConfig { ModelId = "gpt-x", Provider = "openai" };

        var cfg = ReplCommand.WithHostModel(saved, "claude-x", "anthropic");

        Assert.Equal("gpt-x", cfg!.ModelId);
        Assert.Equal("openai", cfg.Provider);
    }

    [Fact]
    public void HostModel_OnALocalEndpoint_IsSetUpWithoutAKey()
    {
        var cfg = ReplCommand.WithHostModel(null, "qwen3", null, " http://127.0.0.1:8000/v1 ");

        Assert.Equal("http://127.0.0.1:8000/v1", cfg!.Endpoint);
        Assert.True(cfg.IsConfigured);
        Assert.False(ReplCommand.WithHostModel(null, "grok-4.7", null, "https://api.x.ai/v1")!.IsConfigured);
    }

    [Fact]
    public void HostModel_KeepsTheConfiguredEndpointWithItsModel()
    {
        var saved = new UserConfig { ModelId = "gpt-x", Endpoint = "https://api.openai.com/v1" };

        Assert.Equal("https://api.openai.com/v1", ReplCommand.WithHostModel(saved, "qwen3", null, "http://127.0.0.1:8000/v1")!.Endpoint);
    }

    [Fact]
    public void HostModel_MakesAConfigWhenThereIsNone_AndNothingWithoutAModel()
    {
        Assert.Equal("claude-x", ReplCommand.WithHostModel(null, "claude-x", null)!.ModelId);
        Assert.Null(ReplCommand.WithHostModel(null, null, "anthropic"));
    }

    [Fact]
    public async Task A_keychain_that_doesnt_answer_is_reported_not_thrown()
    {
        var cfg = new UserConfig { ModelId = "claude-sonnet-4-6" };

        var error = await ReplCommand.TryLoadKeyAsync(new SilentKeyStore(), cfg);

        Assert.Contains("keyring is locked", error);
    }

    private sealed class SilentKeyStore : fuseraft.Infrastructure.KeyStore.IApiKeyStore
    {
        public string StoreName => "silent";
        public bool IsAvailable => true;
        public Task<string?> RetrieveAsync(string account = "default") =>
            throw new TimeoutException("The keychain didn't answer within 15 seconds. If your login keyring is locked, unlock it and try again.");
        public Task StoreAsync(string apiKey, string account = "default") => Task.CompletedTask;
        public Task DeleteAsync(string account = "default") => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListAccountsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
