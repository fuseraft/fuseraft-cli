using Spectre.Console;
using fuseraft.Cli.Display;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Orchestration;

namespace FuseraftCli.Tests;

public sealed class RunRendererTests
{
    private static string Plain(string markup) => Markup.Remove(markup);

    private static AgentMessage Turn(string agent, int input = 0, int output = 0, params ToolCallRecord[] tools) => new()
    {
        AgentName = agent,
        Role      = MessageRole.Assistant,
        Content   = "done",
        Usage     = input + output > 0 ? new TokenUsage(input, output) : null,
        ToolCalls = tools,
    };

    [Fact]
    public void Header_names_the_team_its_agents_and_the_models_behind_its_aliases()
    {
        var config = new OrchestrationConfig
        {
            Name     = "Duo",
            MaxTurns = 8,
            Models   = new() { ["default"] = new ModelConfig { ModelId = "grok-4.7" } },
            Agents   = [new AgentConfig { Name = "Writer", Model = new ModelConfig { ModelId = "default" } },
                        new AgentConfig { Name = "Reviewer", Model = new ModelConfig { ModelId = "default" } }],
        };

        var lines = RunRenderer.HeaderLines(config, "abcd1234", "/work", resumed: true, "1.55.0").Select(Plain).ToList();

        Assert.Equal("◆ Duo  fuseraft run v1.55.0 · resumed", lines[0]);
        Assert.Equal("  Writer · Reviewer", lines[1]);
        Assert.Equal("  grok-4.7 · max 8 turns · session abcd1234", lines[2]);
    }

    [Fact]
    public void A_long_task_shows_its_first_lines_and_counts_the_rest()
    {
        var task = string.Join("\n", Enumerable.Range(1, 10).Select(i => $"line {i}"));
        var lines = RunRenderer.TaskLinesFor(task).Select(Plain).ToList();

        Assert.Equal("Task  line 1", lines[0]);
        Assert.Equal(RunRenderer.TaskLines + 1, lines.Count);
        Assert.Contains("4 more lines", lines[^1]);
    }

    [Fact]
    public void Tool_lines_skip_handoffs_shorten_paths_and_count_what_isnt_listed()
    {
        var calls = new List<ToolCallRecord> { new("handoff", "route_keyword=Reviewer", true) };
        calls.AddRange(Enumerable.Range(1, 8).Select(i => new ToolCallRecord("read_file", $"path=/work/src/f{i}.cs", i != 2)));

        var some = RunRenderer.ToolLinesFor(calls, all: false, "/work").Select(Plain).ToList();
        Assert.DoesNotContain(some, l => l.Contains("handoff"));
        Assert.Equal("  ✓ read_file  src/f1.cs", some[0]);
        Assert.StartsWith("  ✗", some[1]);
        Assert.Contains("2 more tool calls", some[^1]);

        Assert.Equal(8, RunRenderer.ToolLinesFor(calls, all: true, "/work").Count());
        Assert.Empty(RunRenderer.ToolLinesFor([new("handoff", null, true)], all: true, "/work"));
    }

    [Theory]
    [InlineData("command=dotnet test", "dotnet test")]
    [InlineData("path=/elsewhere/x.cs", "/elsewhere/x.cs")]
    [InlineData("a = b, c", "a = b, c")]
    [InlineData("directory=/work/", ".")]
    public void Args_show_the_value_alone(string summary, string shown) =>
        Assert.Equal(shown, RunRenderer.Args(summary, "/work"));

    [Fact]
    public void A_passed_handoff_lists_its_gates_and_a_blocked_one_says_why()
    {
        var passed = Plain(RunRenderer.RouteLine(new RouteNotice("Writer", "Reviewer", ["anyFileWritten", "commandSucceeded dotnet test"])));
        Assert.Equal("  ↳ Reviewer  ✓ anyFileWritten  ✓ commandSucceeded dotnet test", passed);
        Assert.Equal("  ↳ end", Plain(RunRenderer.RouteLine(new RouteNotice("Reviewer", "end", []))));

        var blocked = Plain(RunRenderer.RouteLine(new RouteNotice("Writer", "Reviewer", ["x"], FailedGate: "x",
            Error: "Contract 'x' failed — no shell command matching 'dotnet test' in session log.\nmore", Attempt: 1, Threshold: 3)));
        Assert.Contains("Reviewer blocked · back to Writer · attempt 1 of 3", blocked);
        Assert.Contains("✗ No shell command matching 'dotnet test'", blocked);
        Assert.DoesNotContain("more", blocked);
    }

