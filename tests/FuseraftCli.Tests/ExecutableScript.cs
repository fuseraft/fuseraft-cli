using System.Diagnostics;

namespace FuseraftCli.Tests;

/// <summary>Writes a shell script that a test can run straight away.</summary>
internal static class ExecutableScript
{
    // Written by a child sh, not this process: a write handle here could be inherited by a process another test
    // forks at that moment, and running the script would fail with "Text file busy" until that child execs.
    public static string Write(string path, string body)
    {
        var text = "#!/bin/sh\n" + body;
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, text);
            return path;
        }
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true };
        foreach (var arg in new[] { "-c", "cat > \"$1\" && chmod 700 \"$1\"", "sh", path })
            psi.ArgumentList.Add(arg);
        using var writer = Process.Start(psi)!;
        writer.StandardInput.Write(text);
        writer.StandardInput.Close();
        writer.WaitForExit();
        Assert.Equal(0, writer.ExitCode);
        return path;
    }
}
