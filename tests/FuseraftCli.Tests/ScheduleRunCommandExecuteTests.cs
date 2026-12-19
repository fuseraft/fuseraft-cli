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
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(JobPath("aaa-empty"), content);
        Save(new ScheduledJob { Name = "zzz-real", Cron = "* * * * *", Task = "t", NextRun = DateTimeOffset.UtcNow.AddMinutes(-1) });

        // Used to throw a NullReferenceException before reaching zzz-real.
        var exit = await new ScheduleRunCommand(Script("exit 0")).ExecuteAsync(null!, new ScheduleRunSettings(), CancellationToken.None);

        // zzz-real ran; the file that isn't a job still makes the tick report a failure.
        Assert.NotNull(Load("zzz-real").LastRun);
        Assert.Equal(1, exit);
    }

    [Fact]
    public async Task AJobThatFails_MakesTheTickExitNonZero()
    {
        if (OperatingSystem.IsWindows()) return;
        Save(new ScheduledJob { Name = "failing", Cron = "* * * * *", Task = "please fail", NextRun = DateTimeOffset.UtcNow.AddMinutes(-1) });
        Save(new ScheduledJob { Name = "passing", Cron = "* * * * *", Task = "t", NextRun = DateTimeOffset.UtcNow.AddMinutes(-1) });

        var exit = await new ScheduleRunCommand(Script("""case "$2" in *fail*) exit 3;; esac""")).ExecuteAsync(null!, new ScheduleRunSettings(), CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal(3, Load("failing").LastExitCode);
        Assert.Equal(0, Load("passing").LastExitCode);
    }

    [Fact]
    public async Task JobsThatAllSucceed_ExitZero()
    {
        if (OperatingSystem.IsWindows()) return;
        Save(new ScheduledJob { Name = "passing", Cron = "* * * * *", Task = "t", NextRun = DateTimeOffset.UtcNow.AddMinutes(-1) });

        var exit = await new ScheduleRunCommand(Script("exit 0")).ExecuteAsync(null!, new ScheduleRunSettings(), CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(0, Load("passing").LastExitCode);
    }

    [Fact]
    public async Task Cancelling_StopsTheRunningJob_SavesItsOutput_AndLeavesItDue()
    {
        if (OperatingSystem.IsWindows()) return;
        var dueAt   = DateTimeOffset.UtcNow.AddMinutes(-1);
        var logPath = Path.Combine(_home, "slow.log");
        Save(new ScheduledJob { Name = "slow", Cron = "* * * * *", Task = "t", NextRun = dueAt, OutputPath = logPath });
        var pidFile = Path.Combine(_home, "slow.pid");
        using var cts = new CancellationTokenSource();

        var run = new ScheduleRunCommand(Script($"echo partial-output; echo $$ > '{pidFile}'; exec sleep 60"))
            .ExecuteAsync(null!, new ScheduleRunSettings(), cts.Token);
        var pid = await WaitForPidAsync(pidFile);
        cts.Cancel();
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, exit);
        Assert.False(IsRunning(pid), "the job's process outlived the cancelled tick");
        Assert.False(File.Exists(Path.ChangeExtension(JobPath("slow"), ".lock")));
        var job = Load("slow");
        Assert.NotNull(job.LastRun);
        Assert.Equal(1, job.LastExitCode);
        // It never finished, so the next tick runs it again rather than waiting for its next cron time.
        Assert.True(job.NextRun < DateTimeOffset.UtcNow, $"NextRun moved on to {job.NextRun:O}");
        Assert.Contains("partial-output", File.ReadAllText(logPath));
    }

    private static async Task<int> WaitForPidAsync(string pidFile)
    {
        for (var i = 0; i < 200; i++)
        {
            if (File.Exists(pidFile) && int.TryParse((await File.ReadAllTextAsync(pidFile)).Trim(), out var pid)) return pid;
            await Task.Delay(50);
        }
        throw new TimeoutException("The job never started.");
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private static ScheduledJob Load(string name) => ScheduleUtil.Deserialize(File.ReadAllText(JobPath(name)))!;

    // A stand-in for fuseraft: a shell script that gets the job's `run <task> ...` arguments.
    private string Script(string body)
    {
        var path = Path.Combine(_home, $"job-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
