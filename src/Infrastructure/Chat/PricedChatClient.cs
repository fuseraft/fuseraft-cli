using fuseraft.Core.Models.Config;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Chat;

/// <summary>
/// Adds each call's list-price cost (<see cref="ModelPricing"/>) to its usage, so a turn's usage, which adds up its
/// calls, carries what the turn cost. A model with no price gets no cost.
/// </summary>
internal sealed class PricedChatClient(IChatClient inner, string modelId, IReadOnlyDictionary<string, ModelPrice>? prices)
    : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        Price(response.Usage);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            foreach (var usage in update.Contents.OfType<UsageContent>()) Price(usage.Details);
            yield return update;
        }
    }

    private void Price(UsageDetails? usage)
    {
        if (usage is not null && ModelPricing.Cost(modelId, usage, prices) is { } cost)
            usage.SetCost(cost, reported: false);
    }
}
