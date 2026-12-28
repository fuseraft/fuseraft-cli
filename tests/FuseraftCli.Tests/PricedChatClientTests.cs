using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Chat;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class PricedChatClientTests
{
    private sealed class Answering(UsageDetails usage) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = usage });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            yield return new ChatResponseUpdate { Contents = [new UsageContent(usage)] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static UsageDetails Usage() => new() { InputTokenCount = 1_000_000, OutputTokenCount = 100_000 };

    [Fact]
    public async Task AReply_CarriesItsCallsListPriceCost()
    {
        var client = new PricedChatClient(new Answering(Usage()), "claude-sonnet-5-5", null);

        var response = await client.GetResponseAsync("hi");

        Assert.Equal(3m, response.Usage.CostUsd());
        Assert.False(response.Usage.CostReported());
    }

    [Fact]
    public async Task AStreamedReply_PricesItsUsage_AtYourPricesFirst()
    {
        var prices = new Dictionary<string, ModelPrice> { ["grok-4"] = new() { Input = 3, Output = 15 } };
        var client = new PricedChatClient(new Answering(Usage()), "grok-4.7", prices);

        var updates = await client.GetStreamingResponseAsync("hi").ToListAsync();

        var usage = updates.SelectMany(u => u.Contents).OfType<UsageContent>().Single().Details;
        Assert.Equal(4.5m, usage.CostUsd());
    }

    [Fact]
    public async Task AModelWithNoPrice_GetsNoCost()
    {
        var client = new PricedChatClient(new Answering(Usage()), "some-local-model", null);

        Assert.Null((await client.GetResponseAsync("hi")).Usage.CostUsd());
    }
}
