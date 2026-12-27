using fuseraft.Infrastructure.Acp;
using System.Text.Json.Nodes;
using fuseraft.Cli.Acp;

namespace FuseraftCli.Tests;

public sealed class AcpConnectionTests
{
    [Fact]
    public async Task A_request_is_answered_under_its_own_id()
    {
        var client = new AcpTestClient();
        client.Connection.OnRequest = (method, p) => Task.FromResult(new AcpReply(new JsonObject { ["echo"] = method }));

        var response = await client.RequestAsync("ping", new JsonObject());

        Assert.Equal("ping", response["result"]!["echo"]!.GetValue<string>());
        Assert.Equal("2.0", response["jsonrpc"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_string_id_comes_back_as_a_string()
    {
        var client = new AcpTestClient();
        client.Connection.OnRequest = (_, _) => Task.FromResult(new AcpReply(null));

        client.SendRaw("""{"jsonrpc":"2.0","id":"req-1","method":"ping"}""");

        var response = await WaitForAsync(client, m => m["id"]?.ToString() == "req-1");
        Assert.Equal(System.Text.Json.JsonValueKind.String, response["id"]!.GetValueKind());
        Assert.NotNull(response["result"]);
    }

    [Fact]
    public async Task An_acp_exception_becomes_its_json_rpc_error()
    {
        var client = new AcpTestClient();
        client.Connection.OnRequest = (_, _) => throw new AcpException(AcpException.NotFound, "no such session");

        var response = await client.RequestAsync("session/load", new JsonObject());

        Assert.Equal(-32002, response["error"]!["code"]!.GetValue<int>());
        Assert.Contains("no such session", response["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Any_other_exception_is_an_internal_error()
    {
        var client = new AcpTestClient();
        client.Connection.OnRequest = (_, _) => throw new InvalidOperationException("boom");

        var response = await client.RequestAsync("x", new JsonObject());

        Assert.Equal(-32603, response["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Unparseable_input_is_a_parse_error_and_the_connection_carries_on()
    {
        var client = new AcpTestClient();
        client.Connection.OnRequest = (_, _) => Task.FromResult(new AcpReply(null));

        client.SendRaw("{not json");
        var response = await client.RequestAsync("ping", new JsonObject());

        Assert.NotNull(response["result"]);
        Assert.Contains(client.Received, m => m["error"]?["code"]?.GetValue<int>() == -32700);
    }

    [Fact]
    public async Task A_notification_gets_no_response()
    {
        var client = new AcpTestClient();
        var seen = new TaskCompletionSource<string>();
        client.Connection.OnNotification = (method, _) => seen.TrySetResult(method);
        client.Connection.OnRequest = (_, _) => Task.FromResult(new AcpReply(null));

        client.Notify("session/cancel", new JsonObject { ["sessionId"] = "s" });
        Assert.Equal("session/cancel", await seen.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await client.RequestAsync("ping", new JsonObject());

        Assert.Single(client.Received);
    }

    [Fact]
    public async Task Work_after_a_reply_runs_once_the_response_is_sent()
    {
        var client = new AcpTestClient();
        client.Connection.OnRequest = (_, _) => Task.FromResult(new AcpReply(new JsonObject(),
            () => client.Connection.NotifyAsync("session/update", new JsonObject { ["n"] = 1 })));

        await client.RequestAsync("session/new", new JsonObject());
        await WaitForAsync(client, m => m["method"]?.ToString() == "session/update");

        Assert.NotNull(client.Received[0]["result"]);
        Assert.Equal("session/update", client.Received[1]["method"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_request_to_the_client_waits_for_its_answer()
    {
        var client = new AcpTestClient { OnPermission = _ => AcpTestClient.Selected("reject_once") };

        var result = await client.Connection.RequestAsync("session/request_permission", new JsonObject { ["sessionId"] = "s" })
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("reject_once", result!["outcome"]!["optionId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Requests_to_the_client_fail_when_it_disconnects()
    {
        var client = new AcpTestClient { OnPermission = _ => null };

        var asked = client.Connection.RequestAsync("session/request_permission", new JsonObject());
        await WaitForAsync(client, m => m["method"]?.ToString() == "session/request_permission");
        client.Close();

        await Assert.ThrowsAsync<IOException>(() => asked.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static async Task<JsonObject> WaitForAsync(AcpTestClient client, Func<JsonObject, bool> match)
    {
        for (var i = 0; i < 500; i++)
        {
            lock (client.Received)
                if (client.Received.FirstOrDefault(match) is { } found) return found;
            await Task.Delay(10);
        }
        throw new TimeoutException();
    }
}
