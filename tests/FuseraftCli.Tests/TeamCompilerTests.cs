using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using fuseraft.Cli.Team;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Agents;

namespace fuseraft.Tests;

public class TeamCompilerTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (var f in _files)
            try { File.Delete(f); } catch { /* best effort */ }
    }

    private const string Minimal = """
        Team: T
        Agents:
          Writer:
            Instructions: Write it.
        Flow:
          Start: Writer
          Steps:
            Writer:
              - To: end
        """;

    private const string DevTeam = """
        Team: Dev
        Artifacts:
          brief:
            Path: .fuseraft/artifacts/brief.json
            Shape:
              goal: string
              files_to_change: [string]
              verify_command: string
          testResults:
            Path: .fuseraft/artifacts/test-report.json
        Agents:
          Planner:
            Instructions: Plan.
            Writes: [brief]
          Developer:
            Instructions: Build.
            Tools: [FileSystem, Shell]
            Reads: [brief]
          Tester:
            Instructions: Test.
            Writes: [testResults]
        Flow:
          Start: Planner
          Steps:
            Planner:
              - To: Developer
                Requires: [brief]
            Developer:
              - To: Tester
                Requires:
                  - FilesWritten: brief.files_to_change
                  - CommandSucceeded: brief.verify_command
                    Fallback: build|test
              - To: Planner
                When: the plan is wrong
            Tester:
              - To: end
                Requires:
                  - TestReport: testResults
                OnStuck: Developer
        """;

    private OrchestrationConfig Compile(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"team-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, yaml);
        _files.Add(path);
        return TeamConfigLoader.LoadAndCompile(path);
    }

    private static ContractConfig ContractFor(OrchestrationConfig cfg, string step, int edge)
    {
        var name = cfg.Selection.StateMachine!.States[step].Transitions[edge].Contract;
        return cfg.Contracts!.Single(c => c.Name == name);
    }

    [Fact]
    public void Contracts_AreNamedAfterTheirGates()
    {
        var cfg = Compile(DevTeam);

        Assert.Equal("brief", ContractFor(cfg, "Planner", 0).Name);
        Assert.Equal("filesWritten brief.files_to_change + commandSucceeded brief.verify_command", ContractFor(cfg, "Developer", 0).Name);
    }

    private TeamConfigException Fails(string yaml) => Assert.Throws<TeamConfigException>(() => Compile(yaml));


    [Fact]
    public void McpServerStartupTimeout_OutOfRange_IsALoadError()
    {
        var error = Fails(Minimal + """

            McpServers:
              - Name: docs
                Command: docs-mcp
                StartupTimeoutSeconds: 0
            """);

        Assert.Contains("startupTimeoutSeconds must be", error.Message);
    }

    [Fact]
    public void Minimal_CompilesToStateMachineWithEndState()
    {
        var cfg = Compile(Minimal);

        Assert.Equal("T", cfg.Name);
        Assert.Equal("statemachine", cfg.Selection.Type);
        var sm = cfg.Selection.StateMachine!;
        Assert.Equal("Writer", sm.Initial);
        Assert.True(sm.States["end"].Terminal);
        Assert.Equal("", sm.States["end"].Agent);
        Assert.Equal("end", sm.States["Writer"].Transitions.Single().Signal);
    }

    [Fact]
    public void Minimal_AddsHandoffToolAndRoutes()
    {
        var agent = Compile(Minimal).Agents.Single();

        Assert.Contains("Handoff", agent.Plugins);
        Assert.Equal("end", agent.HandoffRoutes.Single().Name);
        Assert.Contains("finish the run", agent.HandoffRoutes.Single().Description);
    }

    [Fact]
    public void Defaults_FreshIsolationWithOwnHistory()
    {
        var agent = Compile(Minimal).Agents.Single();

        Assert.Equal(AgentIsolation.Fresh, agent.Isolation);
        Assert.Contains(agent.Context!, c => c.Source == "own_history:4");
    }

    [Fact]
    public void Sees_Conversation_MapsToShared()
    {
        var cfg = Compile(Minimal.Replace("Instructions: Write it.", "Instructions: Write it.\n    Sees: conversation"));
        Assert.Equal(AgentIsolation.Shared, cfg.Agents.Single().Isolation);
    }

    [Fact]
    public void AlwaysEnablesStateTracking()
    {
        var cfg = Compile(Minimal);

        Assert.NotNull(cfg.ChangeTracking);
        Assert.NotNull(cfg.EvidenceStore);
        Assert.NotNull(cfg.Events);
        Assert.NotNull(cfg.Checkpoint);
        Assert.Equal(40, cfg.MaxTurns);
    }

    [Fact]
    public void ArtifactRequirement_CompilesToFileExistsAndShape()
    {
        var cfg = Compile(DevTeam);
        var contract = ContractFor(cfg, "Planner", 0);

        Assert.Equal(["FileExists", "Shape"], contract.Requires.Select(p => p.Type));
        Assert.Contains("files_to_change", contract.Requires[1].Shape);
    }

    [Fact]
    public void FieldReferences_ResolveToArtifactPath()
    {
        var cfg = Compile(DevTeam);
        var reqs = ContractFor(cfg, "Developer", 0).Requires;

        var files = reqs.Single(p => p.Type == "FilesWritten");
        Assert.Equal(".fuseraft/artifacts/brief.json", files.Source);
        Assert.Equal("files_to_change", files.Field);

        var cmd = reqs.Single(p => p.Type == "CommandSucceeded");
        Assert.Equal("verify_command", cmd.PatternField);
        Assert.Equal("build|test", cmd.Pattern);
    }

    [Fact]
    public void CommandSucceeded_WithoutArtifactPrefix_IsAPattern()
    {
        var cfg = Compile(DevTeam.Replace("- CommandSucceeded: brief.verify_command\n            Fallback: build|test", "- CommandSucceeded: go test"));
        var cmd = cfg.Contracts!.SelectMany(c => c.Requires).Single(p => p.Type == "CommandSucceeded");

        Assert.Equal("go test", cmd.Pattern);
        Assert.Null(cmd.PatternField);
    }

    [Fact]
    public void TestReport_DefaultsToStrictAndSetsValidationPath()
    {
        var cfg = Compile(DevTeam);
        var report = cfg.Contracts!.SelectMany(c => c.Requires).Single(p => p.Type == "TestReport");

        Assert.True(report.NoFailures);
        Assert.True(report.HasAssertions);
        Assert.Equal(".fuseraft/artifacts/test-report.json", cfg.Validation!.TestReportPath);
        Assert.Equal(".fuseraft/artifacts/brief.json", cfg.Validation.BriefPath);
    }

    [Fact]
    public void OnStuck_BecomesRecoveryAgent()
    {
        var cfg = Compile(DevTeam);
        var t = cfg.Selection.StateMachine!.States["Tester"].Transitions.Single();
        Assert.Equal("Developer", t.RecoveryAgent);
    }

    [Fact]
    public void Reads_BecomeFileContextSources()
    {
        var dev = Compile(DevTeam).Agents.Single(a => a.Name == "Developer");
        Assert.Contains(dev.Context!, c => c.Source == "file:.fuseraft/artifacts/brief.json");
    }

    [Fact]
    public void Prompt_ListsRoutesGatesAndShape()
    {
        var dev = Compile(DevTeam).Agents.Single(a => a.Name == "Developer");
        var planner = Compile(DevTeam).Agents.Single(a => a.Name == "Planner");

        Assert.StartsWith("Build.", dev.Instructions);
        Assert.Contains("`Tester`: hand off to Tester.", dev.Instructions);
        Assert.Contains("every path listed in brief.files_to_change has been written", dev.Instructions);
        Assert.Contains("`Planner`: hand off to Planner when the plan is wrong.", dev.Instructions);
        Assert.Contains("\"files_to_change\"", planner.Instructions);
    }

    [Fact]
    public void Validator_Checks_CompileToValidatorPredicates()
    {
        var cfg = Compile(Minimal.Replace("- To: end", "- To: end\n        Requires: [ReviewJudgement, AnyFileWritten]"));
        var reqs = cfg.Contracts!.Single().Requires;

        Assert.All(reqs, p => Assert.Equal("Validator", p.Type));
        Assert.Equal(["RequireReviewJudgement", "RequireWriteFile"], reqs.Select(p => p.Validator));
    }

    [Fact]
    public void ParallelEdge_CompilesToFanOutWithJoin()
    {
        var cfg = Compile("""
            Team: P
            Agents:
              Lead: { Instructions: Lead }
              A: { Instructions: A }
              B: { Instructions: B }
              Merge: { Instructions: Merge }
            Flow:
              Start: Lead
              Steps:
                Lead:
                  - To: [A, B]
                    Join: Merge
                Merge:
                  - To: end
            """);
        var t = cfg.Selection.StateMachine!.States["Lead"].Transitions.Single();

        Assert.True(t.Parallel);
        Assert.Equal(["A", "B"], t.Targets);
        Assert.Equal("Merge", t.To);
        Assert.Empty(cfg.Selection.StateMachine.States["A"].Transitions);
    }

    private const string FanOut = """
        Team: F
        Artifacts:
          plan: { Path: plan.json, Shape: { items: [string] } }
        Agents:
          Splitter: { Instructions: s, Writes: [plan] }
          Mapper: { Instructions: m }
          Reducer: { Instructions: r }
        Flow:
          Start: Splitter
          Steps:
            Splitter:
              - To: Mapper
                Each: plan.items
                Join: Reducer
            Reducer:
              - To: end
        """;

    [Fact]
    public void EachEdge_CompilesToAFanOverTheList()
    {
        var cfg = Compile(FanOut);
        var t = cfg.Selection.StateMachine!.States["Splitter"].Transitions.Single();

        Assert.True(t.Parallel);
        Assert.Equal(["Mapper"], t.Targets);
        Assert.Equal("Reducer", t.To);
        Assert.Equal(("plan.json", "items", "plan.items", 4), (t.Each!.Path, t.Each.Field, t.Each.Source, t.Each.MaxConcurrency));
        Assert.Contains(ContractFor(cfg, "Splitter", 0).Requires, p => p.Type == "Shape" && p.Shape == """{"items":["any"]}""");
        Assert.Contains(ContractFor(cfg, "Splitter", 0).Requires, p => p.Type == "Shape" && p.Shape!.Contains("string"));
    }

    [Fact]
    public void EachEdge_MaxConcurrency_IsKept() =>
        Assert.Equal(0, Compile(FanOut.Replace("Join: Reducer", "Join: Reducer\n        MaxConcurrency: 0"))
            .Selection.StateMachine!.States["Splitter"].Transitions.Single().Each!.MaxConcurrency);

    [Theory]
    [InlineData("Join: Reducer", "", "needs 'join:'")]
    [InlineData("To: Mapper", "To: [Mapper, Reducer]", "runs one agent once per item")]
    [InlineData("Each: plan.items", "Each: ghost.items", "'ghost' isn't declared under artifacts")]
    [InlineData("Each: plan.items", "Each: plan..items", "isn't a list reference")]
    [InlineData("Each: plan.items", "MaxConcurrency: 2", "maxConcurrency only applies")]
    public void EachEdge_Mistakes_AreRejected(string from, string to, string error) =>
        Assert.Contains(error, Fails(FanOut.Replace(from, to)).Message);

    [Theory]
    [InlineData("magentic", "#a-manager-and-workers")]
    [InlineData("adversarial", "#generate-and-critique")]
    [InlineData("scattergather", "#parallel-experts")]
    [InlineData("mapreduce", "#map-reduce")]
    public void RemovedPattern_PointsToItsStepsRecipe(string pattern, string anchor)
    {
        var message = Fails($"Team: G\nAgents:\n  A: {{ Instructions: a }}\nFlow:\n  Pattern: {pattern}\n").Message;
        Assert.Contains("no longer a pattern", message);
        Assert.Contains(anchor, message);
    }

    [Fact]
    public void KnowledgeWeight_IsRemoved()
    {
        var message = Fails(Minimal.Replace("Instructions: Write it.", "Instructions: Write it.\n    Advanced:\n      KnowledgeWeight: High")).Message;
        Assert.Contains("advanced.knowledgeWeight: the knowledge layer was removed", message);
    }

    [Theory]
    [InlineData("Decision", "reads:")]
    [InlineData("Graph", "search_symbol")]
    public void RemovedKnowledgeTool_SaysWhatToUseInstead(string tool, string instead)
    {
        var message = Fails(Minimal.Replace("Instructions: Write it.", $"Instructions: Write it.\n    Tools: [FileSystem, {tool}]")).Message;
        Assert.Contains($"'{tool}' was removed with the knowledge layer", message);
        Assert.Contains(instead, message);
    }

    [Fact]
    public void AdvancedFields_BindToRuntimeConfig()
    {
        var cfg = Compile(Minimal + """

            Advanced:
              Compaction:
                TriggerTurnCount: 7
            """);
        Assert.Equal(7, cfg.Compaction!.TriggerTurnCount);
    }

    [Fact]
    public void AgentAdvanced_BindsAgentKnobs()
    {
        var cfg = Compile(Minimal.Replace("Instructions: Write it.", "Instructions: Write it.\n    Advanced:\n      MaxInTurnToolPairs: 9"));
        Assert.Equal(9, cfg.Agents.Single().MaxInTurnToolPairs);
    }

    [Fact]
    public void OldFormat_IsRejectedWithMigrateHint() =>
        Assert.Contains("no longer supported", Fails("Orchestration:\n  Name: x\n").Message);

    [Fact]
    public void Version1_Loads() =>
        Assert.Single(Compile("version: 1\n" + Minimal).Agents);

    [Fact]
    public void NewerVersion_IsReportedBeforeItsUnknownFields() =>
        Assert.Contains("team format version 2", Fails("version: 2\nhooks: {}\n" + Minimal).Message);

    [Theory]
    [InlineData("0")]
    [InlineData("one")]
    [InlineData("[1]")]
    public void InvalidVersion_IsRejected(string value) =>
        Assert.Contains("version: expected 1", Fails($"version: {value}\n" + Minimal).Message);

    [Fact]
    public void MissingTeamKey_IsRejected() =>
        Assert.Contains("missing the top-level 'team:'", Fails("Agents: {}\n").Message);

    [Fact]
    public void UnknownTopLevelField_IsRejected() =>
        Assert.Contains("unknown field 'Selection'", Fails(Minimal + "\nSelection: {}\n").Message);

    [Fact]
    public void UnknownAgentField_IsRejected() =>
        Assert.Contains("unknown field 'Plugins'", Fails(Minimal.Replace("Instructions: Write it.", "Instructions: Write it.\n    Plugins: [Shell]")).Message);

    [Fact]
    public void UnknownCheck_IsRejected() =>
        Assert.Contains("'RequireBreif' is neither", Fails(Minimal.Replace("- To: end", "- To: end\n        Requires: [RequireBreif]")).Message);

    [Fact]
    public void UnknownCheck_Misspelt_SuggestsTheCheck() =>
        Assert.Contains("Did you mean 'filesWritten'?", Fails(Minimal.Replace("- To: end", "- To: end\n        Requires: [filesWriten]")).Message);

    [Fact]
    public void UnknownAgentField_Misspelt_SuggestsTheField() =>
        Assert.Contains("Did you mean 'tools'?", Fails(Minimal.Replace("Instructions: Write it.", "Instructions: Write it.\n    Tols: [Shell]")).Message);

    [Fact]
    public void UnknownTopLevelField_Misspelt_SuggestsTheField() =>
        Assert.Contains("Did you mean 'agents'?", Fails(Minimal.Replace("Agents:", "Agnets:")).Message);

    [Fact]
    public void UnknownCheckOption_IsRejected() =>
        Assert.Contains("'Strict' isn't an option of testReport",
            Fails(DevTeam.Replace("- TestReport: testResults", "- TestReport: testResults\n            Strict: true")).Message);

    // dependsOn names the files a passing command depends on: one glob or a list; the team's artifacts go to every gate.
    [Fact]
    public void DependsOn_CompilesOntoTheCommandGates_AndArtifactsAreKnown()
    {
        var cfg = Compile(DevTeam.Replace("- TestReport: testResults", "- TestReport: testResults\n            dependsOn: [\"src/**\", tests/**]"));
        var report = cfg.Contracts!.SelectMany(c => c.Requires).Single(p => p.Type == "TestReport");
        Assert.Equal(["src/**", "tests/**"], report.DependsOn);
        Assert.Contains(cfg.Validation!.ArtifactPaths, p => p.EndsWith("brief.json", StringComparison.Ordinal));

        var one = Compile(Minimal.Replace("- To: end", "- To: end\n        Requires:\n          - commandSucceeded: make test\n            dependsOn: src/**"));
        Assert.Equal(["src/**"], one.Contracts!.Single().Requires.Single().DependsOn);
        Assert.Null(Compile(Minimal.Replace("- To: end", "- To: end\n        Requires: [{ commandSucceeded: make test }]"))
            .Contracts!.Single().Requires.Single().DependsOn);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[src/**, 3]")]
    [InlineData("{ a: b }")]
    public void DependsOn_ThatIsNotGlobs_IsRejected(string value) =>
        Assert.Contains("dependsOn is a glob or a list of globs",
            Fails(Minimal.Replace("- To: end", $"- To: end\n        Requires:\n          - commandSucceeded: make test\n            dependsOn: {value}")).Message);

    [Fact]
    public void FieldReference_ToUndeclaredArtifact_IsRejected() =>
        Assert.Contains("doesn't name a declared artifact",
            Fails(DevTeam.Replace("FilesWritten: brief.files_to_change", "FilesWritten: plan.files")).Message);

    [Fact]
    public void UnknownEdgeTarget_IsRejected() =>
        Assert.Contains("to 'Ghost' isn't declared", Fails(Minimal.Replace("- To: end", "- To: Ghost")).Message);

    [Fact]
    public void TargetWithoutStep_IsRejected() =>
        Assert.Contains("has no entry under flow.steps", Fails("""
            Team: T
            Agents:
              A: { Instructions: a }
              B: { Instructions: b }
            Flow:
              Start: A
              Steps:
                A:
                  - To: B
                  - To: end
            """).Message);

    [Fact]
    public void FlowWithoutEnd_IsRejected() =>
        Assert.Contains("no edge goes to 'end'", Fails(Minimal.Replace("- To: end", "- To: Writer")).Message);

    [Fact]
    public void DuplicateEdgeName_IsRejected() =>
        Assert.Contains("already has an edge named 'end'", Fails(Minimal.Replace("- To: end", "- To: end\n      - To: end")).Message);

    [Fact]
    public void ParallelEdgeWithoutJoin_IsRejected() =>
        Assert.Contains("needs 'join:'", Fails("""
            Team: T
            Agents:
              A: { Instructions: a }
              B: { Instructions: b }
            Flow:
              Start: A
              Steps:
                A:
                  - To: [A, B]
                  - To: end
            """).Message);

    [Fact]
    public void ReadsUndeclaredArtifact_IsRejected() =>
        Assert.Contains("'plan' in reads/writes isn't declared", Fails(Minimal.Replace("Instructions: Write it.", "Instructions: Write it.\n    Reads: [plan]")).Message);

    [Fact]
    public void Model_PlainIdAlongsideAliases_IsAccepted()
    {
        var cfg = Compile(Minimal.Replace("Team: T", "Team: T\nModels:\n  fast: { ModelId: gpt-5 }").Replace("Instructions: Write it.", "Instructions: Write it.\n    Model: claude-sonnet-4-6"));
        Assert.Equal("claude-sonnet-4-6", cfg.Agents.Single().Model.ModelId);
    }

    [Fact]
    public void AdvancedOwnedField_IsRejected() =>
        Assert.Contains("isn't an advanced field", Fails(Minimal + "\nAdvanced:\n  Contracts: []\n").Message);

    [Fact]
    public void AgentAdvancedOwnedField_PointsToAgentField() =>
        Assert.Contains("set it on the agent itself", Fails(Minimal.Replace("Instructions: Write it.", "Instructions: Write it.\n    Advanced:\n      Plugins: [Shell]")).Message);

    [Fact]
    public void ArtifactNamedLikeCheck_IsRejected() =>
        Assert.Contains("is also a check name", Fails(Minimal.Replace("Team: T", "Team: T\nArtifacts:\n  TestReport: { Path: r.json }")).Message);

    [Fact]
    public void RelatedTestsPass_WithoutTestSelector_IsRejected() =>
        Assert.Contains("needs advanced.testSelector", Fails(Minimal.Replace("- To: end", "- To: end\n        Requires: [RelatedTestsPass]")).Message);

    [Fact]
    public void MalformedShape_IsRejected() =>
        Assert.Contains("unknown type 'strng'", Fails(Minimal.Replace("Team: T", "Team: T\nArtifacts:\n  a: { Path: a.json, Shape: { x: strng } }")).Message);

    private string AgentMarkdown(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"agent-{Guid.NewGuid():N}.md");
        File.WriteAllText(path, content);
        _files.Add(path);
        return path;
    }

    private string WithMarkdownAgent(string content) =>
        Minimal.Replace("  Writer:\n    Instructions: Write it.", $"  Writer: {AgentMarkdown(content)}");

    [Fact]
    public void MarkdownAgent_FrontmatterIsFields_BodyIsInstructions()
    {
        var agent = Compile(WithMarkdownAgent("---\nrole: From file\ntools: [Shell]\n---\nWrite it from the file.\n")).Agents.Single();

        Assert.Equal("From file", agent.Description);
        Assert.StartsWith("Write it from the file.", agent.Instructions);
        Assert.Contains("Shell", agent.Plugins);
    }

    [Fact]
    public void MarkdownAgent_RelativePath_ResolvesFromTeamFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"team-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "agents"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "agents", "writer.md"), "---\nrole: Writes\n---\nWrite it.\n");
            var team = Path.Combine(dir, "team.yaml");
            File.WriteAllText(team, Minimal.Replace("  Writer:\n    Instructions: Write it.", "  Writer: agents/writer.md"));

            Assert.Equal("Writes", TeamConfigLoader.LoadAndCompile(team).Agents.Single().Description);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void MarkdownAgent_UnknownField_IsRejectedNamingTheFile()
    {
        var ex = Fails(WithMarkdownAgent("---\nrole: R\ncolour: blue\n---\nWrite it.\n"));
        Assert.Contains("unknown field 'colour'", ex.Message);
        Assert.Contains(".md)", ex.Message);
    }

    [Fact]
    public void MarkdownAgent_InstructionsInFrontmatter_IsRejected() =>
        Assert.Contains("the markdown body is the instructions", Fails(WithMarkdownAgent("---\ninstructions: x\n---\nWrite it.\n")).Message);

    [Fact]
    public void MarkdownAgent_WithoutFrontmatter_IsRejected() =>
        Assert.Contains("must start with a '---'", Fails(WithMarkdownAgent("Write it.\n")).Message);

    [Fact]
    public void MarkdownAgent_EmptyBody_NeedsInstructions() =>
        Assert.Contains("instructions: required", Fails(WithMarkdownAgent("---\nrole: R\n---\n")).Message);

    [Fact]
    public void MarkdownAgent_Missing_IsRejected() =>
        Assert.Contains("not found", Fails(Minimal.Replace("  Writer:\n    Instructions: Write it.", "  Writer: nowhere/writer.md")).Message);

    [Fact]
    public void AgentStringThatIsntMarkdown_IsRejected() =>
        Assert.Contains("isn't a markdown file", Fails(Minimal.Replace("  Writer:\n    Instructions: Write it.", "  Writer: agents/writer.yaml")).Message);

    [Fact]
    public void AgentFile_PointsToMigrate() =>
        Assert.Contains("agent files are now markdown", Fails(Minimal.Replace("    Instructions: Write it.", "    agentFile: agents/w.yaml\n    Instructions: Write it.")).Message);

    [Fact]
    public void RemoteAgent_IsToldToWriteTheRouteName()
    {
        var cfg = Compile(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    RemoteAgent: { Url: \"https://remote.example\" }"));
        var agent = cfg.Agents.Single();

        Assert.DoesNotContain("Handoff", agent.Plugins);
        Assert.Contains("route names on its own line", agent.Instructions);
        Assert.DoesNotContain("`handoff`", agent.Instructions);
    }

    [Fact]
    public void RemoteAgent_WithLocalOnlyFields_IsRejected() =>
        Assert.Contains("a remoteAgent runs on its own server",
            Fails(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    Tools: [Shell]\n    RemoteAgent: { Url: \"https://remote.example\" }")).Message);

    [Fact]
    public void RemoteAgent_AllowedHostWithAScheme_IsRejected() =>
        Assert.Contains("'https://api.example' isn't a host name",
            Fails(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    RemoteAgent: { Url: \"https://remote.example\", AllowedHosts: [\"https://api.example\"] }")).Message);

    [Fact]
    public void RemoteAgent_AllowedHosts_AreCompiled()
    {
        var cfg = Compile(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    RemoteAgent: { Url: \"https://remote.example\", AllowedHosts: [\"api.example:8443\"] }"));
        Assert.Equal(["api.example:8443"], cfg.Agents.Single(a => a.RemoteAgent is not null).RemoteAgent!.AllowedHosts);
    }

    [Fact]
    public void AcpAgent_IsCompiled_ToldToWriteTheRouteName_AndKeepsOnlyTheToolsItIsLent()
    {
        var cfg = Compile(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    Tools: [FileSystem]\n    AcpAgent: { Command: claude-agent-acp, Args: [\"--x\"], TimeoutSeconds: 600 }"));
        var agent = cfg.Agents.Single();

        Assert.Equal("claude-agent-acp", agent.AcpAgent!.Command);
        Assert.Equal(["--x"], agent.AcpAgent.Args);
        Assert.Equal(600, agent.AcpAgent.TimeoutSeconds);
        Assert.Equal(["FileSystem"], agent.Plugins);
        Assert.Contains("route names on its own line", agent.Instructions);
    }

    [Fact]
    public void AcpAgent_WithAModel_IsRejected() =>
        Assert.Contains("an acpAgent runs its own model",
            Fails(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    Model: fast\n    AcpAgent: { Command: x }")).Message);

    [Fact]
    public void AcpAgent_LentAToolItCantUse_IsRejected() =>
        Assert.Contains("'Git' can't be lent to an acpAgent",
            Fails(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    Tools: [Git]\n    AcpAgent: { Command: x }")).Message);

    [Fact]
    public void AcpAgent_WithoutACommand_IsRejected() =>
        Assert.Contains("acpAgent.command: required",
            Fails(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    AcpAgent: { Args: [a] }")).Message);

    [Fact]
    public void AcpAgent_CarriesTheArtifactPathsItWrites_ForItsSandbox_AndIsToldAboutTheSandbox()
    {
        var team = DevTeam.Replace("    Instructions: Plan.\n    Writes: [brief]", "    Instructions: Plan.\n    Writes: [brief]\n    AcpAgent: { Command: x }");
        var cfg  = Compile(team);
        var planner = cfg.Agents.Single(a => a.Name == "Planner");

        Assert.Equal([".fuseraft/artifacts/brief.json"], planner.ArtifactWrites);
        Assert.Empty(cfg.Agents.Single(a => a.Name == "Developer").ArtifactWrites);
        Assert.Contains("### Sandbox", planner.Instructions);
        Assert.Contains("you write this file", planner.Instructions);
        Assert.DoesNotContain("write_file", planner.Instructions);
        Assert.DoesNotContain("### Sandbox", Compile(team.Replace("AcpAgent: { Command: x }", "AcpAgent: { Command: x, Sandbox: none }"))
            .Agents.Single(a => a.Name == "Planner").Instructions);
    }

    [Fact]
    public void AcpAgent_WithAnUnknownSandbox_IsRejected() =>
        Assert.Contains("acpAgent.sandbox: 'docker' isn't one of os or none",
            Fails(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    AcpAgent: { Command: x, Sandbox: docker }")).Message);

    [Fact]
    public void AcpAgent_AndRemoteAgentTogether_AreRejected() =>
        Assert.Contains("either a remoteAgent or an acpAgent",
            Fails(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n    AcpAgent: { Command: x }\n    RemoteAgent: { Url: \"https://remote.example\" }")).Message);

    private const string WithCheck = """
        Team: T
        Agents:
          Writer:
            Instructions: Write it.
          Tests:
            Role: Runs the tests.
            Check: { Run: "dotnet test", TimeoutSeconds: 900 }
        Flow:
          Start: Writer
          Steps:
            Writer:
              - To: Tests
            Tests:
              - To: end
                When: passed
              - To: Writer
                When: failed
        """;

    [Fact]
    public void Check_IsCompiled_WithTheRouteForEachOutcome_AndNoModelOrTools()
    {
        var check = Compile(WithCheck).Agents.Single(a => a.Name == "Tests");

        Assert.Equal("dotnet test", check.Check!.Config.Run);
        Assert.Equal(900, check.Check.Config.TimeoutSeconds);
        Assert.Equal("end", check.Check.PassRoute);
        Assert.Equal("Writer", check.Check.FailRoute);
        Assert.Empty(check.Plugins);
    }

    [Fact]
    public void Check_WithoutAFailedEdge_IsRejected() =>
        Assert.Contains("needs an edge with when: passed and one with when: failed",
            Fails(WithCheck.Replace("\n      - To: Writer\n        When: failed", "")).Message);

    [Fact]
    public void Check_EdgeWithAnyOtherWhen_IsRejected() =>
        Assert.Contains("when is 'passed' (exit 0) or 'failed'", Fails(WithCheck.Replace("When: failed", "When: the tests fail")).Message);

    [Fact]
    public void Check_TwoEdgesForOneOutcome_AreRejected() =>
        Assert.Contains("already has an edge for when: passed", Fails(WithCheck.Replace("When: failed", "When: passed")).Message);

    [Fact]
    public void Check_WithInstructions_IsRejected() =>
        Assert.Contains("a check runs a command instead of a model",
            Fails(WithCheck.Replace("    Role: Runs the tests.", "    Role: Runs the tests.\n    Instructions: Run them.")).Message);

    [Fact]
    public void Check_WithoutACommand_IsRejected() =>
        Assert.Contains("check.run: required", Fails(WithCheck.Replace("Run: \"dotnet test\", ", "")).Message);

    [Fact]
    public void Check_NotInTheFlow_IsRejected() =>
        Assert.Contains("a check runs as a step",
            Fails(Minimal.Replace("    Instructions: Write it.", "    Instructions: Write it.\n  Tests:\n    Check: { Run: ls }")).Message);

    [Fact]
    public void ModelFields_AcceptAnAlias()
    {
        var cfg = Compile(Minimal + "\nAdvanced:\n  Compaction:\n    Model: fast\n");
        Assert.Equal("fast", cfg.Compaction!.Model!.ModelId);
    }

    [Fact]
    public void ParallelMerge_RankedWithoutAgent_IsRejected() =>
        Assert.Contains("strategy Ranked needs agent", Fails("""
            Team: P
            Agents:
              Lead: { Instructions: Lead }
              A: { Instructions: A }
              B: { Instructions: B }
              Join: { Instructions: Join }
            Flow:
              Start: Lead
              Steps:
                Lead:
                  - To: [A, B]
                    Join: Join
                    Merge: { Strategy: Ranked }
                Join:
                  - To: end
            """).Message);

    [Fact]
    public void ParallelMerge_UnknownStrategy_IsRejected() =>
        Assert.Contains("merge", Fails("""
            Team: P
            Agents:
              Lead: { Instructions: Lead }
              A: { Instructions: A }
              B: { Instructions: B }
              Join: { Instructions: Join }
            Flow:
              Start: Lead
              Steps:
                Lead:
                  - To: [A, B]
                    Join: Join
                    Merge: { Strategy: Benchmark }
                Join:
                  - To: end
            """).Message);

    [Fact]
    public void Approve_CompilesOntoTheTransition_AndIsInThePrompt()
    {
        var cfg = Compile(Minimal.Replace("- To: end", "- To: end\n        Approve: true"));

        Assert.True(cfg.Selection.StateMachine!.States["Writer"].Transitions[0].RequireHumanApproval);
        Assert.Contains("A person approves this handoff", cfg.Agents.Single().Instructions);
    }

    [Fact]
    public void Approve_DefaultsToFalse() =>
        Assert.False(Compile(Minimal).Selection.StateMachine!.States["Writer"].Transitions[0].RequireHumanApproval);

    [Fact]
    public void Approve_MustBeABool() =>
        Assert.Contains("approve: expected true or false", Fails(Minimal.Replace("- To: end", "- To: end\n        Approve: maybe")).Message);

    [Fact]
    public void FunctionChoiceNone_OnAStep_IsAnError() =>
        Assert.Contains("agents.Writer.advanced.functionChoice: 'none' stops Writer from calling handoff",
            Fails(MinimalCamel.Replace("functionChoice: required", "functionChoice: none")).Message);

    private const string MinimalCamel = """
        team: T
        agents:
          Writer:
            instructions: Write it.
            advanced: { functionChoice: required }
        flow:
          start: Writer
          steps:
            Writer:
              - to: end
                requires: [anyFileWritten]
        limits:
          maxTurns: 7
        """;

    [Fact]
    public void CamelCaseKeys_CompileLikePascalCase()
    {
        var camel  = Compile(MinimalCamel);
        var pascal = Compile(MinimalCamel
            .Replace("team:", "Team:").Replace("agents:", "Agents:").Replace("instructions:", "Instructions:")
            .Replace("advanced: { functionChoice:", "Advanced: { FunctionChoice:").Replace("flow:", "Flow:")
            .Replace("start:", "Start:").Replace("steps:", "Steps:").Replace("- to:", "- To:")
            .Replace("requires: [anyFileWritten]", "Requires: [AnyFileWritten]").Replace("limits:", "Limits:").Replace("maxTurns:", "MaxTurns:"));

        Assert.Equal(7, camel.MaxTurns);
        Assert.Equal("required", camel.Agents.Single().FunctionChoice);
        Assert.Equal(pascal.Contracts!.Single().Name, camel.Contracts!.Single().Name);
        Assert.Equal("anyFileWritten", camel.Contracts!.Single().Name);
    }

    [Fact]
    public void SameTopLevelKeyInTwoCases_IsRejected() =>
        Assert.Contains("'limits' and 'Limits' are the same field", Fails(MinimalCamel + "\nLimits:\n  MaxTurns: 3\n").Message);

    [Fact]
    public void SameNestedKeyInTwoCases_IsRejected() =>
        Assert.Contains("limits: 'maxTurns' and 'MaxTurns'", Fails(MinimalCamel.Replace("  maxTurns: 7", "  maxTurns: 7\n  MaxTurns: 3")).Message);

    [Fact]
    public void SameEdgeKeyInTwoCases_IsRejected() =>
        Assert.Contains("flow.steps.Writer[0]: 'to' and 'To'", Fails(MinimalCamel.Replace("      - to: end", "      - to: end\n        To: end")).Message);

    [Fact]
    public void MarkdownAgent_FieldWrittenTwiceInDifferentCases_IsRejected() =>
        Assert.Contains("'role' and 'Role'", Fails(WithMarkdownAgent("---\nrole: a\nRole: b\n---\nWrite it.\n")).Message);

    [Fact]
    public void ArtifactNamedLikeACheckInAnyCase_IsRejected() =>
        Assert.Contains("is also a check name", Fails(MinimalCamel.Replace("team: T", "team: T\nartifacts:\n  testReport: { path: r.json }")).Message);

    [Fact]
    public void Model_headers_compile_and_a_reserved_one_is_a_load_error()
    {
        var cfg = Compile("""
            team: H
            models:
              gw: { modelId: m, endpoint: "https://gw.example/v1", headers: { x-litellm-tags: "team-a,cli" } }
            agents:
              A: { instructions: A, model: gw }
            flow:
              start: A
              steps:
                A:
                  - to: end
            """);
        Assert.Equal("team-a,cli", cfg.Models["gw"].Headers!["x-litellm-tags"]);

        var error = Fails("""
            team: H
            agents:
              A:
                instructions: A
                model: { modelId: m, headers: { Authorization: "Bearer x" } }
            flow:
              start: A
              steps:
                A:
                  - to: end
            """);
        Assert.Contains("agents.A.model.headers", error.Message);
    }
}
