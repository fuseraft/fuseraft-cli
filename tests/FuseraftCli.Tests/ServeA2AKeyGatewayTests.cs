using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli;
using fuseraft.Cli.Serve;
using fuseraft.Infrastructure.Http;

namespace FuseraftCli.Tests;

/// <summary>
/// <see cref="ServeA2AKeys"/>, <see cref="ServeA2AKeyGateway"/> and <see cref="KeyGatewayHandler"/>: a container's request
/// goes through the real handler and socket to the gateway, and on to a fake provider.
/// </summary>
public sealed class ServeA2AKeyGatewayTests : IAsyncLifetime
{
    private const string Url = "https://models.example/v1";

    private readonly string _dir = Directory.CreateTempSubdirectory("fuseraft-keys-").FullName;
    private readonly string _model  = $"FT_{Guid.NewGuid():N}";
    private readonly string _mcp    = $"FT_{Guid.NewGuid():N}";
    private readonly string _host   = $"FT_{Guid.NewGuid():N}";
    private readonly string _secret = $"sk-{Guid.NewGuid():N}";
    private readonly Provider _provider = new();
    private ServeA2AKeyGateway? _gateway;

    public Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable(_model, _secret);
        Environment.SetEnvironmentVariable(_mcp, "mcp-" + _secret);
        Environment.SetEnvironmentVariable(_host, "tenant.example");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_gateway is not null) await _gateway.DisposeAsync();
        foreach (var name in new[] { _model, _mcp, _host }) Environment.SetEnvironmentVariable(name, null);
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task AModelCall_ReachesTheProviderWithTheRealKey()
    {
        using var http = await ClientAsync();

        using var request = Post(Url + "/chat/completions", """{"model":"m","messages":[]}""");
        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sent = Assert.Single(_provider.Requests);
        Assert.Equal((Url + "/chat/completions", "Bearer " + _secret), (sent.Address, sent.Authorization));
        Assert.Contains("\"messages\"", sent.Body);
        Assert.DoesNotContain(KeyGatewayHandler.TargetHeader, sent.Headers);
        // The handlers around it see the request as they sent it.
        Assert.Equal(Url + "/chat/completions", request.RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("POST", "https://evil.example/v1/chat/completions", """{"model":"m"}""", "Authorization")]
    [InlineData("POST", "http://models.example/v1/chat/completions", """{"model":"m"}""", "Authorization")]
    [InlineData("POST", "https://models.example:8443/v1/chat/completions", """{"model":"m"}""", "Authorization")]
    [InlineData("POST", "https://models.example/v1/files", """{"model":"m"}""", "Authorization")]
    [InlineData("GET", "https://models.example/v1/organization/api_keys", "", "Authorization")]
    [InlineData("POST", "https://models.example/v1/keys%2f..%2fchat/completions", """{"model":"m"}""", "Authorization")]
    [InlineData("POST", "https://models.example/v1/chat/completions", """{"model":"costly"}""", "Authorization")]
    [InlineData("POST", "https://models.example/v1/chat/completions", """{"model":"costly","model":"m"}""", "Authorization")]
    [InlineData("POST", "https://models.example/v1/chat/completions", """{"model":"m","Model":"costly"}""", "Authorization")]
    [InlineData("POST", "https://models.example/v1/chat/completions", """{"model":"m","models":["costly"]}""", "Authorization")]
    [InlineData("POST", "https://models.example/v1/deployments/costly/chat/completions", """{"model":"m"}""", "Authorization")]
    [InlineData("POST", "https://models.example/v1/chat/completions", """{"messages":[]}""", "Authorization")]
    [InlineData("POST", "https://models.example/v1/chat/completions", """{"model":"m"}""", "X-Trace")]
    public async Task AKey_GoesNowhereTheTeamDoesntUseIt(string method, string url, string body, string header)
    {
        using var http = await ClientAsync();
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (body.Length > 0) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation(header, "Bearer " + _gateway!.Placeholders[_model]);

        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task AnMcpServersKey_GoesOnlyToItsAddress()
    {
        using var http = await ClientAsync($"mcpServers:\n  - name: s\n    transport: http\n    url: https://mcp.example/team/mcp\n    headers:\n      X-Api-Token: ${{{_mcp}}}\n");
        async Task<HttpStatusCode> Send(string url)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("X-Api-Token", _gateway!.Placeholders[_mcp]);
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await Send("https://mcp.example/team/mcp"));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("https://mcp.example/team/mcp-other"));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("https://mcp.example/admin"));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(Url + "/chat/completions"));
        Assert.Single(_provider.Requests);
    }

    [Fact]
    public async Task AKeyTheProviderSendsBack_IsTakenOut()
    {
        using var http = await ClientAsync();
        _provider.Reply = () => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Headers = { { "X-Echo", _secret } },
            Content = new StringContent($"bad key {_secret}!"),
        };

        using var response = await http.SendAsync(Post(Url + "/chat/completions", """{"model":"m"}"""));

        Assert.Equal($"bad key {_gateway!.Placeholders[_model]}!", await response.Content.ReadAsStringAsync());
        Assert.Equal(_gateway.Placeholders[_model], Assert.Single(response.Headers.GetValues("X-Echo")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(1000)]
    public async Task Scrubbing_FindsASecretHoweverTheReplyIsSplit_AndChangesNothingElse(int chunk)
    {
        (byte[], byte[])[] scrub = [("abcabd"u8.ToArray(), "<1>"u8.ToArray()), ("zz9"u8.ToArray(), "<2>"u8.ToArray())];
        using var to = new MemoryStream();

        await ServeA2AKeyGateway.CopyScrubbedAsync(new Chunked("abcabcabd zz zz9 ab é abcab"u8.ToArray(), chunk), to, scrub, default);

        Assert.Equal("abc<1> zz <2> ab é abcab", Encoding.UTF8.GetString(to.ToArray()));
    }

    [Fact]
    public async Task ARequestWithoutAPlaceholder_GoesOutDirectly()
    {
        var direct = new Provider();
        using var http = new HttpClient(new KeyGatewayHandler(Path.Combine(_dir, "nobody.sock"), direct));

        using var response = await http.GetAsync("https://docs.example/page");

        Assert.Equal("https://docs.example/page", Assert.Single(direct.Requests).Address);
    }

    [Fact]
    public void AVariableInAnAddress_IsPassedAsItIs_AndAPromptsIsnt()
    {
        var keys = Keys($"security:\n  httpAllowedHosts: [\"${{{_host}}}\"]\n", instructions: $"run echo ${{{_mcp}}}");

        Assert.Equal([_host], keys.Plain);
        Assert.Equal([_model], keys.Variables);
    }

    [Theory]
    [InlineData("mcpServers:\n  - name: s\n    command: srv\n    env:\n      SRV: ${KEY}\n", "runs inside each caller's container")]
    [InlineData("mcpServers:\n  - name: s\n    transport: http\n    url: https://mcp.example/${KEY}/mcp\n", "Send keys in headers")]
    [InlineData("mcpServers:\n  - name: s\n    transport: http\n    url: https://me:pw@mcp.example/mcp\n", "Send keys in headers")]
    [InlineData("mcpServers:\n  - name: s\n    transport: http\n    url: https://mcp.example/mcp\n    oauth: {}\n", "sign-in")]
    [InlineData("mcpServers:\n  - name: s\n    transport: http\n    url: https://mcp.example/mcp\n    headers:\n      Authorization: Bearer abc123\n", "written in it")]
    [InlineData("mcpServers:\n  - name: s\n    command: srv\n    env:\n      SRV_TOKEN: abc123\n", "written in it")]
    [InlineData("models:\n  x:\n    modelId: m\n    endpoint: https://models.example/v1\n    apiKey: sk-abc123\n", "written in it")]
    public void AKeyThatCantStayOut_IsRefused(string extra, string expected) =>
        Assert.Contains(expected, Assert.Throws<InvalidOperationException>(() => Keys(extra.Replace("KEY", _mcp))).Message);

    [Fact]
    public void AModelsFalloversAndHeaders_HaveRulesOfTheirOwn()
    {
        var keys = Keys($"models:\n  x:\n    modelId: a\n    endpoint: {Url}\n    apiKeyEnvVar: {_model}\n    headers:\n      X-Team: ${{{_mcp}}}\n" +
            $"    falloverModels:\n      - modelId: b\n        endpoint: https://other.example/v1\n        apiKeyEnvVar: {_mcp}\n");

        bool Allows(string variable, string header, string url, string model) =>
            keys.Rules.Any(r => r.Allows(variable, header, new Uri(url + "/chat/completions"), HttpMethod.Post, model));
        Assert.True(Allows(_mcp, "x-team", Url, "a"));
        Assert.True(Allows(_mcp, "Authorization", "https://other.example/v1", "b"));
        Assert.False(Allows(_model, "Authorization", "https://other.example/v1", "b"));
        Assert.False(Allows(_mcp, "Authorization", Url, "a"));
    }

    private ServeA2AKeys Keys(string extra = "", string instructions = "help")
    {
        var team = Path.Combine(_dir, "team.yaml");
        File.WriteAllText(team,
            $"team: t\nagents:\n  Helper:\n    instructions: \"{instructions}\"\n    model:\n      modelId: m\n      endpoint: {Url}\n      apiKeyEnvVar: {_model}\n" +
            "flow:\n  start: Helper\n  steps:\n    Helper:\n      - to: end\n" + extra);
        return ServeA2AKeys.From(OrchestratorConfigLoader.LoadConfig(team));
    }

    private async Task<HttpClient> ClientAsync(string extra = "")
    {
        var socket = Path.Combine(_dir, "k.sock");
        _gateway = await ServeA2AKeyGateway.StartAsync(socket, Keys(extra), NullLogger.Instance, _provider);
        return new HttpClient(new KeyGatewayHandler(socket, new Unreachable()));
    }

    private HttpRequestMessage Post(string url, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Authorization", "Bearer " + _gateway!.Placeholders[_model]);
        return request;
    }

    private sealed class Provider : HttpMessageHandler
    {
        public List<(string Address, string? Authorization, string Body, string Headers)> Requests { get; } = [];
        public Func<HttpResponseMessage> Reply { get; set; } = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body, request.Headers.ToString()));
            return Reply();
        }
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A request with a placeholder left the container directly.");
    }

    private sealed class Chunked(byte[] data, int size) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }
}
