using fuseraft.Cli.Tui;

namespace FuseraftCli.Tests;

public sealed class FileIndexTests
{
    static readonly string[] Files = ["README.md", "src/Cli/Tui.cs", "src/Core/Agent.cs", "src/main.py"];

    [Fact]
    public void Complete_offers_the_next_level_down_first() =>
        Assert.Equal(["README.md", "src/"], FileIndex.Complete(Files, ""));

    [Fact]
    public void Complete_then_files_anywhere_whose_name_starts_with_it() =>
        Assert.Equal(["src/Cli/Tui.cs"], FileIndex.Complete(Files, "tui"));

    [Fact]
    public void Complete_leaves_out_what_is_already_typed() =>
        Assert.Empty(FileIndex.Complete(Files, "README.md"));

    // Tab on a whole path used to offer every other file with the same name (each skill's SKILL.md) and swap to one.
    [Fact]
    public void Complete_offers_nothing_once_a_whole_file_is_typed() =>
        Assert.Empty(FileIndex.Complete(["a/SKILL.md", "b/SKILL.md", "c/SKILL.md"], "b/SKILL.md"));

    [Theory]
    [InlineData("__pycache__/invoice.cpython-313.pyc", true)]
    [InlineData("src/node_modules/x/index.js", true)]
    [InlineData(".venv/lib/site.py", true)]
    [InlineData("src/pycache_notes.md", false)]
    [InlineData("__pycache__", false)]
    public void InGeneratedDir_LooksAtFoldersOnly(string path, bool generated) =>
        Assert.Equal(generated, FileIndex.InGeneratedDir(path));

    [Fact]
    public async Task The_index_offers_tracked_files_but_not_untracked_generated_ones()
    {
        var root = Directory.CreateTempSubdirectory("fuseraft-index-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "__pycache__"));
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            File.WriteAllText(Path.Combine(root, "app.py"), "");
            File.WriteAllText(Path.Combine(root, "__pycache__", "app.cpython-313.pyc"), "");
            File.WriteAllText(Path.Combine(root, "bin", "tool.sh"), "");
            Git(root, "init", "-q");
            Git(root, "add", "bin/tool.sh");
            var index = new FileIndex(root, _ => false).Warm();
            for (var i = 0; i < 200 && index.Complete("").Count == 0; i++)
                await Task.Delay(20);

            Assert.Equal(["app.py", "bin/"], index.Complete(""));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    static void Git(string root, params string[] args)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", args) { WorkingDirectory = root, RedirectStandardError = true })!;
        p.WaitForExit();
    }

    [Fact]
    public async Task The_index_leaves_out_denied_files()
    {
        var root = Directory.CreateTempSubdirectory("fuseraft-index-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, ".env"), "SECRET=1");
            File.WriteAllText(Path.Combine(root, "app.py"), "");
            var index = new FileIndex(root, path => path == ".env").Warm();
            for (var i = 0; i < 100 && index.Complete("").Count == 0; i++)
                await Task.Delay(20);

            Assert.Equal(["app.py"], index.Complete(""));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
