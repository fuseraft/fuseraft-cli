using fuseraft.Core.Models;
using fuseraft.Infrastructure.Agents;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

/// <summary>
/// A tool call the output limit cut off is refused with a result that says why. Run as it was, it failed with
/// "missing a value for the required parameter 'path'", and the model sent the same oversized write again.
/// </summary>
public sealed class AgentMiddlewareBuilderCutOffCallTests
{
    private bool _ran;

    private AIFunction WriteFile() =>
        AIFunctionFactory.Create((string path, string content) => { _ran = true; return "[OK] wrote " + path; }, "write_file");

    // Answers the first request with one call to write_file and the given finish reason, then with text.
    private sealed class OneCallClient(Dictionary<string, object?> arguments, ChatFinishReason finish) : IChatClient
    {
        public List<List<ChatMessage>> Sent { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Sent.Add(messages.ToList());
            return Task.FromResult(Sent.Count == 1
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "write_file", arguments)])) { FinishReason = finish }
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private async Task<string> ResultOf(Dictionary<string, object?> arguments, ChatFinishReason finish, bool streaming)
    {
        var inner = new OneCallClient(arguments, finish);
        var client = AgentMiddlewareBuilder.BuildEventEmitMiddleware(
            inner, new AgentConfig { Name = "a", Model = new() { ModelId = "m" } }, skillsProvider: null);
        var options = new ChatOptions { Tools = [WriteFile()] };
        List<ChatMessage> history = [new(ChatRole.User, "write it")];

        if (streaming)
            await foreach (var _ in client.GetStreamingResponseAsync(history, options)) { }
        else
            await client.GetResponseAsync(history, options);

        return inner.Sent[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString() ?? "";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallCutOffByTheOutputLimit_IsRefusedAndSaysWhy(bool streaming)
    {
        var result = await ResultOf([], ChatFinishReason.Length, streaming);

        Assert.False(_ran);
        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("output token limit", result);
        Assert.Contains("patch_file", result);
    }

    [Fact]
    public async Task AMissingArgument_WithoutTheOutputLimit_FailsAsBefore()
    {
        var result = await ResultOf([], ChatFinishReason.ToolCalls, streaming: true);

        Assert.False(_ran);
        Assert.DoesNotContain("output token limit", result);
    }

    [Fact]
    public async Task AWholeCall_InAReplyThatHitTheLimit_StillRuns()
    {
        var result = await ResultOf(new() { ["path"] = "a.txt", ["content"] = "x" }, ChatFinishReason.Length, streaming: true);

        Assert.True(_ran);
        Assert.Equal("[OK] wrote a.txt", result);
    }
}
