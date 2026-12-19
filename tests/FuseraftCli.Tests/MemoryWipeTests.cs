using fuseraft.Cli.Commands.Memory;

namespace FuseraftCli.Tests;

public sealed class MemoryWipeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fuseraft-wipe-");

    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public void KnowledgeToWipe_KeepsObjectives_ThatOnlyAHomeFolderProjectPutsThere()
    {
        var knowledge = Path.Combine(_dir.FullName, "knowledge");
        Directory.CreateDirectory(Path.Combine(knowledge, "objectives"));
        Directory.CreateDirectory(Path.Combine(knowledge, "repository"));
        File.WriteAllText(Path.Combine(knowledge, "index.json"), "{}");

        var (dirs, files) = MemoryWipe.KnowledgeToWipe(knowledge);

        Assert.Equal([Path.Combine(knowledge, "repository")], dirs);
        Assert.Equal([Path.Combine(knowledge, "index.json")], files);
        Assert.Equal(([], []), MemoryWipe.KnowledgeToWipe(Path.Combine(_dir.FullName, "missing")));
    }
}
