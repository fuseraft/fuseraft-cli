using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary>What one session leaves in a shell that the next session, in a `serve` daemon, must not inherit.</summary>
public sealed class ShellPluginSessionTests
{
    [Fact]
    public async Task EndSession_StopsItsJobs_RemovesItsTempFolder_AndForgetsItsVariables()
    {
        if (OperatingSystem.IsWindows()) return;
        using var shell = new ShellPlugin();
        var name = $"FUSERAFT_TEST_{Guid.NewGuid():N}".ToUpperInvariant();
        shell.SetEnv(name, "first-session");
        var sleep = $"sleep {Random.Shared.Next(800_000, 900_000)}";
        var jobId = System.Text.RegularExpressions.Regex.Match(await shell.RunBackgroundAsync(sleep), "Job ID: (\\w+)").Groups[1].Value;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (OperatingSystem.IsLinux() && ProcFs.Matching(sleep).Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        var temp = shell.GetSessionTempDir();
        File.WriteAllText(Path.Combine(temp, "left-behind"), "x");

        shell.EndSession();

        Assert.Contains("No background job", await shell.GetJobStatus(jobId));
        if (OperatingSystem.IsLinux()) Assert.Empty(ProcFs.Matching(sleep));
        Assert.False(Directory.Exists(temp));
        Assert.NotEqual(temp, shell.GetSessionTempDir());
        Assert.Contains("[]", await shell.RunAsync($"echo \"[${{{name}:-}}]\""));
    }
}
