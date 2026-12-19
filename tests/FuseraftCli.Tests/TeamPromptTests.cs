using fuseraft.Cli.Team;
using fuseraft.Core.Models;

namespace FuseraftCli.Tests;

/// <summary>
/// A gate that parses what the agent writes tells the agent its exact format, so a hand-written team
/// passes it as reliably as a template that spelled the format out.
/// </summary>
public sealed class TeamPromptTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (var f in _files)
            try { File.Delete(f); } catch { /* best effort */ }
    }

    internal static OrchestrationConfig Compile(string yaml, List<string> files)
    {
        var path = Path.Combine(Path.GetTempPath(), $"team-prompt-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, yaml);
        files.Add(path);
        return TeamConfigLoader.LoadAndCompile(path);
    }

    private const string Team = """
        team: T
        artifacts:
          brief: { path: brief.json }
          results: { path: results.json }
        agents:
          Tester: { instructions: Test it. }
          Reviewer: { instructions: Review it. }
        flow:
          start: Tester
          steps:
            Tester:
              - to: Reviewer
                requires: [ { testReport: results } ]
            Reviewer:
              - to: end
                requires: [ { reviewJudgement: brief } ]
              - to: Tester
                when: tests are missing
        """;

    private string Instructions(string yaml, string agent) =>
        Compile(yaml, _files).Agents.Single(a => a.Name == agent).Instructions;

    [Fact]
    public void ReviewJudgement_GivesTheExactJsonShape()
    {
        var reviewer = Instructions(Team, "Reviewer");
        Assert.Contains("### What the checks need", reviewer);
        Assert.Contains("{\"review\": [{\"criterion\"", reviewer);
        Assert.Contains("one entry per acceptance criterion", reviewer);
        Assert.Contains("shell_run that succeeded since you took over", reviewer);
        Assert.Contains("handoff's `report` argument", reviewer);
    }

    [Fact]
    public void TestReport_SaysToCopyCommandsVerbatim()
    {
        var tester = Instructions(Team, "Tester");
        Assert.Contains("Commands in `results`", tester);
        Assert.Contains("copied verbatim", tester);
        Assert.DoesNotContain("{\"review\"", tester);
    }

    [Fact]
    public void TestReportWithoutHasAssertions_HasNoCommandGuidance() =>
        Assert.DoesNotContain("What the checks need",
            Instructions(Team.Replace("{ testReport: results }", "{ testReport: results, hasAssertions: false }"), "Tester"));

    [Fact]
    public void GatesWithoutAFormat_AddNoGuidanceSection() =>
        Assert.DoesNotContain("What the checks need",
            Instructions(Team.Replace("{ reviewJudgement: brief }", "{ fileExists: brief.json }"), "Reviewer"));

    [Fact]
    public void TheSameGuidanceOnTwoRoutes_IsGivenOnce()
    {
        var yaml = Team.Replace("""
                  - to: Tester
                    when: tests are missing
            """, """
                  - to: Tester
                    when: tests are missing
                    requires: [ reviewJudgement ]
            """);
        var reviewer = Instructions(yaml, "Reviewer");
        Assert.Equal(1, reviewer.Split("Your review verdict:").Length - 1);
    }
}
