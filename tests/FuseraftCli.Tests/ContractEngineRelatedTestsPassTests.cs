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

    private ContractEngine Engine(string fullSuiteCommand) => new(
        [new ContractConfig { Name = "C", Requires = [new ContractPredicate { Type = "RelatedTestsPass" }] }],
        testSelector: new TestSelectorConfig { FindRelatedCommand = "true", FullSuiteCommand = fullSuiteCommand },
        sandboxRoot: _dir);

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
