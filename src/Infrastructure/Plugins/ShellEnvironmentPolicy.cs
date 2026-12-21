using System.Text.RegularExpressions;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Which of this machine's environment variables the shell tools' commands inherit (<c>shell.inheritEnv</c>,
/// <c>shell.excludeEnv</c>, <c>shell.excludeSecretEnv</c>). Hiding a secret in a command's output doesn't stop the
/// command itself from sending <c>$API_KEY</c> somewhere; leaving the variable out does.
/// </summary>
public sealed class ShellEnvironmentPolicy
{
    // Enough to find and run programs, and to keep locale and temp folders working, on Unix and Windows.
    private static readonly HashSet<string> CoreNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "USER", "LOGNAME", "SHELL", "TERM", "TMPDIR", "TMP", "TEMP", "LANG", "LANGUAGE", "TZ", "PWD",
        "SystemRoot", "SystemDrive", "windir", "ComSpec", "PATHEXT", "USERPROFILE", "USERNAME", "HOMEDRIVE", "HOMEPATH",
        "APPDATA", "LOCALAPPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles",
        "CommonProgramFiles(x86)", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "OS", "PSModulePath",
        // fuseraft's own UTF-8 settings for child processes (ProcessHelper.PreferUtf8).
        "PYTHONIOENCODING", "PYTHONUTF8",
    };

    private readonly bool _coreOnly;
    private readonly bool _excludeSecrets;
    private readonly List<Regex> _exclude;

    public ShellEnvironmentPolicy(bool coreOnly = false, IReadOnlyList<string>? exclude = null, bool excludeSecrets = false)
    {
        _coreOnly       = coreOnly;
        _excludeSecrets = excludeSecrets;
        _exclude        = [.. (exclude ?? []).Where(p => p.Trim().Length > 0).Select(Glob)];
    }

    /// <summary>Whether commands inherit every variable, as they did before the policy existed.</summary>
    public bool InheritsEverything => !_coreOnly && !_excludeSecrets && _exclude.Count == 0;

    /// <summary>Whether a variable named <paramref name="name"/> reaches commands.</summary>
    public bool Allows(string name)
    {
        if (_coreOnly && !CoreNames.Contains(name) && !name.StartsWith("LC_", StringComparison.OrdinalIgnoreCase)) return false;
        if (_excludeSecrets && EnvSecretMasker.IsSensitiveName(name)) return false;
        return !_exclude.Any(p => p.IsMatch(name));
    }

    /// <summary>Removes from <paramref name="environment"/> what commands mustn't see, keeping the names in <paramref name="keep"/>.</summary>
    public void Apply(IDictionary<string, string?> environment, IReadOnlyCollection<string>? keep = null)
    {
        if (InheritsEverything) return;
        foreach (var name in environment.Keys.ToList())
            if (!Allows(name) && keep?.Contains(name, StringComparer.OrdinalIgnoreCase) != true)
                environment.Remove(name);
    }

    private static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern.Trim()).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
