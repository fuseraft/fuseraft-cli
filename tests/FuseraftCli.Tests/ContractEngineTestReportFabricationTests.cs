using System.Text.Json;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Config;
using fuseraft.Orchestration.Contracts;

namespace FuseraftCli.Tests;

/// <summary>
/// Verifies the TestReport contract's <c>HasAssertions</c> check actually catches the
/// per-test fabrication pattern it exists for: a Tester agent runs one real aggregate
/// command (e.g. plain "pytest") but writes a test-report.json with several distinct,
/// more specific commands (e.g. "pytest tests/test_x.py::test_name") that were never
/// independently run. See ContractEngine.EvaluateTestReportAsync.
/// </summary>
public sealed class ContractEngineTestReportFabricationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft_ce_tr_{Guid.NewGuid():N}");
    private readonly string _reportPath;
    private readonly string _changesPath;

    public ContractEngineTestReportFabricationTests()
    {
        Directory.CreateDirectory(_dir);
        _reportPath = Path.Combine(_dir, "test-report.json");
        _changesPath = Path.Combine(_dir, "changes.json");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ContractEngine NewEngine() => new(
        [Contract],
        new ValidationConfig { TestReportPath = _reportPath, ChangeLogPath = _changesPath });

    private static ContractConfig Contract => new()
    {
        Name = "C",
        Requires =
        [
            new ContractPredicate { Type = "TestReport", NoFailures = true, HasAssertions = true }
        ]
    };

    private Task WriteChangesAsync(params string[] succeededCommands) =>
        WriteChangesAsync(succeededCommands.Select(c => (c, true)).ToArray());

    private async Task WriteChangesAsync(params (string command, bool succeeded)[] commands)
    {
        var changes = new
        {
            activeSessionId = (string?)null,
            entries = new[]
            {
                new
                {
                    sessionId = (string?)null,
                    turnIndex = 0,
                    filesWritten = Array.Empty<string>(),
                    commandsRun = commands.Select(c => new { command = c.command, succeeded = c.succeeded }).ToArray(),
                }
            }
        };
        await File.WriteAllTextAsync(_changesPath, JsonSerializer.Serialize(changes));
    }

    private async Task WriteReportAsync(params (string criterion, string command)[] results)
    {
        var report = new
        {
            results = results.Select(r => new { criterion = r.criterion, status = "PASS", command = r.command }).ToArray()
        };
        await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task Fails_When_OneRealCommand_Covers_SeveralFabricatedPerTestRows()
    {
        // Only one aggregate command actually ran.
        await WriteChangesAsync("pytest");
        // But the report claims several distinct, more specific commands were each run.
        await WriteReportAsync(
            ("criterion A", "pytest tests/test_a.py::test_alpha"),
            ("criterion B", "pytest tests/test_b.py::test_beta"));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("never ran this run", error);
        // Both fabricated rows must be named, not just the first one found.
        Assert.Contains("criterion A", error);
        Assert.Contains("criterion B", error);
    }

    [Fact]
    public async Task Passes_When_SameRealCommand_HonestlyCitedForMultipleCriteria()
    {
        await WriteChangesAsync("pytest -v");
        // Reusing the literal command that ran, for two different criteria, is honest.
        await WriteReportAsync(
            ("criterion A", "pytest -v"),
            ("criterion B", "pytest -v"));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.True(ok, error);
    }

    // A part of a command isn't the command: `echo pytest tests/` or `pytest tests/ || true` would otherwise vouch for it.
    [Theory]
    [InlineData("python3 -m pytest tests/ -v --tb=short", "pytest tests/")]
    [InlineData("echo pytest tests/", "pytest tests/")]
    [InlineData("pytest tests/ || true", "pytest tests/")]
    [InlineData("PYTEST tests/", "pytest tests/")]
    public async Task Fails_When_ReportCommand_IsOnlyPartOfOrLikeACommandThatRan(string ran, string cited)
    {
        await WriteChangesAsync(ran);
        await WriteReportAsync(("criterion A", cited));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("never ran this run", error);
    }

    [Fact]
    public async Task Passes_When_ReportCommand_DiffersOnlyInWhitespace()
    {
        await WriteChangesAsync("pytest  tests/\t-v");
        await WriteReportAsync(("criterion A", " pytest tests/ -v "));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.True(ok, error);
    }

    [Fact]
    public async Task Fails_When_SingleFabricatedRow_HasNoMatchingCommand()
    {
        await WriteChangesAsync("pytest");
        await WriteReportAsync(("criterion A", "totally invented command"));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("never ran this run", error);
    }

    // A command that failed can't back a PASS; a negative test is written to exit 0 when it fails as expected.
    [Fact]
    public async Task Fails_When_APassCitesACommandThatExitedNonZero()
    {
        await WriteChangesAsync(("python weather.py London", true), ("python weather.py Atlantis", false));
        await WriteReportAsync(("known city", "python weather.py London"), ("unknown city exits 1", "python weather.py Atlantis"));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("unknown city exits 1: \"python weather.py Atlantis\" ran but didn't exit 0", error);
        Assert.DoesNotContain("known city:", error);
        Assert.Contains("expected_exit_code", error);
    }

    // `!` exits 0 whenever the program fails, for any reason: a crash or a command that couldn't start passes too.
    [Fact]
    public async Task Fails_When_ANegativeTest_IsWrittenWithNegation()
    {
        await WriteChangesAsync("! python weather.py Atlantis");
        await WriteReportAsync(("unknown city exits 1", "! python weather.py Atlantis"));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("exits 0 whenever `python weather.py Atlantis` fails, for any reason", error);
    }

    private async Task WriteRunsAsync(params (string command, int? exitCode, string output)[] runs)
    {
        var changes = new
        {
            entries = new[]
            {
                new
                {
                    turnIndex = 0,
                    filesWritten = Array.Empty<string>(),
                    commandsRun = runs.Select(r => new { command = r.command, succeeded = r.exitCode == 0, exitCode = r.exitCode, output = r.output }).ToArray(),
                }
            }
        };
        await File.WriteAllTextAsync(_changesPath, JsonSerializer.Serialize(changes));
    }

    private async Task WriteExpectedFailureAsync(string command, object? code, string? output) =>
        await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(new
        {
            results = new[] { new { criterion = "unknown city", status = "PASS", command, expected_exit_code = code, expected_output = output } }
        }));

    // A test that expects a failure passes only when a run of the cited command exited with the expected code and
    // printed the expected text: the code alone can't tell the expected failure from a crash that exits the same way.
    [Theory]
    [InlineData(1, "[EXIT 1]\n[stderr] error: city not found: Atlantis", null)]
    [InlineData(1, "[EXIT 1]\n[stderr] Traceback (most recent call last): ImportError", "doesn't contain \"city not found\"")]
    [InlineData(127, "[EXIT 127]\n[stderr] bash: python: command not found", "exited 127, not 1: the command couldn't start")]
    [InlineData(137, "[EXIT 137]", "exited 137, not 1: it was killed by a signal")]
    [InlineData(null, "[TIMEOUT] Command exceeded 120s", "never finished with an exit code")]
    [InlineData(0, "sunny", "exited 0: the failure it tests didn't happen")]
    [InlineData(2, "[EXIT 2]\n[stderr] error: city not found (and a usage error)", "exited 2, not 1")]
    [InlineData(null, "[TIMEOUT] still waiting: city not found", "never finished with an exit code")]
    [InlineData(1, "[EXIT 1]\n[stderr] error: City Not Found", "doesn't contain \"city not found\"")]
    public async Task ExpectedFailure_NeedsTheCodeAndTheText(int? exitCode, string output, string? problem)
    {
        await WriteRunsAsync(("python weather.py Atlantis", exitCode, output));
        await WriteExpectedFailureAsync("python weather.py Atlantis", 1, "city not found");

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        if (problem is null) Assert.True(ok, error);
        else { Assert.False(ok); Assert.Contains(problem, error); }
    }

    [Theory]
    [InlineData(1, null, "gives no expected_output")]
    [InlineData(null, "city not found", "gives no expected_exit_code")]
    [InlineData(0, "city not found", "expected_exit_code 0, which isn't a failure")]
    [InlineData(127, "command not found", "couldn't start: that's never the failure a test expects")]
    [InlineData(124, "city not found", null)]
    [InlineData(137, "city not found", "a signal, a timeout or out of range")]
    [InlineData("1", "city not found", null)]
    public async Task ExpectedFailure_FieldsMustDescribeAFailureTheProgramReports(object? code, string? expected, string? problem)
    {
        var exit = code is string text ? int.Parse(text) : (int?)code ?? 1;
        await WriteRunsAsync(("python weather.py Atlantis", exit, $"[EXIT {exit}]\nerror: city not found / command not found"));
        await WriteExpectedFailureAsync("python weather.py Atlantis", code, expected);

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        if (problem is null) Assert.True(ok, error);
        else { Assert.False(ok); Assert.Contains(problem, error); }
    }

    // Like a pass, the last run decides: a failure that stopped happening after later changes isn't shown.
    [Fact]
    public async Task ExpectedFailure_TheLastRunDecides()
    {
        await WriteRunsAsync(("python weather.py Atlantis", 1, "[EXIT 1]\nerror: city not found"), ("python weather.py Atlantis", 0, "Atlantis: sunny"));
        await WriteExpectedFailureAsync("python weather.py Atlantis", 1, "city not found");

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("exited 0 on its last run: the failure it tests didn't happen", error);
    }

    // A long run keeps its end: the error a failure prints after pages of output is still read.
    [Fact]
    public async Task ExpectedFailure_TextAtTheEndOfALongOutput_IsRead()
    {
        var output = fuseraft.Orchestration.Tracking.OutputExcerpt.Of("[EXIT 1]\n" + string.Concat(Enumerable.Repeat("progress line\n", 2000)) + "error: city not found");
        await WriteRunsAsync(("python weather.py Atlantis", 1, output));
        await WriteExpectedFailureAsync("python weather.py Atlantis", 1, "city not found");

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.True(ok, error);
    }

    // The "[EXIT n]" line is the shell tool's, not the program's: it can't stand in for the expected text.
    [Fact]
    public async Task ExpectedFailure_TextIsReadFromTheProgramsOutput()
    {
        await WriteRunsAsync(("python weather.py Atlantis", 1, "[EXIT 1]"));
        await WriteExpectedFailureAsync("python weather.py Atlantis", 1, "EXIT 1");

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("doesn't contain \"EXIT 1\"", error);
    }

    // The expected failure has to be the program's own status: one hidden behind another command doesn't count.
    [Fact]
    public async Task ExpectedFailure_FromACommandThatMasksStatus_DoesNotCount()
    {
        await WriteRunsAsync(("make setup; python weather.py Atlantis", 1, "[EXIT 1]\ncity not found"));
        await WriteExpectedFailureAsync("make setup; python weather.py Atlantis", 1, "city not found");

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("failed as expected, but its exit status isn't only the program's: `python weather.py Atlantis` runs after `make setup` fails", error);
    }

    [Fact]
    public async Task FailRows_MayCiteAFailedCommand_ButNotOneThatNeverRan()
    {
        await WriteChangesAsync(("pytest", false));
        await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(new
        {
            results = new[] { new { criterion = "real", status = "FAIL", command = "pytest" },
                              new { criterion = "made up", status = "FAIL", command = "pytest -k nothing" } }
        }));
        var engine = new ContractEngine([new ContractConfig { Name = "C", Requires =
            [ new ContractPredicate { Type = "TestReport", NoFailures = false, HasAssertions = true } ] }],
            new ValidationConfig { TestReportPath = _reportPath, ChangeLogPath = _changesPath });

        var (ok, error) = await engine.EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("made up: \"pytest -k nothing\" never ran this run", error);
        Assert.DoesNotContain("real:", error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Fails_When_APass_NamesNoCommand(string? command)
    {
        await WriteChangesAsync("pytest");
        await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(new
        {
            results = new[] { new { criterion = "criterion A", status = "PASS", command, evidence = "pytest" } }
        }));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("criterion A: PASS names no command", error);
    }

    // Agents paste a multi-line command into the report verbatim, raw newlines and all.
    [Fact]
    public async Task Passes_When_Report_HasARawNewlineInsideACitedCommand()
    {
        await WriteChangesAsync("python -c \"\nimport sys\nprint(1)\n\"");
        await File.WriteAllTextAsync(_reportPath,
            "{\"results\":[{\"criterion\":\"A\",\"status\":\"PASS\",\"command\":\"python -c \\\"\nimport sys\nprint(1)\n\\\"\"}]}");

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.True(ok, error);
    }

    // A change log that doesn't exist yet is a run that hasn't run anything: nothing a report cites ran.
    [Fact]
    public async Task Fails_When_TheChangeLogHasNoEntriesYet()
    {
        await WriteReportAsync(("criterion A", "pytest tests/test_a.py::test_alpha"));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("never ran this run", error);
    }

    // Commands from another session in the same change log don't count for this one.
    [Fact]
    public async Task Fails_When_TheCommandRanInAnEarlierSession()
    {
        await File.WriteAllTextAsync(_changesPath, JsonSerializer.Serialize(new
        {
            activeSessionId = "now",
            entries = new[]
            {
                new { sessionId = "before", turnIndex = 0, filesWritten = Array.Empty<string>(),
                      commandsRun = new[] { new { command = "pytest", succeeded = true } } },
            }
        }));
        await WriteReportAsync(("criterion A", "pytest"));

        var (ok, error) = await NewEngine().EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("never ran this run", error);
    }

    // No record configured at all is a broken setup, not a pass: no team run builds one, so it's reported as such.
    [Fact]
    public async Task Fails_AsAConfigurationError_When_NoEvidenceIsConfigured()
    {
        await WriteReportAsync(("criterion A", "pytest"));
        var engine = new ContractEngine([Contract], new ValidationConfig { TestReportPath = _reportPath, ChangeLogPath = null });

        var (ok, error) = await engine.EvaluateAsync("C");

        Assert.False(ok);
        Assert.Contains("records no evidence", error);
        Assert.Contains("configuration error", error);
    }
}
