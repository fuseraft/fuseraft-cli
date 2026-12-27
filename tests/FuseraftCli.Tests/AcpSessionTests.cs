using fuseraft.Infrastructure.Acp;
using System.Text.Json;
using fuseraft.Cli.Acp;

namespace FuseraftCli.Tests;

public sealed class AcpSessionTests
{
    private static Task<AcpSession> StartAsync(FakeRepl repl) =>
        AcpSession.StartAsync((_, _, _) => repl, new AcpTestClient().Connection, Path.GetTempPath(), null, []);

    [Fact]
    public async Task A_prompt_after_the_repl_exited_fails_rather_than_waits()
    {
        var repl = new FakeRepl();
        var exited = new TaskCompletionSource();
        var session = await StartAsync(repl);
        session.Exited += _ => exited.TrySetResult();

        repl.Exit();
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<AcpException>(() => session.PromptAsync("""{"type":"user_input","text":"hi"}""")
            .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("exited", ex.Message);
    }

    [Fact]
    public async Task Its_id_is_the_one_the_repl_announced()
    {
        var session = await StartAsync(new FakeRepl("feed1234"));
        Assert.Equal("feed1234", session.Id);
    }

    [Fact]
    public async Task Cancel_with_no_turn_running_sends_nothing()
    {
        var repl = new FakeRepl();
        var session = await StartAsync(repl);

        await session.CancelAsync();

        Assert.Empty(repl.Written);
    }
}
