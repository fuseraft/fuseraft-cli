using fuseraft.Infrastructure.Chat;
using fuseraft.Orchestration;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class OrchestratorHelpersTests
{
    [Fact]
    public void ExtractUsage_KeepsTheTurnsCacheUse_AndCost()
    {
        var usage = new UsageDetails
        {
            InputTokenCount  = 200,
            OutputTokenCount = 50,
            AdditionalCounts = new() { ["CacheCreationInputTokens"] = 300, [CacheUsageBackfillChatClient.CacheReadInputTokensKey] = 9_500 },
        };
        usage.SetCost(0.0123m, reported: false);

        var turn = OrchestratorHelpers.ExtractUsage(new AgentResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = usage })!;

        Assert.Equal(200, turn.InputTokens);
        Assert.Equal(10_000, turn.PromptTokens);
        Assert.Equal(9_500, turn.CacheReadTokens);
        Assert.Equal(300, turn.CacheWriteTokens);
        Assert.Equal(0.0123m, turn.CostUsd);
        Assert.False(turn.CostReported);
    }

    [Fact]
    public void ExtractUsage_LeavesCacheUnknown_WhenTheProviderReportedNone()
    {
        var turn = OrchestratorHelpers.ExtractUsage(new AgentResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            { Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 } })!;

        Assert.Null(turn.PromptTokens);
        Assert.Null(turn.CacheReadTokens);
        Assert.Null(turn.CostUsd);
    }
}
