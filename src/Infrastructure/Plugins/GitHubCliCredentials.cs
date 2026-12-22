using System.Diagnostics;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Lets git use a logged-in GitHub CLI for <c>https://github.com</c>. Pushing over HTTPS otherwise fails on a missing or
/// stale stored token while <c>gh</c> is signed in and could have answered, which is what <c>gh auth setup-git</c> sets up.
/// The commands fuseraft starts get it as git config in their environment, so the user's files aren't changed and the
/// token goes from <c>gh</c> to git without passing through fuseraft. Off with <c>FUSERAFT_GH_CREDENTIALS=0</c>.
/// </summary>
internal static class GitHubCliCredentials
{
    internal const string OptOutEnvVar = "FUSERAFT_GH_CREDENTIALS";
    internal const string Url = "https://github.com";

    private static readonly TimeSpan Recheck = TimeSpan.FromMinutes(5);
    private static readonly Lock Gate = new();
    private static (string? Gh, DateTimeOffset At)? _cached;

    /// <summary>The <c>gh</c> to use when it's logged in to github.com, or null. Replaceable for tests.</summary>
    internal static Func<string?> Probe { get; set; } = ProbeGh;

    /// <summary>Adds the helper to <paramref name="startInfo"/>'s git config, after any the environment already has.</summary>
    internal static void Apply(ProcessStartInfo startInfo)
    {
        if (Environment.GetEnvironmentVariable(OptOutEnvVar) is "0" or "false") return;
        if (LoggedInGh() is not { } gh) return;

        var env = startInfo.Environment;
        var count = int.TryParse(env.TryGetValue("GIT_CONFIG_COUNT", out var c) ? c : null, out var n) && n >= 0 ? n : 0;
        // An empty helper clears the ones git's config files set for github.com, such as a stale stored token's.
        env[$"GIT_CONFIG_KEY_{count}"]       = $"credential.{Url}.helper";
        env[$"GIT_CONFIG_VALUE_{count}"]     = "";
        env[$"GIT_CONFIG_KEY_{count + 1}"]   = $"credential.{Url}.helper";
        env[$"GIT_CONFIG_VALUE_{count + 1}"] = $"!'{gh.Replace("'", "'\\''")}' auth git-credential";
        env["GIT_CONFIG_COUNT"]              = (count + 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static void Forget()
    {
        lock (Gate) _cached = null;
    }

    private static string? LoggedInGh()
    {
        lock (Gate)
        {
            if (_cached is { } c && DateTimeOffset.UtcNow - c.At < Recheck) return c.Gh;
            string? gh;
            try { gh = Probe(); } catch (Exception) { gh = null; }
            _cached = (gh, DateTimeOffset.UtcNow);
            return gh;
        }
    }

    // `gh auth token` reads the login locally, without a network call. Its output, the token, is read and dropped.
    private static string? ProbeGh()
    {
        var gh = FindOnPath(OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        if (gh is null) return null;
        var psi = new ProcessStartInfo(gh)
        {
            ArgumentList = { "auth", "token", "--hostname", "github.com" },
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        using var p = Process.Start(psi);
        if (p is null) return null;
        p.StandardInput.Close();
        var drain = Task.WhenAll(p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        if (!p.WaitForExit(5_000))
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
            return null;
        }
        drain.Wait(1_000);
        return p.ExitCode == 0 ? gh : null;
    }

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists);
}
