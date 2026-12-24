namespace fuseraft.Infrastructure.Browser;

/// <summary>Finds a Chromium-based browser: the configured one, then PATH, the usual install folders, and Playwright's cache.</summary>
public static class ChromeLocator
{
    static readonly string[] PathNames = ["chromium", "chromium-browser", "google-chrome", "google-chrome-stable", "chrome", "microsoft-edge", "microsoft-edge-stable", "brave-browser"];

    public static string? Find(string? configured, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? configured : null;
        foreach (var name in PathNames)
            if (OnPath(name, env) is { } found) return found;
        foreach (var path in InstallFolders(env))
            if (File.Exists(path)) return path;
        return Playwright(env);
    }

    static IEnumerable<string> InstallFolders(Func<string, string?> env)
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
            yield return "/Applications/Chromium.app/Contents/MacOS/Chromium";
            yield return "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge";
            yield return "/Applications/Brave Browser.app/Contents/MacOS/Brave Browser";
        }
        else if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { env("ProgramFiles"), env("ProgramFiles(x86)"), env("LOCALAPPDATA") }.OfType<string>())
            {
                yield return Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
                yield return Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
                yield return Path.Combine(root, "Chromium", "Application", "chrome.exe");
            }
        }
        else
        {
            yield return "/usr/bin/chromium";
            yield return "/usr/bin/google-chrome";
            yield return "/snap/bin/chromium";
        }
    }

    // Playwright's own downloads (npx playwright install chromium): the newest headless shell, else the newest full Chromium.
    internal static string? Playwright(Func<string, string?> env)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cache = env("PLAYWRIGHT_BROWSERS_PATH") is { Length: > 0 } custom ? custom
            : OperatingSystem.IsWindows() ? Path.Combine(env("LOCALAPPDATA") ?? home, "ms-playwright")
            : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Caches", "ms-playwright")
            : Path.Combine(home, ".cache", "ms-playwright");
        if (!Directory.Exists(cache)) return null;
        string[] candidates = OperatingSystem.IsWindows()
            ? ["chrome-headless-shell-win64/chrome-headless-shell.exe", "chrome-win64/chrome.exe", "chrome-win/chrome.exe"]
            : OperatingSystem.IsMacOS()
            ? ["chrome-headless-shell-mac-arm64/chrome-headless-shell", "chrome-headless-shell-mac-x64/chrome-headless-shell",
               "chrome-mac-arm64/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing", "chrome-mac/Chromium.app/Contents/MacOS/Chromium"]
            : ["chrome-headless-shell-linux64/chrome-headless-shell", "chrome-linux64/chrome", "chrome-linux/chrome", "chrome-linux/headless_shell"];
        var dirs = Directory.GetDirectories(cache)
            .Select(d => (Dir: d, Name: Path.GetFileName(d)))
            .Where(d => d.Name.StartsWith("chromium", StringComparison.Ordinal))
            .OrderByDescending(d => d.Name.StartsWith("chromium_headless_shell", StringComparison.Ordinal))
            .ThenByDescending(d => int.TryParse(d.Name[(d.Name.LastIndexOf('-') + 1)..], out var v) ? v : 0);
        foreach (var (dir, _) in dirs)
            foreach (var candidate in candidates)
                if (File.Exists(Path.Combine(dir, candidate))) return Path.Combine(dir, candidate);
        return null;
    }

    static string? OnPath(string name, Func<string, string?> env)
    {
        var path = env("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        var names = OperatingSystem.IsWindows() ? new[] { name + ".exe", name } : [name];
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var n in names)
            {
                var full = Path.Combine(dir, n);
                if (File.Exists(full)) return full;
            }
        return null;
    }
}
