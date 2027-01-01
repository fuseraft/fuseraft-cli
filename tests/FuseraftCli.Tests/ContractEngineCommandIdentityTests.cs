using System.Text.Json;
using fuseraft.Core.Models;
using fuseraft.Orchestration.Contracts;

namespace FuseraftCli.Tests;

/// <summary>commandSucceeded matches a command whole: whitespace aside, case kept, never a part of one.</summary>
public sealed class ContractEngineCommandIdentityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft_ci_{Guid.NewGuid():N}");
    private string ChangesPath => Path.Combine(_dir, "changes.json");
    private string BriefPath => Path.Combine(_dir, "brief.json");

    public ContractEngineCommandIdentityTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task WriteRunsAsync(string[] ran, string[]? started = null) =>
        await File.WriteAllTextAsync(ChangesPath, JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new
                {
                    turnIndex = 0,
                    filesWritten = Array.Empty<string>(),
                    commandsRun = ran.Select(c => new { command = c, succeeded = true, exitCode = 0 }).ToArray(),
                    commandsStarted = started ?? [],
                }
            }
        }));

    private async Task<(bool Ok, string? Error)> CheckAsync(string pattern, bool fromField)
    {
        ContractPredicate predicate;
        if (fromField)
        {
            await File.WriteAllTextAsync(BriefPath, JsonSerializer.Serialize(new { verify_command = pattern }));
            predicate = new ContractPredicate { Type = "CommandSucceeded", PatternField = "verify_command", PatternSource = BriefPath };
        }
        else
            predicate = new ContractPredicate { Type = "CommandSucceeded", Pattern = pattern };
        var engine = new ContractEngine([new ContractConfig { Name = "C", Requires = [predicate] }],
            new ValidationConfig { ChangeLogPath = ChangesPath });
        return await engine.EvaluateAsync("C");
    }

    [Theory]
    [InlineData("dotnet test", "dotnet test", false, null)]
    [InlineData("dotnet test", "  dotnet\ttest \n", false, null)]
    [InlineData("dotnet test --no-build", "dotnet test", false, "`dotnet test --no-build` ran, but the check needs `dotnet test` itself")]
    [InlineData("echo dotnet test", "dotnet test", false, "didn't run and exit 0")]
    [InlineData("dotnet test", "dotnet test --no-build", false, "didn't run and exit 0")]
    [InlineData("Dotnet Test", "dotnet test", false, "case kept")]
    [InlineData("dotnet test", "Dotnet Test", false, "didn't run and exit 0")]
    [InlineData("go test", "go build|go test", false, null)]
    [InlineData("set -o pipefail; go build | go test", "set -o pipefail; go build | go test", false, null)]
    [InlineData("go test", "go build | go test", true, "didn't run and exit 0")]
    [InlineData("set -o pipefail; make test | tee log", "set -o pipefail; make test | tee log", true, null)]
    [InlineData("exit 1", "pytest || exit 1", false, "didn't run and exit 0")]
    [InlineData("cd app", "cd app && pytest", false, "didn't run and exit 0")]
    [InlineData("pytest", "cd app && pytest", true, "didn't run and exit 0")]
    [InlineData("pytest tests/unit", "pytest ...", true, "is abbreviated")]
    [InlineData("pytest tests/unit", "pytest tests/unit|pytest ...", false, null)]
    public async Task ACommandMatchesOnlyWhole(string ran, string pattern, bool fromField, string? problem)
    {
        await WriteRunsAsync([ran]);

        var (ok, error) = await CheckAsync(pattern, fromField);

        if (problem is null) Assert.True(ok, error);
        else { Assert.False(ok); Assert.Contains(problem, error); }
    }

    [Fact]
    public async Task ALineOfAScript_IsNotACommandThatRan()
    {
        await WriteRunsAsync(["set -e\ndotnet build\ndotnet test\n"]);

        var (ok, error) = await CheckAsync("dotnet test", fromField: false);

        Assert.False(ok);
        Assert.Contains("ran inside a longer script", error);
    }

    [Fact]
    public async Task ABackgroundLaunch_IsNeverACompletedCommand()
    {
        await WriteRunsAsync([], started: ["dotnet test"]);

        var (ok, error) = await CheckAsync("dotnet test", fromField: false);

        Assert.False(ok);
        Assert.Contains("only started in the background", error);
    }

    [Fact]
    public async Task AFieldHoldingEscapedQuotes_AlsoMatchesThePlainCommand()
    {
        await WriteRunsAsync(["pytest -k \"not slow\""]);

        var (ok, error) = await CheckAsync("pytest -k \\\"not slow\\\"", fromField: true);

        Assert.True(ok, error);
    }

    // A command's last run decides: passing once and failing after later changes isn't passing now.
    [Theory]
    [InlineData(new[] { 0, 1 }, "passed earlier, but its last run didn't exit 0 (it exited 1)")]
    [InlineData(new[] { 1, 0 }, null)]
    [InlineData(new[] { 0, 0 }, null)]
    public async Task TheLastRunDecides(int[] exits, string? problem)
    {
        await File.WriteAllTextAsync(ChangesPath, JsonSerializer.Serialize(new
        {
            entries = exits.Select((code, turn) => new
            {
                turnIndex = turn,
                filesWritten = Array.Empty<string>(),
                commandsRun = new[] { new { command = "dotnet test", succeeded = code == 0, exitCode = code } },
            }).ToArray()
        }));

        var (ok, error) = await CheckAsync("dotnet test", fromField: false);

        if (problem is null) Assert.True(ok, error);
        else { Assert.False(ok); Assert.Contains(problem, error); }
    }
}
