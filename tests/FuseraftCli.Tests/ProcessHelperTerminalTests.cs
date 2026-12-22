using System.Diagnostics;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

/// <summary><see cref="ProcessHelper.DetachFromTerminal(ProcessStartInfo)"/>: commands never reach fuseraft's terminal.</summary>
public sealed class ProcessHelperTerminalTests
{
    [Fact]
    public void A_command_runs_through_setsid_with_its_arguments_kept()
    {
        var list = new ProcessStartInfo("git") { ArgumentList = { "push", "-u", "origin" } };
        ProcessHelper.DetachFromTerminal(list, "/usr/bin/setsid");
        Assert.Equal("/usr/bin/setsid", list.FileName);
        Assert.Equal(["--wait", "git", "push", "-u", "origin"], list.ArgumentList);

        var raw = new ProcessStartInfo("/opt/my tools/x", "-c \"a b\"");
        ProcessHelper.DetachFromTerminal(raw, "/usr/bin/setsid");
        Assert.Equal("--wait \"/opt/my tools/x\" -c \"a b\"", raw.Arguments);

        var none = new ProcessStartInfo("git") { ArgumentList = { "status" } };
        ProcessHelper.DetachFromTerminal(none, setsid: null);
        Assert.Equal(("git", "status"), (none.FileName, Assert.Single(none.ArgumentList)));
    }

    [Fact]
    public void Git_is_told_not_to_prompt_unless_the_caller_said_otherwise()
    {
        var plain = new ProcessStartInfo("git");
        ProcessHelper.DetachFromTerminal(plain, setsid: null);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_TERMINAL_PROMPT")))
            Assert.Equal("0", plain.Environment["GIT_TERMINAL_PROMPT"]);

        var set = new ProcessStartInfo("git") { Environment = { ["GIT_TERMINAL_PROMPT"] = "1" } };
        ProcessHelper.DetachFromTerminal(set, setsid: null);
        Assert.Equal("1", set.Environment["GIT_TERMINAL_PROMPT"]);
    }

    [Fact]
    public async Task On_Linux_a_command_has_a_session_of_its_own_and_keeps_its_exit_code()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/setsid") && !File.Exists("/bin/setsid")) return;

        var r = await ProcessHelper.RunAsync("/bin/sh", ["-c", "echo \"$$ $(ps -o sid= -p $$)\"; exit 3"], timeoutSeconds: 30);

        Assert.Equal(3, r.ExitCode);
        var ids = r.Stdout.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(ids[0], ids[1]);
    }
}
