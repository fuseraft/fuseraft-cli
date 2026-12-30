using fuseraft.Cli.Team;

namespace FuseraftCli.Tests;

public sealed class DefaultTeamFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-team-").FullName;
    private string Config(string name) => Path.Combine(_root, ".fuseraft", "config", name);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Touch(string name)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config(name))!);
        File.WriteAllText(Config(name), "team: {}");
    }

    [Fact]
    public void ANewProject_GetsTeamYaml() =>
        Assert.Equal(Config("team.yaml"), DefaultTeamFile.In(_root));

    [Fact]
    public void AProjectFromBefore_KeepsItsOrchestrationYaml()
    {
        Touch("orchestration.yaml");
        Assert.Equal(Config("orchestration.yaml"), DefaultTeamFile.In(_root));
    }

    [Fact]
    public void TeamYaml_WinsOverAnEarlierFile()
    {
        Touch("orchestration.yaml");
        Touch("team.yaml");
        Assert.Equal(Config("team.yaml"), DefaultTeamFile.In(_root));
    }

    [Fact]
    public void AnEarlierJsonFile_IsFound()
    {
        Touch("orchestration.json");
        Assert.Equal(Config("orchestration.json"), DefaultTeamFile.In(_root));
    }
}
