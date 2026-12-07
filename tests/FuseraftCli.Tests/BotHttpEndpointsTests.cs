using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using fuseraft.Cli.Commands.Bot;
using fuseraft.Cli.Serve;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

/// <summary><c>fuseraft bot serve</c>'s dashboard API, on a real port.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class BotHttpEndpointsTests : IAsyncLifetime
{
    private const string Write = "write-token-0123456789abcdef";
    private const string Read  = "read-token-0123456789abcdef0";
    private readonly BotTestHome _home = new();
    private WebApplication _app = null!;
    private readonly HttpClient _http = new();

    public async Task InitializeAsync()
    {
        var tokens = Path.Combine(Path.GetDirectoryName(_home.Project)!, "tokens.txt");
        await File.WriteAllTextAsync(tokens, $"web {Write} full\nviewer {Read} read\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokens, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _app = BotServeCommand.Build(new ServeHttpOptions("127.0.0.1", 0, null, null, tokens), new BotSandboxSettings(), _home.Project);
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _http.Dispose();
        _home.Dispose();
    }

    private string Url(string path) => _app.Urls.First().TrimEnd('/') + path;

    private void PendingApproval(string bot)
    {
        _home.Store(bot).AddToInbox(new BotInboxItem
        {
            Kind = BotInboxKinds.Approval, CreatedAt = DateTimeOffset.UtcNow,
            Request = new BotApprovalRequest("shell_command", null, null, "dotnet test"),
        });
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, string? token,
        string? json = null, string contentType = "application/json", string? origin = null)
    {
        using var request = new HttpRequestMessage(method, Url(path));
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, contentType);
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task Bots_and_their_waiting_items_are_listed_for_any_token()
    {
        _home.Bot("medic");
        PendingApproval("medic");

        var (status, body) = await SendAsync(HttpMethod.Get, "/bots", Read);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("medic", body.GetProperty("bots")[0].GetProperty("name").GetString());
        Assert.Equal("run `dotnet test`", body.GetProperty("inbox")[0].GetProperty("description").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("machine").GetString()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/bots", null)).Status);
    }

    [Fact]
    public async Task An_approval_from_the_dashboard_is_granted_once_and_says_who_gave_it()
    {
        _home.Bot("medic");
        PendingApproval("medic");
        var id = _home.Store("medic").LoadInbox()[0].Id;

        var (status, body) = await SendAsync(HttpMethod.Post, $"/bots/medic/inbox/{id}", Write, """{"action":"approve","by":"alice"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("approved", body.GetProperty("item").GetProperty("status").GetString());
        Assert.Equal("alice (token web)", body.GetProperty("item").GetProperty("resolvedBy").GetString());
        Assert.Single(_home.Store("medic").LoadState().OnceGrants);
    }

    [Theory]
    [InlineData(Read, "application/json", null, HttpStatusCode.Forbidden, "read-only")]
    [InlineData(Write, "application/json", "https://evil.example", HttpStatusCode.Forbidden, "web pages")]
    [InlineData(Write, "text/plain", null, HttpStatusCode.UnsupportedMediaType, "application/json")]
    public async Task Changes_need_a_write_token_and_a_JSON_request_from_a_program(string token, string contentType, string? origin,
        HttpStatusCode expected, string why)
    {
        _home.Bot("medic");
        PendingApproval("medic");
        var id = _home.Store("medic").LoadInbox()[0].Id;

        var (status, body) = await SendAsync(HttpMethod.Post, $"/bots/medic/inbox/{id}", token, """{"action":"approve"}""", contentType, origin);

        Assert.Equal(expected, status);
        Assert.Contains(why, body.GetProperty("error").GetString());
        Assert.Equal(BotInboxStatus.Pending, _home.Store("medic").LoadInbox()[0].Status);
    }

    [Fact]
    public async Task An_unknown_bot_or_item_is_not_found()
    {
        _home.Bot("medic");

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, "/bots/nobody/inbox/x", Write, """{"action":"deny"}""")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, "/bots/medic/inbox/x", Write, """{"action":"deny"}""")).Status);
    }

    [Fact]
    public async Task Without_a_name_the_token_is_who_answered()
    {
        _home.Bot("medic");
        PendingApproval("medic");
        var id = _home.Store("medic").LoadInbox()[0].Id;

        await SendAsync(HttpMethod.Post, $"/bots/medic/inbox/{id}", Write, """{"action":"deny","text":"not now"}""");

        Assert.Equal("token web", _home.Store("medic").LoadInbox()[0].ResolvedBy);
    }

    [Fact]
    public async Task A_busy_bot_is_not_woken()
    {
        _home.Bot("medic");
        using var held = _home.Store("medic").TryAcquireWakeLock("a chat");

        var (status, body) = await SendAsync(HttpMethod.Post, "/bots/medic/wake", Write, """{"message":"hi"}""");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("busy", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Attach_says_hello_as_a_bots_daemon_and_turns_tasks_away()
    {
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {Write}");
        await ws.ConnectAsync(new Uri(Url(ServeHttpHost.AttachPath).Replace("http://", "ws://")), CancellationToken.None);

        var hello = JsonDocument.Parse(await ReceiveAsync(ws)).RootElement;
        Assert.Equal("hello", hello.GetProperty("type").GetString());
        Assert.True(hello.GetProperty("bots").GetBoolean());

        await ws.SendAsync(Encoding.UTF8.GetBytes("fix the build\n"), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert.Contains("runs bots only", await ReceiveAsync(ws));
    }

    [Fact]
    public async Task Stopping_does_not_wait_for_an_attached_dashboard_to_leave()
    {
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {Write}");
        await ws.ConnectAsync(new Uri(Url(ServeHttpHost.AttachPath).Replace("http://", "ws://")), CancellationToken.None);
        await ReceiveAsync(ws);

        await _app.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<string> ReceiveAsync(ClientWebSocket ws)
    {
        var buffer = new byte[16384];
        var result = await ws.ReceiveAsync(buffer, default).WaitAsync(TimeSpan.FromSeconds(10));
        return Encoding.UTF8.GetString(buffer, 0, result.Count);
    }
}
