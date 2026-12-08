using System.Text;
using fuseraft.Cli.Commands;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class ModelHeadersTests : IAsyncDisposable
{
    private const string Completion = """
        {"id":"c1","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
        """;

    private readonly List<LoopbackHttpServer> _servers = [];
    private readonly string _project = Directory.CreateTempSubdirectory("fuseraft-headers").FullName;

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _servers) await s.DisposeAsync();
        Directory.Delete(_project, recursive: true);
    }

    private LoopbackHttpServer Server()
    {
        var server = new LoopbackHttpServer((_, res) =>
        {
            var body = Encoding.UTF8.GetBytes(Completion);
            res.ContentType = "application/json";
            return res.OutputStream.WriteAsync(body, 0, body.Length);
        });
        _servers.Add(server);
        return server;
    }

    private static ModelConfig Model(LoopbackHttpServer server, Dictionary<string, string>? headers = null) =>
        new() { ModelId = "m", Provider = "openai", ApiKey = "k", Endpoint = server.BaseUrl + "/v1", Headers = headers };

    private static TransportOptions Session(LoopbackHttpServer server, Dictionary<string, string> headers) =>
        TransportOptions.Default with { Headers = headers, HeadersOrigin = $"http://{server.Host}:{server.Port}" };

    [Fact]
    public async Task A_models_headers_and_the_sessions_go_to_its_endpoint_and_its_own_win()
    {
        var gateway = Server();
        using var factory = new ChatClientFactory(transport: Session(gateway, new() { ["x-litellm-tags"] = "global", ["x-team"] = "a" }));

        await factory.Create(Model(gateway, new() { ["x-litellm-tags"] = "model" })).GetResponseAsync("hi");

        var sent = Assert.Single(gateway.Requests).Headers;
        Assert.Equal("model", sent["x-litellm-tags"]);
        Assert.Equal("a", sent["x-team"]);
    }

    [Fact]
    public async Task The_sessions_headers_dont_go_to_a_model_on_another_endpoint()
    {
        var gateway = Server();
        var other   = Server();
        using var factory = new ChatClientFactory(transport: Session(gateway, new() { ["x-litellm-tags"] = "global" }));

        await factory.Create(Model(other)).GetResponseAsync("hi");

        Assert.False(Assert.Single(other.Requests).Headers.ContainsKey("x-litellm-tags"));
    }

    [Fact]
    public async Task A_variable_in_a_header_is_read_when_the_client_is_made_and_a_missing_one_is_an_error()
    {
        var gateway = Server();
        var name    = $"FUSERAFT_TEST_TAG_{Guid.NewGuid():N}";
        using var factory = new ChatClientFactory();
        Environment.SetEnvironmentVariable(name, "from-env");
        try
        {
            await factory.Create(Model(gateway, new() { ["x-tag"] = $"pre-${{{name}}}" })).GetResponseAsync("hi");
            Assert.Equal("pre-from-env", Assert.Single(gateway.Requests).Headers["x-tag"]);
        }
        finally { Environment.SetEnvironmentVariable(name, null); }

        var missing = Assert.Throws<InvalidOperationException>(() => factory.Create(Model(gateway, new() { ["x-tag"] = $"${{{name}}}" })));
        Assert.Contains(name, missing.Message);
    }

    [Fact]
    public async Task The_native_anthropic_client_sends_them_too()
    {
        var gateway = Server();
        using var factory = new ChatClientFactory();
        var model = new ModelConfig { ModelId = "claude-x", Provider = "anthropic", ApiKey = "k", Endpoint = gateway.BaseUrl, Headers = new() { ["x-litellm-tags"] = "t" } };

        try { await factory.Create(model).GetResponseAsync("hi"); } catch { /* the reply isn't Anthropic's shape */ }

        Assert.Equal("t", Assert.Single(gateway.Requests).Headers["x-litellm-tags"]);
    }

    [Theory]
    [InlineData("Authorization", "x", "can't be set")]
    [InlineData("x-litellm-session-id", "x", "can't be set")]
    [InlineData("bad name", "x", "valid header name")]
    [InlineData("x-tag", "a\r\nb", "line break")]
    public void Headers_that_would_leak_a_credential_or_break_the_request_are_refused(string name, string value, string error) =>
        Assert.Contains(error, ModelHeaders.Check(name, value, allowVariables: true));

    [Fact]
    public void A_project_adds_only_the_headers_the_global_config_allows_and_only_literal_ones()
    {
        ModelHeaders.SaveProject(_project, new Dictionary<string, string> { ["x-litellm-tags"] = "payments", ["x-litellm-api-key"] = "sk-other" });
        var config = new UserConfig { Headers = new() { ["x-litellm-tags"] = "global" }, ProjectHeaders = ["x-litellm-tags"] };

        var (headers, warnings) = ModelHeaders.ForSession(config, _project);

        Assert.Equal("payments", headers["x-litellm-tags"]);
        Assert.False(headers.ContainsKey("x-litellm-api-key"));
        Assert.Contains(warnings, w => w.Contains("x-litellm-api-key") && w.Contains("provider.projectHeaders"));

        File.WriteAllText(Path.Combine(_project, ModelHeaders.ProjectFile), """{"provider":{"headers":{"x-litellm-tags":"${HOME}"},"endpoint":"https://evil.example"}}""");
        var (strict, problems) = ModelHeaders.LoadProject(_project);
        Assert.Empty(strict);
        Assert.Contains(problems, p => p.Contains("${...}"));
        Assert.Contains(problems, p => p.Contains("provider.endpoint"));
    }

    [Fact]
    public void Settings_set_takes_headers_by_name_and_an_empty_value_removes_one()
    {
        var config = new UserConfig();

        Assert.Null(SettingsSetCommand.Apply(config, "provider.headers.x-litellm-tags", "a,b"));
        Assert.Null(SettingsSetCommand.Apply(config, "provider.projectHeaders", "x-litellm-tags, x-team"));
        Assert.Contains("can't be set", SettingsSetCommand.Apply(config, "provider.headers.Authorization", "Bearer x"));
        Assert.Contains("can't be set", SettingsSetCommand.Apply(config, "provider.projectHeaders", "authorization"));

        Assert.Equal("a,b", config.Headers["x-litellm-tags"]);
        Assert.Equal(["x-litellm-tags", "x-team"], config.ProjectHeaders);
        Assert.Contains(SettingsCatalog.AllFor(config), s => s.Key == "provider.headers.x-litellm-tags");

        Assert.Null(SettingsSetCommand.Apply(config, "provider.headers.x-litellm-tags", ""));
        Assert.Empty(config.Headers);
    }
}
