using fuseraft.Cli.Team;

namespace FuseraftCli.Tests;

public sealed class TeamLintTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (var f in _files)
            try { File.Delete(f); } catch { /* best effort */ }
    }

    private const string Team = """
        team: T
        agents:
          Writer:
            instructions: |
              When done, call handoff(route_keyword: "Reviewer").
          Reviewer:
            instructions: |
              Call handoff(route_keyword: "end") or handoff(route_keyword: "Writer").
        flow:
          start: Writer
          steps:
            Writer:
              - to: Reviewer
            Reviewer:
              - to: end
              - to: Writer
        """;

    [Fact]
    public void RoutesThatExist_AreFine() =>
        Assert.Empty(TeamLint.MissingRoutes(TeamPromptTests.Compile(Team, _files)));

    [Fact]
    public void ARouteTheAgentDoesNotHave_IsNamed()
    {
        var warning = Assert.Single(TeamLint.MissingRoutes(TeamPromptTests.Compile(Team.Replace("\"Reviewer\").", "\"Tester\")."), _files)));
        Assert.Contains("'Writer'", warning);
        Assert.Contains("\"Tester\"", warning);
        Assert.Contains("its routes are: Reviewer", warning);
    }
}
