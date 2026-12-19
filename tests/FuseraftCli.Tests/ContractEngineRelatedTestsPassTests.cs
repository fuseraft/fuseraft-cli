using fuseraft.Core.Models;
using fuseraft.Core.Models.Config;
using fuseraft.Orchestration.Contracts;

namespace FuseraftCli.Tests;

/// <summary>
/// RelatedTestsPass runs <c>TestSelector</c> commands through the shell: the whole command line has to reach it,
/// not just its first word. With no change log there are no changed files, so the full-suite command runs as given.
/// </summary>
public sealed class ContractEngineRelatedTestsPassTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fuseraft_ce_related_").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ContractEngine Engine(string fullSuiteCommand, string findRelatedCommand = "true", string? changeLog = null) => new(
        [new ContractConfig { Name = "C", Requires = [new ContractPredicate { Type = "RelatedTestsPass" }] }],
        validationConfig: changeLog is null ? null : new ValidationConfig { ChangeLogPath = changeLog },
        testSelector: new TestSelectorConfig { FindRelatedCommand = findRelatedCommand, FullSuiteCommand = fullSuiteCommand },
        sandboxRoot: _dir);

    private string ChangeLog(params string[] filesWritten)
    {
        var path = Path.Combine(_dir, "changes.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
        {
            entries = new[] { new { sessionId = "s", turnIndex = 1, filesWritten } },
        }));
        return path;
    }

    // File names come from what the agent wrote, so they must reach the shell as data, never as code.
    [Theory]
    [InlineData("x;touch pwned;.cs")]
    [InlineData("$(touch pwned).cs")]
    [InlineData("`touch pwned`.cs")]
    [InlineData("it's.cs")]
    public async Task AChangedFileName_IsOneShellWord_NotCode(string file)
    {
        if (OperatingSystem.IsWindows()) return;

        var (ok, error) = await Engine("true", findRelatedCommand: "printf '%s\\n' {file} > seen.txt", changeLog: ChangeLog(file))
            .EvaluateAsync("C");

        Assert.True(ok, error);
        Assert.False(File.Exists(Path.Combine(_dir, "pwned")));
        Assert.Equal(file, File.ReadAllText(Path.Combine(_dir, "seen.txt")).TrimEnd('\n'));
    }

    [Fact]
    public async Task ATargetTheSelectorPrints_IsOneShellWord_NotCode()
    {
        if (OperatingSystem.IsWindows()) return;

        var (ok, error) = await Engine(
                "printf '%s\\n' > args.txt",
                findRelatedCommand: "echo 'a;touch pwned'; echo 'b c'",
                changeLog: ChangeLog("src/Foo.cs"))
            .EvaluateAsync("C");

        Assert.True(ok, error);
        Assert.False(File.Exists(Path.Combine(_dir, "pwned")));
        Assert.Equal(["a;touch pwned", "b c"], File.ReadAllLines(Path.Combine(_dir, "args.txt")).Order());
    }

    [Theory]
    [InlineData("plain.cs", "'plain.cs'")]
    [InlineData("it's.cs", "'it'\\''s.cs'")]
    [InlineData("a\nb.cs", null)]
    public void QuoteShellArg_OnPosix(string value, string? expected)
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(expected, ContractEngine.QuoteShellArg(value));
    }

    [Fact]
    public async Task AFailingTestCommand_FailsTheContract()
    {
        if (OperatingSystem.IsWindows()) return;

        var (ok, error) = await Engine("exit 3").EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("exit 3", error);
    }

    [Fact]
    public async Task ACommandWithArguments_RunsWithAllOfThem()
    {
        if (OperatingSystem.IsWindows()) return;

        // `test` alone exits 1; `test one = one` exits 0.
        var (ok, error) = await Engine("test one = one").EvaluateAsync("C");

        Assert.True(ok, error);
    }

    [Fact]
    public async Task TheCommandRunsInTheSandboxRoot()
    {
        if (OperatingSystem.IsWindows()) return;

        var (ok, error) = await Engine("touch where.txt").EvaluateAsync("C");

        Assert.True(ok, error);
        Assert.True(File.Exists(Path.Combine(_dir, "where.txt")));
    }
}
