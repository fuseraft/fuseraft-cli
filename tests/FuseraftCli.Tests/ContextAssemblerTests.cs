using Microsoft.Extensions.AI;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration.Context;

namespace FuseraftCli.Tests;

public sealed class ContextAssemblerTests
{
    private static ChatMessage Writer(params AIContent[] contents) => new(ChatRole.Assistant, contents) { AuthorName = "Writer" };

    // A turn as the orchestrator records it: tool calls and results, a handoff, then the final text,
    // followed by what the state machine injects when the handoff is refused.
    private static List<ChatMessage> RefusedTurn() =>
    [
        new(ChatRole.User, "Write hello.txt."),
        Writer(new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["path"] = "hello.txt" })),
        new(ChatRole.Tool, [new FunctionResultContent("c1", "ok")]),
        Writer(new FunctionCallContent("c2", HandoffPlugin.FunctionName, new Dictionary<string, object?> { [HandoffPlugin.ArgumentName] = "end" })),
        new(ChatRole.Tool, [new FunctionResultContent("c2", "ok")]),
        Writer(new TextContent("File written. Handing off.")),
        new(ChatRole.User, "The operator didn't approve the handoff to end.\n1. Keep working on this step."),
        new(ChatRole.User, "[fuseraft:blocked Writer→end]"),
    ];

    [Fact]
    public async Task RefusedHandoff_ReachesTheAgentThatSeesOnlyItsHandoff()
    {
        var result = await new ContextAssembler().AssembleForAgentAsync(
            "Writer", "Write hello.txt.", [new ContextSource { Source = "own_history:4" }], RefusedTurn());

        Assert.Contains(result.Messages, m => m.Role == ChatRole.User && m.Text.StartsWith("The operator didn't approve", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CorrectionForAnotherAgent_IsNotShown()
    {
        var history = RefusedTurn();
        history.Add(new ChatMessage(ChatRole.Assistant, "Reviewing.") { AuthorName = "Reviewer" });
        history.Add(new ChatMessage(ChatRole.User, "MISSING ARTIFACT — Handoff 'Reviewer' → 'end' is blocked"));

        var result = await new ContextAssembler().AssembleForAgentAsync(
            "Writer", "Write hello.txt.", [new ContextSource { Source = "own_history:4" }], history);

        Assert.DoesNotContain(result.Messages, m => m.Text.StartsWith("MISSING ARTIFACT", StringComparison.Ordinal));
        Assert.Contains(result.Messages, m => m.Text.StartsWith("The operator didn't approve", StringComparison.Ordinal));
    }

    private static List<ChatMessage> AfterFanOut() =>
    [
        new(ChatRole.User, "Summarise the docs."),
        new(ChatRole.Assistant, "Listed them.") { AuthorName = "Splitter" },
        new(ChatRole.User, "[fuseraft: Splitter → parallel(Mapper × 2) → Reducer]"),
        new(ChatRole.User, "[fuseraft: parallel merge — union]\n\n--- Mapper (item 1 of 2) ---\nA is fine"),
        new(ChatRole.User, "[fuseraft: Splitter → Reducer]"),
    ];

    [Fact]
    public async Task JoinAgent_SeesItsBranchResults()
    {
        var directive = new fuseraft.Core.Models.Agents.AgentDirective { Goal = "Check your one document." };
        var result = await new ContextAssembler().AssembleForAgentAsync("Reducer", "Summarise the docs.", [], AfterFanOut(), directive);

        Assert.Contains(result.Messages, m => m.Text.Contains("A is fine", StringComparison.Ordinal));
        Assert.Equal("Summarise the docs.", result.Messages[0].Text);
        Assert.DoesNotContain(result.Messages, m => m.Text.Contains("your one document", StringComparison.Ordinal));
    }

    [Fact]
    public async Task JoinAgent_RunAgainAfterACorrection_StillSeesThem()
    {
        var history = AfterFanOut();
        history.Add(new ChatMessage(ChatRole.Assistant, "Done.") { AuthorName = "Reducer" });
        history.Add(new ChatMessage(ChatRole.User, "MISSING ARTIFACT — Handoff 'Reducer' → 'end' is blocked"));

        var result = await new ContextAssembler().AssembleForAgentAsync("Reducer", "Summarise the docs.", [], history);

        Assert.Contains(result.Messages, m => m.Text.Contains("A is fine", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Splitter")]
    [InlineData("Mapper")]
    public async Task OtherAgents_DoNotSeeBranchResults(string agent)
    {
        var result = await new ContextAssembler().AssembleForAgentAsync(agent, "Summarise the docs.", [], AfterFanOut());

        Assert.DoesNotContain(result.Messages, m => m.Text.Contains("A is fine", StringComparison.Ordinal));
    }

    [Fact]
    public async Task JoinAgent_AfterTheFlowMovedOn_DoesNotSeeOldResults()
    {
        var history = AfterFanOut();
        history.Add(new ChatMessage(ChatRole.Assistant, "Summary written.") { AuthorName = "Reducer" });
        history.Add(new ChatMessage(ChatRole.Assistant, "Needs another pass.") { AuthorName = "Reviewer" });

        var result = await new ContextAssembler().AssembleForAgentAsync("Reducer", "Summarise the docs.", [], history);

        Assert.DoesNotContain(result.Messages, m => m.Text.Contains("A is fine", StringComparison.Ordinal));
    }
}
