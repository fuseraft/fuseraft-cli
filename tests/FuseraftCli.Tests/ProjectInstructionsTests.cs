using fuseraft.Cli.Commands;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class ProjectInstructionsTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");
    private string Home => Path.Combine(_root, "home");
    private string Repo => Path.Combine(_root, "repo");
    private string Sub => Path.Combine(Repo, "src", "api");

    public ProjectInstructionsTests()
    {
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Sub);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static void Write(string folder, string name, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, name))!);
        File.WriteAllText(Path.Combine(folder, name), text);
    }

    [Fact]
    public void OutsideARepository_ReadsOnlyTheLaunchFolder_AsBefore()
    {
        Write(Repo, "AGENTS.md", "root rules");
        Write(Sub, "AGENTS.md", "api rules");

        Assert.Equal("# Project instructions (from AGENTS.md)\n\napi rules", ProjectInstructions.Block(Sub, null));
    }

    [Fact]
    public void InARepository_ReadsEachFolderFromTheRootDown()
    {
        Directory.CreateDirectory(Path.Combine(Repo, ".git"));
        Write(Repo, "AGENTS.md", "root rules");
        Write(Sub, "AGENTS.md", "api rules");

        var block = ProjectInstructions.Block(Sub, null)!;

        Assert.Contains("(from AGENTS.md, src/api/AGENTS.md)", block);
        Assert.True(block.IndexOf("root rules", StringComparison.Ordinal) < block.IndexOf("api rules", StringComparison.Ordinal));
    }

    [Fact]
    public void FileNames_FirstFoundWinsInEachFolder()
    {
        File.WriteAllText(Path.Combine(Repo, ".git"), "gitdir: elsewhere");
        Write(Repo, "CLAUDE.md", "claude rules");
        Write(Sub, "AGENTS.md", "agents rules");
        Write(Sub, "CLAUDE.md", "ignored");

        var files = ProjectInstructions.Files(Sub, new InstructionsConfig { FileNames = ["AGENTS.md", "CLAUDE.md"] });

        Assert.Equal([Path.Combine(Repo, "CLAUDE.md"), Path.Combine(Sub, "AGENTS.md")], files);
    }

    [Fact]
    public void NamesThatLeaveTheFolder_AreNeverRead_EvenIfSaved()
    {
        Write(Repo, "secret.md", "nope");
        Write(Sub, ".env", "KEY=nope");

        Assert.Null(ProjectInstructions.Block(Sub, new InstructionsConfig { FileNames = ["../../secret.md", ".env", "/etc/hostname.md"] }));
    }

    [Fact]
    public void MaxBytes_CutsAtALine_AndSaysSo()
    {
        Write(Sub, "AGENTS.md", string.Join("\n", Enumerable.Range(1, 400).Select(i => $"rule {i:000} keep it short")));

        var block = ProjectInstructions.Block(Sub, new InstructionsConfig { MaxBytes = 1024 })!;

        Assert.Contains("rule 001", block);
        Assert.DoesNotContain("rule 400", block);
        Assert.Contains("instructions.maxBytes", block);
    }

    [Fact]
    public void YourOwnInstructions_ComeFirst_FromTheFileAndTheSetting()
    {
        Write(Home, "AGENTS.md", "personal rules");
        Write(Sub, "AGENTS.md", "project rules");

        var block = ProjectInstructions.Block(Sub, new InstructionsConfig { Text = "Use British spelling." })!;

        Assert.StartsWith("# Your user's instructions", block);
        Assert.Contains("personal rules", block);
        Assert.Contains("Use British spelling.", block);
        Assert.True(block.IndexOf("Use British", StringComparison.Ordinal) < block.IndexOf("# Project instructions", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".env", "isn't a markdown file")]
    [InlineData("../notes.md", "inside each folder")]
    [InlineData("~/notes.md", "inside each folder")]
    public void Setting_RefusesNamesThatArentSafe(string name, string problem) =>
        Assert.Contains(problem, SettingsSetCommand.Apply(new UserConfig(), "instructions.fileNames", $"AGENTS.md,{name}"));

    [Fact]
    public void Setting_TheDefaultAlone_LeavesNothingSaved()
    {
        var config = new UserConfig();
        Assert.Null(SettingsSetCommand.Apply(config, "instructions.fileNames", "AGENTS.md,.github/copilot-instructions.md"));
        Assert.Equal(["AGENTS.md", ".github/copilot-instructions.md"], config.Instructions!.FileNames);

        SettingsSetCommand.Apply(config, "instructions.fileNames", "AGENTS.md");

        Assert.Null(config.Instructions);
    }
}
