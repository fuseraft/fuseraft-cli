using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplOutputStylesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fuseraft-styles-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void BuiltIns_AreListed_AndFilesAddTheirOwn()
    {
        File.WriteAllText(Path.Combine(_dir, "pirate.md"), "---\ndescription: Talks like a pirate\n---\nAnswer like a pirate.");
        File.WriteAllText(Path.Combine(_dir, "concise.md"), "Should not replace the built-in.");
        File.WriteAllText(Path.Combine(_dir, "Bad Name.md"), "skipped");
        File.WriteAllText(Path.Combine(_dir, "empty.md"), "---\ndescription: x\n---\n");

        var styles = ReplOutputStyles.All(_dir, [_dir]);

        Assert.Equal(["default", "concise", "explanatory", "learning", "pirate"], styles.Select(s => s.Name));
        Assert.Equal("Talks like a pirate", styles[^1].Description);
        Assert.Equal("built-in", styles.Single(s => s.Name == "concise").Source);
    }

    [Fact]
    public void Apply_ReplacesTheBlock_AndDefaultRemovesIt()
    {
        var prompt = "You are fuseraft.";
        var concise = ReplOutputStyles.Find(_dir, "concise", [_dir]);
        var learning = ReplOutputStyles.Find(_dir, "LEARNING", [_dir]);

        var withConcise = ReplOutputStyles.Apply(prompt, concise);
        Assert.Equal("concise", ReplOutputStyles.Current(withConcise));

        var withLearning = ReplOutputStyles.Apply(withConcise, learning);
        Assert.Equal("learning", ReplOutputStyles.Current(withLearning));
        Assert.DoesNotContain("Keep replies short", withLearning);
        Assert.StartsWith(prompt, withLearning);

        var back = ReplOutputStyles.Apply(withLearning, ReplOutputStyles.Find(_dir, "default", [_dir]));
        Assert.Equal(prompt, back);
        Assert.Equal("default", ReplOutputStyles.Current(back));
    }

    [Fact]
    public void UnknownOrBlankName_FindsNothing()
    {
        Assert.Null(ReplOutputStyles.Find(_dir, "nope", [_dir]));
        Assert.Null(ReplOutputStyles.Find(_dir, "  ", [_dir]));
    }
}
