using fuseraft.Core.Models.Config;
using fuseraft.Orchestration.Contracts;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class ArtifactWriteGuardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fuseraft-guard-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _brief;

    public ArtifactWriteGuardTests()
    {
        Directory.CreateDirectory(_dir);
        _brief = Path.Combine(_dir, "brief.json");
    }

    public void Dispose() => BotTestHome.Delete(_dir);

    private const string GoodBrief = """{"files_to_change":["a.py"],"verify_command":"python a.py"}""";

    private ArtifactWriteGuard Guard() => ArtifactWriteGuard.For(
    [
        new ContractConfig
        {
            Name = "dev",
            Requires =
            [
                new ContractPredicate { Type = "FilesWritten", Source = _brief, Field = "files_to_change" },
                new ContractPredicate { Type = "CommandSucceeded", PatternField = "verify_command" },
            ],
        },
    ], defaultBriefPath: _brief)!;

    // Runs a tool named `name` through the guard; the tool writes `content` to the brief.
    private static async Task<string?> Run(ArtifactWriteGuard guard, string name, Action tool)
    {
        var fn = AIFunctionFactory.Create(() => { tool(); return "ok"; }, name);
        var ctx = new FunctionInvocationContext { Function = fn, Arguments = new AIFunctionArguments() };
        return (await guard.GuardAsync(ctx, async (c, ct) => await c.Function.InvokeAsync(c.Arguments, ct), CancellationToken.None))?.ToString();
    }

    // One run's Planner wrote a critique over its brief; the Developer's gate then failed on a file it couldn't fix.
    [Fact]
    public async Task OverwritingAGoodArtifactWithoutItsFields_IsRefusedAndTheGoodVersionKept()
    {
        File.WriteAllText(_brief, GoodBrief);

        var result = await Run(Guard(), "write_file_brief", () => File.WriteAllText(_brief, """{"blocking_issues":[]}"""));

        Assert.Equal(GoodBrief, File.ReadAllText(_brief));
        Assert.Contains("[ERROR]", result);
        Assert.Contains("files_to_change, verify_command", result);
        Assert.Contains("previous version is kept", result);
    }

    [Fact]
    public async Task AFirstWriteMissingAField_IsKeptWithAWarning()
    {
        var result = await Run(Guard(), "write_file", () => File.WriteAllText(_brief, """{"files_to_change":["a.py"]}"""));

        Assert.True(File.Exists(_brief));
        Assert.Contains("[WARNING]", result);
        Assert.Contains("without verify_command", result);
    }

    [Fact]
    public async Task AWriteWithEveryField_PassesThroughUntouched()
    {
        var result = await Run(Guard(), "write_file", () => File.WriteAllText(_brief, GoodBrief));

        Assert.Equal("ok", result);
    }

    [Fact]
    public async Task NotJson_CountsAsMissingEveryField()
    {
        File.WriteAllText(_brief, GoodBrief);

        var result = await Run(Guard(), "patch_file", () => File.WriteAllText(_brief, "files_to_change: a.py"));

        Assert.Equal(GoodBrief, File.ReadAllText(_brief));
        Assert.Contains("[ERROR]", result);
    }

    [Fact]
    public async Task TwoWritesInOneReply_TheGoodOneSurvives()
    {
        File.WriteAllText(_brief, GoodBrief);
        var guard = Guard();
        var gate = new TaskCompletionSource();

        var started = new TaskCompletionSource();
        var first = Task.Run(() => Run(guard, "write_file_brief", () =>
        {
            started.SetResult();
            gate.Task.Wait();
            File.WriteAllText(_brief, GoodBrief.Replace("a.py", "b.py"));
        }));
        await started.Task;
        var second = Task.Run(() => Run(guard, "write_file_brief", () => File.WriteAllText(_brief, """{"blocking_issues":[]}""")));
        await Task.Delay(100);
        gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Contains("b.py", File.ReadAllText(_brief));
    }

    [Fact]
    public void NoGateReadsAField_NoGuard() =>
        Assert.Null(ArtifactWriteGuard.For([new ContractConfig { Name = "c", Requires = [new() { Type = "TestReport" }] }], null));

    [Fact]
    public async Task ShapeFields_AreRequired_ButNotOptionalOnes()
    {
        var guard = ArtifactWriteGuard.For(
            [new ContractConfig { Name = "c", Requires = [new() { Type = "Shape", Path = _brief, Shape = """{"items":["string"],"notes":"string?"}""" }] }], null)!;

        var withoutNotes = await Run(guard, "write_file", () => File.WriteAllText(_brief, """{"items":["x"]}"""));
        var withoutItems = await Run(guard, "write_file", () => File.WriteAllText(_brief, """{"notes":"x"}"""));

        Assert.Equal("ok", withoutNotes);
        Assert.Contains("without items", withoutItems);
    }

    // A serve build is made before any task has a session, so a per-session artifact's path keeps {session_id}. The guard
    // watched that literal path, which never exists, and let every bad overwrite through; each task's session is bound.
    [Fact]
    public async Task APerSessionArtifact_IsGuardedInTheSessionBoundToTheBuild()
    {
        var template = Path.Combine(_dir, "{session_id}", "brief.json");
        var guard = ArtifactWriteGuard.For(
            [new ContractConfig { Name = "dev", Requires = [new ContractPredicate { Type = "FilesWritten", Source = template, Field = "files_to_change" }] }],
            defaultBriefPath: null)!;
        foreach (var session in new[] { "aaaa0001", "bbbb0002" })
        {
            var brief = Path.Combine(_dir, session, "brief.json");
            Directory.CreateDirectory(Path.GetDirectoryName(brief)!);
            File.WriteAllText(brief, GoodBrief);
            guard.SetSessionId(session);

            var result = await Run(guard, "write_file", () => File.WriteAllText(brief, """{"blocking_issues":[]}"""));

            Assert.Equal(GoodBrief, File.ReadAllText(brief));
            Assert.Contains("previous version is kept", result);
        }
    }
}
