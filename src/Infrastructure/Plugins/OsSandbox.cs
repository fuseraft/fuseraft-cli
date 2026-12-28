using System.Text;
using fuseraft.Core;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Runs shell commands under the operating system's own sandbox: bubblewrap on Linux, Seatbelt (<c>sandbox-exec</c>)
/// on macOS. The filesystem is read-only except the workspace, included folders and temp; credential folders are
/// hidden; the network is off unless asked for.
/// </summary>
public sealed class OsSandbox
{
    private readonly string _workspace;
    private readonly Func<IReadOnlyList<string>> _extraRoots;
    private readonly string _home;
    private readonly string? _runtimeDir;
    private readonly IReadOnlyList<string> _hidden;

    public bool Network { get; }

    /// <summary>Folders under home a command never needs and shouldn't see: keys, cloud credentials, tokens.</summary>
    internal static readonly string[] HiddenHomeFolders =
    [
        ".ssh", ".gnupg", ".aws", ".azure", ".config/gcloud", ".kube", ".docker", ".config/gh", ".password-store",
        ".local/share/keyrings", ".mozilla", ".config/google-chrome", ".config/chromium",
    ];

    /// <summary>Files under home that hold secrets: fuseraft's own key and settings, and package-manager tokens.</summary>
    internal static readonly string[] HiddenHomeFiles = [".netrc", ".npmrc", ".pypirc", ".git-credentials", ".fuseraft/.key", ".fuseraft/settings.json"];

    /// <param name="hidden">More files or folders the program must not see, such as workspace files under a deny rule.</param>
    public OsSandbox(string workspace, bool network, Func<IReadOnlyList<string>>? extraRoots = null, string? home = null, string? runtimeDir = null,
        IReadOnlyList<string>? hidden = null)
    {
        _hidden = hidden ?? [];
        _workspace = Path.GetFullPath(workspace);
        Network = network;
        _extraRoots = extraRoots ?? (() => []);
        _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _runtimeDir = runtimeDir ?? Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
    }

    /// <summary>Why the sandbox can't run here, or null when it can.</summary>
    public static string? Unavailable()
    {
        if (OperatingSystem.IsLinux())
            return FindOnPath("bwrap") is null ? "--sandbox os needs bubblewrap (bwrap) on Linux: install the bubblewrap package." : null;
        if (OperatingSystem.IsMacOS())
            return File.Exists("/usr/bin/sandbox-exec") ? null : "--sandbox os needs /usr/bin/sandbox-exec, which this macOS doesn't have.";
        return "--sandbox os runs on Linux and macOS. On Windows, use --sandbox container inside WSL.";
    }

    public string Describe() =>
        $"{(OperatingSystem.IsMacOS() ? "Seatbelt" : "bubblewrap")} · writes only here{(_extraRoots().Count > 0 ? " and included folders" : "")} · {(Network ? "network on" : "no network")}";

    /// <summary>The command line that runs <paramref name="program"/> inside the sandbox.</summary>
    public (string Program, List<string> Args) Wrap(string program, IEnumerable<string> args, string workingDirectory)
    {
        if (OperatingSystem.IsMacOS())
            return ("/usr/bin/sandbox-exec", ["-p", SeatbeltProfile(), "--", program, .. args]);
        return ("bwrap", [.. BwrapArgs(workingDirectory), "--", program, .. args]);
    }

    private IEnumerable<string> Writable() =>
        new[] { _workspace }.Concat(_extraRoots()).Select(Path.GetFullPath).Where(p => Directory.Exists(p) || File.Exists(p)).Distinct();

    private IEnumerable<string> Hidden() => _hidden.Select(Path.GetFullPath).Distinct();

    /// <summary>bubblewrap's arguments, before <c>--</c>: later mounts win over earlier ones.</summary>
    private static readonly string[] TempFolders = ["/tmp", "/var/tmp"];

    internal List<string> BwrapArgs(string workingDirectory)
    {
        // No --die-with-parent: its signal follows the .NET thread that started bwrap, and the thread pool retires
        // threads, so it killed running commands. ProcessHelper kills the tree on timeout and cancel instead.
        var a = new List<string> { "--new-session", "--unshare-all" };
        if (Network) a.Add("--share-net");
        a.AddRange(["--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc"]);
        // Only where the folder exists: under a read-only root, as inside another sandbox or a slim container, bwrap can't make one.
        foreach (var temp in TempFolders.Where(Directory.Exists)) a.AddRange(["--tmpfs", temp]);

        // The session bus and keyring sockets live here; through them a command could ask for stored keys.
        if (_runtimeDir is { Length: > 0 } run && Directory.Exists(run)) a.AddRange(["--tmpfs", run]);
        foreach (var folder in HiddenHomeFolders.Select(f => Path.Combine(_home, f)).Where(Directory.Exists))
            a.AddRange(["--tmpfs", folder]);
        foreach (var file in HiddenHomeFiles.Select(f => Path.Combine(_home, f)).Where(File.Exists))
            a.AddRange(["--ro-bind", "/dev/null", file]);

        foreach (var dir in Writable()) a.AddRange(["--bind", dir, dir]);
        // shell_run_script's files, written outside before the command runs.
        Directory.CreateDirectory(FuseraftPaths.SystemTempRoot);
        a.AddRange(["--bind", FuseraftPaths.SystemTempRoot, FuseraftPaths.SystemTempRoot]);
        // After the writable binds, so a secret inside the workspace stays hidden.
        foreach (var path in Hidden())
            if (Directory.Exists(path)) a.AddRange(["--tmpfs", path]);
            else if (File.Exists(path)) a.AddRange(["--ro-bind", "/dev/null", path]);
        a.AddRange(["--chdir", Path.GetFullPath(workingDirectory)]);
        return a;
    }

    /// <summary>The Seatbelt profile: reads allowed but secrets, writes only to the workspace and temp, network as asked.</summary>
    internal string SeatbeltProfile()
    {
        static string Q(string path) => "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var sb = new StringBuilder();
        sb.AppendLine("(version 1)");
        sb.AppendLine("(allow default)");
        if (!Network) sb.AppendLine("(deny network* (remote ip))");
        sb.AppendLine("(deny file-write*)");
        sb.Append("(allow file-write*");
        foreach (var dir in Writable()) sb.Append($" (subpath {Q(dir)})");
        sb.Append($" (subpath {Q(FuseraftPaths.SystemTempRoot)})");
        sb.AppendLine(" (subpath \"/private/tmp\") (subpath \"/private/var/folders\") (literal \"/dev/null\") (literal \"/dev/tty\") (regex #\"^/dev/fd/\"))");
        sb.Append("(deny file-read*");
        foreach (var folder in HiddenHomeFolders) sb.Append($" (subpath {Q(Path.Combine(_home, folder))})");
        foreach (var file in HiddenHomeFiles) sb.Append($" (literal {Q(Path.Combine(_home, file))})");
        sb.Append($" (subpath {Q(Path.Combine(_home, "Library", "Keychains"))})");
        foreach (var path in Hidden()) sb.Append($" (subpath {Q(path)})");
        sb.AppendLine(")");
        if (_hidden.Count > 0)
        {
            sb.Append("(deny file-write*");
            foreach (var path in Hidden()) sb.Append($" (subpath {Q(path)})");
            sb.AppendLine(")");
        }
        // The keychain daemon: without this a command could read stored passwords through `security`.
        sb.AppendLine("(deny mach-lookup (global-name \"com.apple.SecurityServer\") (global-name \"com.apple.securityd.xpc\"))");
        return sb.ToString();
    }

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
}
