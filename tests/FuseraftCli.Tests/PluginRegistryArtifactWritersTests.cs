using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class PluginRegistryArtifactWritersTests
{
    [Fact]
    public void RegisterArtifact_RecordsItsToolAndFullPath()
    {
        var registry = new PluginRegistry();
        registry.RegisterArtifact("Brief", "state/brief.json", ArtifactFormat.Json, "write_file_brief", "d");

        var writer = Assert.Single(registry.ArtifactWriters, w => w.Plugin == "Brief");
        Assert.Equal("write_file_brief", writer.ToolName);
        Assert.Equal(Path.GetFullPath("state/brief.json"), writer.Path);
    }

    [Fact]
    public void Register_OverAnArtifactName_DropsTheRecord()
    {
        var registry = new PluginRegistry();
        registry.RegisterArtifact("Brief", "state/brief.json", ArtifactFormat.Json, "write_file_brief", "d");
        registry.Register("Brief", () => new object());

        Assert.DoesNotContain(registry.ArtifactWriters, w => w.Plugin == "Brief");
    }

    [Fact]
    public void RegisterDefaults_RecordsEveryArtifactWriter()
    {
        var registry = new PluginRegistry().RegisterDefaults();

        Assert.Contains(registry.ArtifactWriters, w => w.ToolName == "write_file_brief");
        Assert.Contains(registry.ArtifactWriters, w => w.ToolName == "write_file_research_review");
    }
}