    [Fact]
    public void Summary_gives_the_outcome_cost_per_agent_and_how_to_resume_a_failure()
    {
        var messages = new List<AgentMessage>
        {
            Turn("Writer", 12_000, 500, new ToolCallRecord("write_file", "path=a", true)),
            Turn("Reviewer", 900, 100),
        };

        var ok = RunRenderer.SummaryLines(new RunSummary(messages, true, TimeSpan.FromSeconds(75), SessionId: "s1") { FinishedBy = "Reviewer", GateFailures = 1 })
            .Select(Plain).ToList();
        Assert.Equal("✓ Complete · Reviewer ended the flow  1m 15s · 2 turns · 14k tokens · 1 tool call", ok[1]);
        Assert.Equal("  Writer 1× 13k   Reviewer 1× 1k", ok[2]);
        Assert.Contains("1 gate failure corrected", ok[3]);
        Assert.DoesNotContain(ok, l => l.Contains("resume"));

        var failed = RunRenderer.SummaryLines(new RunSummary(messages, false, TimeSpan.FromSeconds(3), "stuck", "s1") { ConfigArg = "team.yaml" })
            .Select(Plain).ToList();
        Assert.StartsWith("✗ Failed", failed[1]);
        Assert.Contains(failed, l => l.Contains("fuseraft run --resume s1 -c team.yaml"));

        Assert.StartsWith("■ Stopped", RunRenderer.SummaryLines(new RunSummary(messages, false, TimeSpan.Zero, "Cancelled.")).Select(Plain).ElementAt(1));
    }

    [Fact]
    public void Summary_gives_the_runs_cost_its_cache_share_and_marks_a_cost_an_agent_reported()
    {
        var messages = new List<AgentMessage>
        {
            Turn("Planner", 100, 400) with { Usage = new TokenUsage(100, 400) { PromptTokens = 10_000, CacheReadTokens = 9_000, CacheWriteTokens = 900, CostUsd = 0.0118m } },
            Turn("Coder", 50_000, 500) with { Usage = new TokenUsage(50_000, 500) { PromptTokens = 50_000, CacheReadTokens = 45_000, CacheWriteTokens = 0, CostUsd = 0.141m, CostReported = true } },
            Turn("Tests"),
        };

        var lines = RunRenderer.SummaryLines(new RunSummary(messages, true, TimeSpan.FromSeconds(89))).Select(Plain).ToList();

        Assert.Equal("✓ Complete  1m 29s · 3 turns · 61k tokens · 90% of prompts from cache · $0.153", lines[1]);
        Assert.Equal("  Planner 1× 10k $0.012   Coder 1× 51k $0.141 reported   Tests 1×", lines[2]);

        var unpriced = RunRenderer.SummaryLines(new RunSummary([messages[1], Turn("Writer", 10, 10)], true, TimeSpan.Zero)).Select(Plain).ToList();
        Assert.Contains("$0.141 (some turns unpriced)", unpriced[1]);
    }

    [Theory]
    [InlineData(999, "999")]
    [InlineData(1_500, "1.5k")]
    [InlineData(46_000, "46k")]
    [InlineData(2_340_000, "2.3M")]
    public void Tokens_are_short(long n, string shown) => Assert.Equal(shown, RunRenderer.Tokens(n));

    [Fact]
    public void Numbers_read_the_same_in_every_culture()
    {
        var was = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try { Assert.Equal(("1.5k", "11.1s"), (RunRenderer.Tokens(1_500), RunRenderer.Duration(TimeSpan.FromSeconds(11.1)))); }
        finally { System.Globalization.CultureInfo.CurrentCulture = was; }
    }
}
