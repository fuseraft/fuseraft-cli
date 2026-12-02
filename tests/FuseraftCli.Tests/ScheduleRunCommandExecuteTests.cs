using fuseraft.Cli.Commands.Schedule;
using fuseraft.Core;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

/// <summary><c>fuseraft schedule run</c> over a real schedule folder (under a temporary FUSERAFT_HOME).</summary>
[Collection("FuseraftHomeEnv")]
public sealed class ScheduleRunCommandExecuteTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");

    public ScheduleRunCommandExecuteTests()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
        Directory.CreateDirectory(FuseraftPaths.GlobalSchedule);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true);
    }

    private static string JobPath(string name) => Path.Combine(FuseraftPaths.GlobalSchedule, $"{name}.yaml");

    private static void Save(ScheduledJob job) => File.WriteAllText(JobPath(job.Name), ScheduleUtil.Serialize(job));

    private static Task<int> RunAsync(ScheduleRunSettings settings, CancellationToken ct = default) =>
        new ScheduleRunCommand().ExecuteAsync(null!, settings, ct);

    [Theory]
    [InlineData("")]
    [InlineData("~\n")]
    public async Task AnEmptyJobFile_IsSkipped_AndTheOtherJobsStillRun(string content)
    {
        File.WriteAllText(JobPath("aaa-empty"), content);
        Save(new ScheduledJob { Name = "zzz-real", Cron = "* * * * *", Task = "t", NextRun = DateTimeOffset.UtcNow.AddMinutes(-1) });

        // Used to throw a NullReferenceException before reaching zzz-real.
        var exit = await RunAsync(new ScheduleRunSettings { DryRun = true });

        Assert.Equal(0, exit);
    }
}
