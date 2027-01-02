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

    // A restart replays turns as text and puts back the corrections still pending, each naming its agent. Every agent must
    // then get exactly what it would have got without the restart: a correction that followed one agent's turn keeps
    // going to that agent, though the replay puts it after other agents' turns.
    [Fact]
    public async Task PendingCorrections_RestoredAfterAReplay_ReachTheSameAgents()
    {
        static ChatMessage Turn(string agent, string text) => new(ChatRole.Assistant, text) { AuthorName = agent };
        var before = new List<ChatMessage>
        {
            new(ChatRole.User, "Fix the parser."),
            Turn("Tester", "tests fail"),
            new(ChatRole.User, "Transition 'Tester' → 'end' blocked: DELIVERED_TO_TESTER"),
            Turn("Tester", "still failing"),
            new(ChatRole.User, "Transition 'Tester' → 'end' blocked: PENDING_FOR_TESTER"),
            ContextWindowFilter.CorrectionFor("Coder", "VERIFICATION FINDING [Verifier]: PENDING_FOR_CODER"),
            Turn("Verifier", "audited"),
        };

        var pending = ContextAssembler.PendingCorrections(before);
        Assert.Equal(["Tester", "Coder"], pending.Select(p => p.Agent));

        var after = before.Where(m => m.Role != ChatRole.User).Prepend(before[0])
            .Select(m => new ChatMessage(m.Role, m.Text) { AuthorName = m.AuthorName })
            .Concat(pending.Select(p => ContextWindowFilter.CorrectionFor(p.Agent, p.Message.Text)))
            .ToList();

        foreach (var agent in new[] { "Tester", "Coder", "Verifier" })
        {
            async Task<string[]> Corrections(List<ChatMessage> history) =>
                [.. (await new ContextAssembler().AssembleForAgentAsync(agent, "Fix the parser.", [], history))
                    .Messages.Skip(1).Select(m => m.Text)];
            Assert.Equal(await Corrections(before), await Corrections(after));
        }
        Assert.Equal(["Transition 'Tester' → 'end' blocked: PENDING_FOR_TESTER"],
            (await new ContextAssembler().AssembleForAgentAsync("Tester", "Fix the parser.", [], after)).Messages.Skip(1).Select(m => m.Text));
    }

    // #414: with nothing of its own recorded, changes_recent used to fall back to the log's last entries, whoever made them.
    [Fact]
    public async Task ChangesRecent_NeverShowsAnotherSessionsEntries()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuseraft_ca_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var log = Path.Combine(dir, "changes.json");
            File.WriteAllText(log, System.Text.Json.JsonSerializer.Serialize(new ChangeLog
            {
                Entries = [new ChangeEntry { SessionId = "theirs", Agent = "Developer", FilesWritten = ["src/theirs.cs"] }],
            }));
            var assembler = new ContextAssembler(changeLogPath: log);
            assembler.SetSessionId("mine");

            var none = await assembler.ResolveAsync("Reviewer", [new ContextSource { Source = "changes_recent" }]);
            Assert.True(none is null || !none.Contains("src/theirs.cs"), none);

            File.WriteAllText(log, System.Text.Json.JsonSerializer.Serialize(new ChangeLog
            {
                Entries =
                [
                    new ChangeEntry { SessionId = "mine", Agent = "Developer", FilesWritten = ["src/mine.cs"] },
                    new ChangeEntry { SessionId = "theirs", Agent = "Developer", FilesWritten = ["src/theirs.cs"] },
                ],
            }));
            var text = await assembler.ResolveAsync("Reviewer", [new ContextSource { Source = "changes_recent" }]);
            Assert.Contains("src/mine.cs", text);
            Assert.DoesNotContain("src/theirs.cs", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
