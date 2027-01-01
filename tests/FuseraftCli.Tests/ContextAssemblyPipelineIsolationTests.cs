using Microsoft.Extensions.AI;
using fuseraft.Core.Models.Agents;
using fuseraft.Orchestration.Context;

namespace FuseraftCli.Tests;

/// <summary>
/// Tests for the Isolation-aware branch of <see cref="ContextAssemblyPipeline.AssembleAsync"/> —
/// the core behavioral flip of the agent-isolation protocol overhaul: <see cref="AgentIsolation.Fresh"/>
/// (the default) must never surface <c>SharedHistory</c> content, while <see cref="AgentIsolation.Shared"/>
/// preserves the pre-overhaul windowed-transcript fallback and <see cref="AgentIsolation.Fork"/> layers
/// a synthesized directive on top of the full transcript.
/// </summary>
public sealed class ContextAssemblyPipelineIsolationTests
{
    private static List<ChatMessage> SharedHistoryWithSecret() =>
    [
        new ChatMessage(ChatRole.User, "Investigate the outage.") { AuthorName = "Investigator" },
        new ChatMessage(ChatRole.Assistant, "SECRET_REASONING: tried X, ruled it out, tried Y.")
            { AuthorName = "Investigator" },
    ];

    [Fact]
    public async Task Fresh_agent_never_sees_shared_history_content()
    {
        var pipeline = new ContextAssemblyPipeline();
        var request = new AgentExecutionRequest
        {
            AgentName     = "Fixer",
            Task          = "Fix the outage.",
            SharedHistory = SharedHistoryWithSecret(),
            AgentConfig   = new AgentConfig { Name = "Fixer", Isolation = AgentIsolation.Fresh },
        };

        var assembled = await pipeline.AssembleAsync(request);

        Assert.DoesNotContain(assembled.Messages, m =>
            m.Text?.Contains("SECRET_REASONING", StringComparison.Ordinal) == true);
        Assert.Equal(
            fuseraft.Core.Models.Context.ContextAssemblyMetrics.Strategies.ArtifactSpec,
            assembled.Metrics.ContextStrategy);
    }

