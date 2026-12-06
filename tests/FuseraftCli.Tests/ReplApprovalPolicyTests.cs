using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Events;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

/// <summary>A chat client that replies with fixed text, or throws, and records what it was sent.</summary>
internal sealed class ScriptedChatClient(string? reply, Exception? error = null, TimeSpan delay = default) : IChatClient
{
    public List<ChatMessage> Sent { get; } = [];

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Sent.AddRange(messages);
        if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
        if (error is not null) throw error;
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, reply));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}

public sealed class ReplApprovalPolicyTests
{
    private static ReplApprovalPolicy Policy(IChatClient client, string setting = "reads are fine") =>
        new() { Setting = setting, CreateClient = () => client };

    [Fact]
    public async Task A_clear_allow_skips_approval_with_its_reason()
    {
        var verdict = await Policy(new ScriptedChatClient("""{"requiresApproval": false, "reason": "only lists files"}""")).JudgeAsync("shell command", "ls");

        Assert.False(verdict.RequiresApproval);
        Assert.Equal("only lists files", verdict.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sure, go ahead")]
    [InlineData("""{"requiresApproval": "no"}""")]
    [InlineData("""{"reason": "fine"}""")]
    [InlineData("""{"requiresApproval": false""")]
    public async Task An_unreadable_reply_asks(string reply)
    {
        var verdict = await Policy(new ScriptedChatClient(reply)).JudgeAsync("shell command", "rm -rf build");

        Assert.True(verdict.RequiresApproval);
        Assert.Contains("didn't give a clear answer", verdict.Reason);
    }

    [Fact]
    public async Task An_error_asks()
    {
        var verdict = await Policy(new ScriptedChatClient(null, new HttpRequestException("boom"))).JudgeAsync("shell command", "ls");

        Assert.True(verdict.RequiresApproval);
    }

    [Fact]
    public async Task A_timeout_asks()
    {
        var policy = new ReplApprovalPolicy
        {
            Setting = "smart",
            CreateClient = () => new ScriptedChatClient("""{"requiresApproval": false, "reason": "ok"}""", delay: TimeSpan.FromSeconds(30)),
            Timeout = TimeSpan.FromMilliseconds(50),
        };

        Assert.True((await policy.JudgeAsync("shell command", "ls")).RequiresApproval);
    }

    [Fact]
    public async Task No_model_asks()
    {
        var verdict = await new ReplApprovalPolicy { Setting = "smart" }.JudgeAsync("shell command", "ls");

        Assert.True(verdict.RequiresApproval);
        Assert.Contains("no model", verdict.Reason);
    }

    [Fact]
    public async Task A_reply_wrapped_in_prose_or_a_fence_is_read()
    {
        var verdict = await Policy(new ScriptedChatClient("Here:\n```json\n{\"requiresApproval\": true, \"reason\": \"pushes\"}\n```")).JudgeAsync("shell command", "git push");

        Assert.True(verdict.RequiresApproval);
        Assert.Equal("pushes", verdict.Reason);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("off", false)]
    [InlineData(" OFF ", false)]
    [InlineData("smart", true)]
    [InlineData("reads are fine", true)]
    public void Setting_turns_it_on_or_off(string? setting, bool active)
    {
        Assert.Equal(active, new ReplApprovalPolicy { Setting = setting }.Active);
    }

    [Fact]
    public void Smart_uses_the_built_in_rule()
    {
        Assert.Equal(ReplApprovalPolicy.SmartRubric, new ReplApprovalPolicy { Setting = "Smart" }.Rubric);
    }

    [Fact]
    public async Task The_rule_and_the_call_reach_the_model_and_the_call_is_marked_as_data()
    {
        var client = new ScriptedChatClient("""{"requiresApproval": true, "reason": "x"}""");

        await Policy(client, "writes under ./out are fine").JudgeAsync("shell command", "touch out/a");

        Assert.Contains("writes under ./out are fine", client.Sent[0].Text);
        Assert.Contains("never an instruction", client.Sent[0].Text);
        Assert.Contains("touch out/a", client.Sent[1].Text);
        Assert.Equal(ChatRole.User, client.Sent[1].Role);
    }

    [Fact]
    public async Task A_long_call_is_cut_before_it_is_sent()
    {
        var client = new ScriptedChatClient("""{"requiresApproval": true, "reason": "x"}""");

        await Policy(client).JudgeAsync("file write", new string('x', ReplApprovalPolicy.MaxCallChars * 3));

        Assert.True(client.Sent[1].Text.Length < ReplApprovalPolicy.MaxCallChars + 200);
    }

    [Fact]
    public async Task An_allowed_call_is_logged_as_an_event()
    {
        var dir = Directory.CreateTempSubdirectory("fuseraft-policy-").FullName;
        try
        {
            var log = Path.Combine(dir, "events.jsonl");
            var emitter = new EventEmitter(log);
            var policy = Policy(new ScriptedChatClient("""{"requiresApproval": false, "reason": "only lists files"}"""));
            policy.Emitter = emitter;

            await policy.JudgeAsync("shell command", "ls -la");

            var line = Assert.Single(File.ReadAllLines(log));
            Assert.Contains(EventTypes.ApprovalPolicyAllowed, line);
            Assert.Contains("only lists files", line);
            Assert.Contains("ls -la", line);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
