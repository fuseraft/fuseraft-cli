using fuseraft.Cli.Diagram;
using fuseraft.Cli.Team;

namespace FuseraftCli.Tests;

public sealed class WorkflowDiagramGeneratorTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (var f in _files) try { File.Delete(f); } catch { }
    }

    private string Mermaid(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"team-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, yaml);
        _files.Add(path);
        return WorkflowDiagramGenerator.ToMermaid(TeamConfigLoader.LoadAndCompile(path));
    }

    [Fact]
    public void ParallelEdge_DrawsEachBranchAndTheJoin()
    {
        var mermaid = Mermaid("""
            team: P
            agents:
              Lead: { instructions: l }
              A: { instructions: a }
              B: { instructions: b }
              Join: { instructions: j }
            flow:
              start: Lead
              steps:
                Lead: [{ to: [A, B], join: Join }]
                Join: [{ to: end }]
            """);

        Assert.Contains("Lead -->|\"A+B\"| A", mermaid);
        Assert.Contains("B -.-> Join", mermaid);
    }

    [Fact]
    public void EachEdge_IsLabelledWithItsList()
    {
        var mermaid = Mermaid("""
            team: F
            artifacts:
              plan: { path: plan.json }
            agents:
              Splitter: { instructions: s }
              Mapper: { instructions: m }
              Reducer: { instructions: r }
            flow:
              start: Splitter
              steps:
                Splitter: [{ to: Mapper, each: plan.items, join: Reducer }]
                Reducer: [{ to: end }]
            """);

        Assert.Contains("Splitter -->|\"each plan.items", mermaid);
        Assert.Contains("Mapper -.-> Reducer", mermaid);
    }
}