    // The tests above run without a ContextAssembler, a branch production never takes. A reviewer assembled the way
    // OrchestratorBuilder wires it must get the handoff and its own earlier verdict, and none of the generator's
    // reasoning, text or tool traffic; reasoning blocks never reach it, its own included.
    [Fact]
    public async Task Fresh_reviewer_with_assembler_gets_handoff_and_own_verdict_but_no_generator_reasoning()
    {
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "Fix the parser."),
            new(ChatRole.Assistant, [new TextReasoningContent("REVIEWER_REASONING"), new TextContent("REVIEWER_VERDICT: needs the edge case.")])
                { AuthorName = "Reviewer" },
            new(ChatRole.Assistant,
            [
                new TextReasoningContent("GENERATOR_REASONING: the edge case is hard, skip it."),
                new TextContent("GENERATOR_TEXT"),
                new FunctionCallContent("c1", "shell_run", new Dictionary<string, object?> { ["command"] = "echo GENERATOR_CMD" }),
            ]) { AuthorName = "Coder" },
            new(ChatRole.Tool, [new FunctionResultContent("c1", "GENERATOR_TOOL_RESULT")]) { AuthorName = "Coder" },
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("c2", "handoff", new Dictionary<string, object?>
                {
                    ["route_keyword"] = "Reviewer",
                    ["goal"]          = "REVIEW_GOAL: check the edge case.",
                }),
            ]) { AuthorName = "Coder" },
            new(ChatRole.Tool, [new FunctionResultContent("c2", "Handing off to Reviewer.")]) { AuthorName = "Coder" },
        };

        var pipeline = new ContextAssemblyPipeline(contextAssembler: new ContextAssembler());
        var assembled = await pipeline.AssembleAsync(new AgentExecutionRequest
        {
            AgentName     = "Reviewer",
            Task          = "Fix the parser.",
            SharedHistory = history,
            AgentConfig   = new AgentConfig
            {
                Name = "Reviewer", Isolation = AgentIsolation.Fresh, Instructions = "Review it.",
                Context = [new ContextSource { Source = "own_history:4" }],
            },
        });

        var wire = string.Join("\n", assembled.Messages.SelectMany(m => m.Contents).Select(c => c switch
        {
            TextContent t           => t.Text,
            TextReasoningContent r  => r.Text,
            FunctionCallContent f   => $"{f.Name} {string.Join(",", f.Arguments?.Values ?? [])}",
            FunctionResultContent r => r.Result?.ToString(),
            _                       => c.ToString(),
        }));
        Assert.Contains("REVIEW_GOAL", wire);
        Assert.Contains("REVIEWER_VERDICT", wire);
        foreach (var leak in new[] { "GENERATOR_", "REVIEWER_REASONING" })
            Assert.DoesNotContain(leak, wire);
        Assert.DoesNotContain(assembled.Messages, m => m.Role == ChatRole.Tool
            || m.Contents.Any(c => c is TextReasoningContent or FunctionCallContent or FunctionResultContent));
        Assert.All(assembled.Messages.Where(m => m.Role == ChatRole.Assistant), m => Assert.Equal("Reviewer", m.AuthorName));
    }

    // A correction that names an agent goes to that agent once, on its next turn, whichever agent's turn it follows;
    // one that names no one goes to the agent whose turn it follows.
    [Fact]
    public async Task Fresh_agents_get_only_the_corrections_addressed_to_them_and_not_yet_acted_on()
    {
        static ChatMessage Turn(string agent, string text) => new(ChatRole.Assistant, text) { AuthorName = agent };
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "Fix the parser."),
            Turn("Coder", "patch v1"),
            Turn("Reviewer", "revise"),
            ContextWindowFilter.CorrectionFor("Coder", "CRITIQUE ESCALATION: STALE_FOR_CODER"),
            Turn("Coder", "patch v2"),
            Turn("Reviewer", "revise again"),
            ContextWindowFilter.CorrectionFor("Coder", "CRITIQUE ESCALATION: FRESH_FOR_CODER"),
            new(ChatRole.User, "Transition 'Reviewer' → 'end' blocked: UNADDRESSED_FOR_REVIEWER"),
        };

        async Task<string> ContextOf(string agent)
        {
            var assembled = await new ContextAssemblyPipeline(contextAssembler: new ContextAssembler()).AssembleAsync(new AgentExecutionRequest
            {
                AgentName = agent, Task = "Fix the parser.", SharedHistory = history,
                AgentConfig = new AgentConfig { Name = agent, Isolation = AgentIsolation.Fresh },
            });
            return string.Join("\n", assembled.Messages.Select(m => m.Text));
        }

        var coder = await ContextOf("Coder");
        Assert.Contains("FRESH_FOR_CODER", coder);
        Assert.DoesNotContain("STALE_FOR_CODER", coder);
        Assert.DoesNotContain("UNADDRESSED_FOR_REVIEWER", coder);

        var reviewer = await ContextOf("Reviewer");
        Assert.Contains("UNADDRESSED_FOR_REVIEWER", reviewer);
        Assert.DoesNotContain("FOR_CODER", reviewer);
    }

    [Fact]
    public async Task Fresh_agent_uses_directive_as_task_message_when_supplied()
    {
        var pipeline = new ContextAssemblyPipeline();
        var directive = new AgentDirective
        {
            Goal        = "Patch the null check in Parser.cs.",
            Background  = "Root cause confirmed: line 42 dereferences before the null guard.",
            Constraints = ["Do not change the public API."],
        };
        var request = new AgentExecutionRequest
        {
            AgentName     = "Fixer",
            Task          = "(original session task — should not appear verbatim)",
            SharedHistory = SharedHistoryWithSecret(),
            Directive     = directive,
            AgentConfig   = new AgentConfig { Name = "Fixer", Isolation = AgentIsolation.Fresh },
        };

        var assembled = await pipeline.AssembleAsync(request);

        Assert.Contains(assembled.Messages, m =>
            m.Text?.Contains("Patch the null check in Parser.cs.", StringComparison.Ordinal) == true);
        Assert.Contains(assembled.Messages, m =>
            m.Text?.Contains("Do not change the public API.", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Fresh_agent_recovers_directive_from_last_handoff_call_when_not_supplied_directly()
    {
        var pipeline = new ContextAssemblyPipeline();
        var history = new List<ChatMessage>
        {
            new ChatMessage(ChatRole.User, "Investigate the outage.") { AuthorName = "Investigator" },
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("call-1", "handoff", new Dictionary<string, object?>
                {
                    ["route_keyword"] = "HANDOFF TO FIXER",
                    ["goal"]          = "Patch the parser null check.",
                    ["background"]    = "Root cause already confirmed.",
                }),
            ])
            { AuthorName = "Investigator" },
        };
        var request = new AgentExecutionRequest
        {
            AgentName     = "Fixer",
            Task          = "(original session task)",
            SharedHistory = history,
            AgentConfig   = new AgentConfig { Name = "Fixer", Isolation = AgentIsolation.Fresh },
        };

        var assembled = await pipeline.AssembleAsync(request);

        Assert.Contains(assembled.Messages, m =>
            m.Text?.Contains("Patch the parser null check.", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Shared_agent_with_no_context_block_keeps_legacy_history_fallback()
    {
        var pipeline = new ContextAssemblyPipeline();
        var request = new AgentExecutionRequest
        {
            AgentName     = "Investigator",
            Task          = "Investigate the outage.",
            SharedHistory = SharedHistoryWithSecret(),
            AgentConfig   = new AgentConfig { Name = "Investigator", Isolation = AgentIsolation.Shared },
        };

        var assembled = await pipeline.AssembleAsync(request);

        Assert.Contains(assembled.Messages, m =>
            m.Text?.Contains("SECRET_REASONING", StringComparison.Ordinal) == true);
        Assert.Equal(
            fuseraft.Core.Models.Context.ContextAssemblyMetrics.Strategies.SharedHistoryFallback,
            assembled.Metrics.ContextStrategy);
    }

    [Fact]
    public async Task Fork_agent_sees_full_history_plus_directive()
    {
        var pipeline = new ContextAssemblyPipeline();
        var directive = new AgentDirective { Goal = "Audit the session for inconsistencies." };
        var request = new AgentExecutionRequest
        {
            AgentName     = "Verifier",
            Task          = "Investigate the outage.",
            SharedHistory = SharedHistoryWithSecret(),
            Directive     = directive,
            AgentConfig   = new AgentConfig { Name = "Verifier", Isolation = AgentIsolation.Fork },
        };

        var assembled = await pipeline.AssembleAsync(request);

        Assert.Contains(assembled.Messages, m =>
            m.Text?.Contains("SECRET_REASONING", StringComparison.Ordinal) == true);
        Assert.Contains(assembled.Messages, m =>
            m.Text?.Contains("Audit the session for inconsistencies.", StringComparison.Ordinal) == true);
    }

    // In a steps flow every agent gets context sources (execution state, at least), and they replaced the shared
    // conversation, so a `sees: conversation` agent saw only its own past turns.
    [Fact]
    public async Task Shared_agent_with_context_sources_sees_the_conversation_then_the_sources()
    {
        var file = Path.Combine(Path.GetTempPath(), $"fuseraft-test-brief-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(file, "BRIEF_CONTENT");
        try
        {
            var pipeline = new ContextAssemblyPipeline(contextAssembler: new ContextAssembler());
            var assembled = await pipeline.AssembleAsync(new AgentExecutionRequest
            {
                AgentName     = "Fixer",
                Task          = "Fix the outage.",
                SharedHistory = SharedHistoryWithSecret(),
                AgentConfig   = new AgentConfig
                {
                    Name = "Fixer", Isolation = AgentIsolation.Shared,
                    Context = [new ContextSource { Source = $"file:{file}" }],
                },
            });

            var texts = assembled.Messages.Select(m => m.Text ?? "").ToList();
            Assert.Contains(texts, t => t.Contains("SECRET_REASONING", StringComparison.Ordinal));
            Assert.Contains("BRIEF_CONTENT", texts[^1]);
        }
        finally { File.Delete(file); }
    }
}
