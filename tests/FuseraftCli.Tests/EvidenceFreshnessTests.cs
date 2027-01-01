using fuseraft.Core.Models;
using fuseraft.Orchestration.Validation;

namespace FuseraftCli.Tests;

public sealed class EvidenceFreshnessTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "fresh-root");
    private static string At(string relative) => Path.Combine(Root, relative);

    private static FileChangeEvent E(string path, long seq, string? before, string? after) => new(path, seq, before, after);

    private static VerificationScope All(params string[] excluded) => VerificationScope.For(null, excluded, Root);

    private static IReadOnlyList<string> Changed(long run, VerificationScope scope, params FileChangeEvent[] events) =>
        new EvidenceFreshness(events, Root).ChangedSince(run, scope);

    [Fact]
    public void AChangeAfterTheRun_MakesItStale_AndOneBeforeDoesNot()
    {
        Assert.Equal(["a.cs"], Changed(5, All(), E(At("a.cs"), 6, "h1", "h2")));
        Assert.Empty(Changed(5, All(), E(At("a.cs"), 4, "h1", "h2")));
    }

    [Fact]
    public void AChangeThatTheRunItselfMade_SharesItsPlace_AndDoesNotCount() =>
        Assert.Empty(Changed(5, All(), E(At("a.cs"), 5, null, "h2")));

    [Fact]
    public void AFilePutBackAsItWas_IsTheStateTheRunSaw()
    {
        Assert.Empty(Changed(5, All(), E(At("a.cs"), 3, "h0", "h1"), E(At("a.cs"), 6, "h1", "h2"), E(At("a.cs"), 7, "h2", "h1")));
        Assert.Empty(Changed(5, All(), E(At("a.cs"), 6, "h1", "h2"), E(At("a.cs"), 7, "h2", "h1")));
        Assert.Empty(Changed(5, All(), E(At("new.cs"), 6, FileStateRecord.Absent, "h"), E(At("new.cs"), 7, "h", FileStateRecord.Absent)));
    }

    // What the file held at the run is known from the change before it, even when the next change's before isn't.
    [Fact]
    public void AFileKnownAtTheRun_AndPutBack_IsFresh_ThoughAShellEditBetweenIsUnknown() =>
        Assert.Empty(Changed(5, All(), E(At("a.cs"), 3, "h0", "h1"), E(At("a.cs"), 6, null, "h2"), E(At("a.cs"), 7, "h2", "h1")));

    [Fact]
    public void AnUnknownStateEitherSide_CountsAsAChange()
    {
        Assert.Equal(["a.cs"], Changed(5, All(), E(At("a.cs"), 6, null, "h1")));
        Assert.Equal(["a.cs"], Changed(5, All(), E(At("a.cs"), 3, "h0", "h1"), E(At("a.cs"), 6, "h1", null)));
    }

    [Fact]
    public void ARemovedFile_IsAChange() =>
        Assert.Equal(["a.cs"], Changed(5, All(), E(At("a.cs"), 6, "h1", FileStateRecord.Absent)));

    [Fact]
    public void ArtifactsAndFuseraftsState_NeverMakeARunStale()
    {
        var scope = All(At("report.json"));
        Assert.Empty(Changed(5, scope, E(At("report.json"), 6, "a", "b"), E(At(".fuseraft/changes.json"), 7, "a", "b")));
        Assert.Empty(Changed(5, scope, E("report.json", 6, "a", "b")));
    }

    [Fact]
    public void DependsOn_NarrowsTheFilesThatCount()
    {
        var scope = VerificationScope.For(["src/**", Path.Combine(Root, "lib", "*.h")], [], Root);
        var events = new FileChangeEvent[]
        {
            E(At("src/deep/a.cs"), 6, "a", "b"), E(At("docs/readme.md"), 6, "a", "b"),
            E(At("lib/x.h"), 6, "a", "b"), E(At("lib/sub/y.h"), 6, "a", "b"),
            E(Path.Combine(Path.GetTempPath(), "elsewhere", "src", "z.cs"), 6, "a", "b"),
        };
        Assert.Equal([Path.Combine("lib", "x.h"), Path.Combine("src", "deep", "a.cs")], Changed(5, scope, events));
    }

    [Fact]
    public void RelativeAndRootedPaths_NameOneFile() =>
        Assert.Empty(Changed(5, All(), E("a.cs", 3, "h0", "h1"), E(At("a.cs"), 6, "h1", "h2"), E("./a.cs", 7, "h2", "h1")));

    [Fact]
    public void Describe_NamesUpToThreeFiles()
    {
        Assert.Equal("`a` changed after it ran", EvidenceFreshness.Describe(["a"]));
        Assert.Equal("`a`, `b`, `c` and 2 more changed after it ran", EvidenceFreshness.Describe(["a", "b", "c", "d", "e"]));
    }

    [Fact]
    public void CommandEvidence_TakesTheLastRunByOrder_NotBySavedPosition()
    {
        var evidence = new CommandEvidence([
            new CommandExecution("make test", 0, "ok", Started: false, Seq: 9),
            new CommandExecution("make test", 1, "fail", Started: false, Seq: 4),
        ], new EvidenceFreshness([E(At("a.cs"), 6, "a", "b")], Root));

        Assert.Equal(0, evidence.Last("make test")!.ExitCode);
        Assert.Empty(evidence.ChangedSince("make test", All()));
    }

    // With dependsOn, what the glob's files hold now is compared with what the run recorded; anything unknown isn't fresh.
    [Fact]
    public void FreshnessProblem_WithDependsOn_ComparesTheRecordedStateWithNow()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuseraft_fresh_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "src", "a.cs"), "one");
            var scope = VerificationScope.For(["src/**"], [], dir);
            var atRun = scope.Snapshot("src/**");
            CommandEvidence Ran(params DependencyStateRecord[] inputs) =>
                new([new CommandExecution("t", 0, "ok", Started: false, Seq: 1, Inputs: inputs)], new EvidenceFreshness([], dir));

            Assert.Null(Ran(atRun).FreshnessProblem("t", scope));
            Assert.Contains("didn't record what `src/**` held", Ran().FreshnessProblem("t", scope));
            Assert.Contains("a file matching `src/**` changed while it ran",
                Ran(new DependencyStateRecord { Glob = "src/**", Problem = "changed while it ran, alongside another tool call" }).FreshnessProblem("t", scope));
            Assert.Contains("couldn't be checked when it ran",
                Ran(new DependencyStateRecord { Glob = "src/**", Problem = "can't be read: `x`" }).FreshnessProblem("t", scope));

            File.WriteAllText(Path.Combine(dir, "src", "a.cs"), "two");
            Assert.Contains("a file matching `src/**` changed after it ran", Ran(atRun).FreshnessProblem("t", scope));

            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                File.SetUnixFileMode(Path.Combine(dir, "src", "a.cs"), UnixFileMode.None);
                Assert.Contains("can't be checked now", Ran(atRun).FreshnessProblem("t", scope));
                File.SetUnixFileMode(Path.Combine(dir, "src", "a.cs"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // The gate hashes every file again: a file replaced with its size and timestamp kept still makes the pass stale.
    [Fact]
    public void FreshnessProblem_ReadsFresh_SoAReplacedFileWithItsTimestampKeptCounts()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuseraft_fresh_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        try
        {
            var file = Path.Combine(dir, "src", "a.cs");
            var old = DateTime.UtcNow.AddHours(-1);
            File.WriteAllText(file, "one");
            File.SetLastWriteTimeUtc(file, old);
            var scope = VerificationScope.For(["src/**"], [], dir);
            var atRun = scope.Snapshot("src/**");
            File.WriteAllText(file, "ONE");
            File.SetLastWriteTimeUtc(file, old);
            var evidence = new CommandEvidence([new CommandExecution("t", 0, "ok", Started: false, Seq: 1, Inputs: [atRun])], new EvidenceFreshness([], dir));
            Assert.Contains("changed after it ran", evidence.FreshnessProblem("t", scope));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // The checks' dependsOn go anywhere; a brief's depends_on only under the work folder; artifacts and the state files
    // beside the change log are never part of a digest.
    [Fact]
    public void Declared_TakesTheTeamsGlobs_AndTheBriefsInsideTheWorkFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuseraft_decl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var brief = Path.Combine(dir, "brief.json");
            File.WriteAllText(brief, """{"acceptance_criteria":[{"criterion":"c","test_command":"t","expected_output_contains":"x","depends_on":["src/**","/etc/**"]}]}""");
            var contracts = new List<fuseraft.Core.Models.Config.ContractConfig>
            {
                new() { Name = "c", Requires = [new() { Type = "CommandSucceeded", Pattern = "t", DependsOn = ["/opt/lib/**"] }] },
            };
            var validation = new fuseraft.Core.Models.Config.ValidationConfig { BriefPath = brief, ChangeLogPath = Path.Combine(dir, "changes.json"), WorkRoot = dir };

            var scope = VerificationScope.Declared(contracts, validation, "s")!;

            Assert.Equal(["/opt/lib/**", "src/**"], scope.DependsOn);
            Assert.True(scope.IsExcluded(brief));
            Assert.True(scope.IsExcluded(Path.Combine(dir, "evidence.json")));
            Assert.False(scope.IsExcluded(Path.Combine(dir, "src", "a.cs")));
            Assert.Null(VerificationScope.Declared([], validation with { BriefPath = Path.Combine(dir, "none.json") }, "s"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
