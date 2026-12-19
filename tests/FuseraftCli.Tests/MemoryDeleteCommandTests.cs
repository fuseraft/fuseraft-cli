using fuseraft.Cli.Commands.Memory;
using fuseraft.Core;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class MemoryDeleteCommandTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");

    public MemoryDeleteCommandTests() =>
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true);
    }

    private static Task<int> RunAsync(MemoryDeleteSettings settings) =>
        new MemoryDeleteCommand().ExecuteAsync(null!, settings, CancellationToken.None);

    private static string Touch(params string[] parts)
    {
        var path = Path.Combine(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    [Fact]
    public async Task Everything_ClearsHistory_KeepsSettingsKeysSchedulesAndSkills()
    {
        string[] history =
        [
            Touch(FuseraftPaths.GlobalLogsRoot, "proj", "app.log"),
            Touch(FuseraftPaths.GlobalMemoryRoot, "repl", "fact.md"),
            Touch(FuseraftPaths.GlobalKnowledgeRoot, "proj", "repository", "m.json"),
            Touch(FuseraftPaths.GlobalSessions, "s1.json"),
            Touch(FuseraftPaths.GlobalReplSessions, "r1.json"),
            Touch(FuseraftPaths.GlobalSnapshotsRoot, "proj", "turns.jsonl"),
            Touch(FuseraftPaths.GlobalStateRoot, "proj", "changes.json"),
            Touch(FuseraftPaths.GlobalCrashDumps, "dump.json"),
            Touch(FuseraftPaths.GlobalScratchpad, "notes.txt"),
            Touch(FuseraftPaths.GlobalSkillCurationLog),
        ];
        string[] kept =
        [
            Touch(FuseraftPaths.GlobalConfig),
            Touch(FuseraftPaths.GlobalSkills, "my-skill", "SKILL.md"),
            Touch(FuseraftPaths.GlobalSchedule, "job.json"),
        ];

        Assert.Equal(0, await RunAsync(new MemoryDeleteSettings { Everything = true, Yes = true }));

        Assert.All(history, p => Assert.False(File.Exists(p), p));
        Assert.All(kept, p => Assert.True(File.Exists(p), p));
    }

    [Theory]
    [InlineData(true, null, null)]
    [InlineData(false, "fact", null)]
    [InlineData(false, null, "reviewer")]
    public async Task Everything_WithAnotherTarget_IsRejectedAndDeletesNothing(bool all, string? name, string? agent)
    {
        var log = Touch(FuseraftPaths.GlobalLogsRoot, "proj", "app.log");

        var settings = new MemoryDeleteSettings { Everything = true, Yes = true, All = all, Name = name, Agent = agent };
        Assert.Equal(1, await RunAsync(settings));

        Assert.True(File.Exists(log));
    }

    [Fact]
    public async Task Everything_NothingToClear_Succeeds()
    {
        Assert.Equal(0, await RunAsync(new MemoryDeleteSettings { Everything = true, Yes = true }));
    }
}
