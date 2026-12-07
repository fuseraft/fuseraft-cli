using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>A long failing log is cut to its head and tail; a failure from the middle is still shown.</summary>
public sealed class ProcessResultOutputTests
{
    // Shaped like the kiwi stdlib suite's log, where a live run's one failing test sat in the omitted middle.
    private static string SuiteLog(int tests, int failingAt)
    {
        var lines = new List<string> { "Running Kiwi Stdlib Test Suite v1.0.0..." };
        for (var i = 0; i < tests; i++)
        {
            if (i == failingAt)
            {
                lines.Add("Running test: web: sessions round-trip through httpserver and a real Server FAILED in 12.1ms");
                lines.Add("  FAIL: expected a fresh cookie after a rejected one");
            }
            else
                lines.Add($"Running test: stdlib: case number {i} does what it says on the tin PASSED in 0.42ms");
        }
        lines.Add($"Ran {tests} tests: {tests - 1} passed, 1 failed");
        return string.Join("\n", lines);
    }

    [Fact]
    public void AFailureInTheOmittedMiddle_IsStillShown()
    {
        var log = SuiteLog(tests: 500, failingAt: 250);

        var output = new ProcessResult(log, string.Empty, 1).ToPluginOutput();

        Assert.Contains("chars omitted", output);
        Assert.Contains("[failure lines from the omitted part:]", output);
        Assert.Contains("FAIL: expected a fresh cookie after a rejected one", output);
        Assert.Contains("sessions round-trip through httpserver and a real Server FAILED", output);
        Assert.Contains("1 failed", output);
        Assert.True(output.Length < log.Length / 2, $"{output.Length} of {log.Length} chars");
    }

    [Fact]
    public void WithoutFailureLinesInTheMiddle_OnlyTheNoticeIsAdded()
    {
        var log = SuiteLog(tests: 500, failingAt: 3);

        var output = new ProcessResult(log, string.Empty, 1).ToPluginOutput();

        Assert.Contains("chars omitted", output);
        Assert.DoesNotContain("[failure lines from the omitted part:]", output);
    }

    [Fact]
    public void FailureLines_AreCapped()
    {
        var middle = string.Join("\n", Enumerable.Range(0, 500).Select(i => $"error: thing {i} went wrong"));

        var kept = ProcessResult.FailureLines(middle);

        Assert.True(kept.Length <= 4_100, $"{kept.Length} chars");
        Assert.EndsWith("…", kept);
    }

    // Shaped like `gh run view --log-failed` of the fuseraft suite: thousands of passing tests, some named for
    // assertions and errors, one failure in the middle, and the command itself succeeding.
    private static string CiLog()
    {
        var lines = new List<string>();
        for (var i = 0; i < 3000; i++)
            lines.Add($"Build & Test\tUNKNOWN STEP\t2026-11-28T17:53:09Z   Passed FuseraftCli.Tests.ProbePluginTests.AssertOutput_Case{i}_Passes [42 ms]");
        lines.Insert(1500, "Build & Test\tUNKNOWN STEP\t2026-11-28T17:53:20Z   Failed FuseraftCli.Tests.ReplImageSessionTests.Store_LeavesNoTempFiles [10 ms]");
        lines.Insert(1501, "Build & Test\tUNKNOWN STEP\t2026-11-28T17:53:20Z   Assert.DoesNotContain() Failure: Filter matched in collection");
        lines.Add("Build & Test\tUNKNOWN STEP\t2026-11-28T17:53:27Z ##[error]Process completed with exit code 1.");
        return string.Join("\n", lines);
    }

    [Fact]
    public void A_long_successful_log_keeps_its_end_and_the_failure_in_its_middle()
    {
        var log = CiLog();

        var output = new ProcessResult(log, string.Empty, 0).ToPluginOutput();

        Assert.Contains("chars omitted", output);
        Assert.Contains("Failed FuseraftCli.Tests.ReplImageSessionTests.Store_LeavesNoTempFiles", output);
        Assert.Contains("Assert.DoesNotContain() Failure", output);
        Assert.Contains("##[error]Process completed with exit code 1.", output);
        Assert.True(output.Length < 20_000, $"{output.Length} chars");
    }

    [Fact]
    public void Passing_tests_named_for_asserts_are_not_failure_lines()
    {
        var kept = ProcessResult.FailureLines(string.Join("\n",
            "  Passed Tests.AssertOutput_Regex_Match_Passes [42 ms]",
            "  Passed Tests.InvokeAsync_ResultLooksLikeError_EmitsToolError(errorResult: \"[ERROR] x\") [1 ms]",
            "Failed! - Failed: 1, Passed: 4159",
            "  Failed Tests.Store_LeavesNoTempFiles [10 ms]"));

        Assert.Equal("Failed! - Failed: 1, Passed: 4159\n  Failed Tests.Store_LeavesNoTempFiles [10 ms]", kept);
    }

    [Fact]
    public void Short_successful_output_is_untouched()
    {
        Assert.Equal("hello", new ProcessResult("hello", string.Empty, 0).ToPluginOutput());
    }

    [Fact]
    public void A_runners_failure_line_outranks_tests_that_print_errors_on_purpose()
    {
        var noise  = Enumerable.Range(0, 60).Select(i => $"{{\"type\":\"tool_result\",\"ok\":false,\"output\":\"[ERROR] boom {i}\"}}");
        var middle = string.Join("\n", noise.Concat(
        [
            "  Failed FuseraftCli.Tests.ReplImageSessionTests.Store_LeavesNoTempFiles [10 ms]",
            "  Error Message:",
            "   Assert.DoesNotContain() Failure: Filter matched in collection",
        ]).Concat(Enumerable.Range(60, 20).Select(i => $"[ERROR] boom {i}")));

        var kept = ProcessResult.FailureLines(middle);

        Assert.Contains("Failed FuseraftCli.Tests.ReplImageSessionTests.Store_LeavesNoTempFiles", kept);
        Assert.Contains("Assert.DoesNotContain() Failure", kept);
        Assert.True(kept.IndexOf("boom 0", StringComparison.Ordinal) < kept.IndexOf("Failed Fuseraft", StringComparison.Ordinal), "kept in the log's order");
        Assert.EndsWith("…", kept);
    }
}
