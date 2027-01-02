using System.Collections.Concurrent;
using fuseraft.Core;
using fuseraft.Core.Models.Config;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>Runs the container CLI; a fake stands in for it in tests.</summary>
internal interface IContainerCli
{
    bool IsInstalled(string program);

    Task<ProcessResult> RunAsync(string program, IReadOnlyList<string> args, int timeoutSeconds,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default);
}

internal sealed class ProcessContainerCli : IContainerCli
{
    public bool IsInstalled(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, program)));

    public Task<ProcessResult> RunAsync(string program, IReadOnlyList<string> args, int timeoutSeconds,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default) =>
        ProcessHelper.RunAsync(program, args, timeoutSeconds: timeoutSeconds, extraEnvironment: environment, cancellationToken: cancellationToken);
}

/// <summary>The shell container couldn't run a command; the message says why and what to do.</summary>
internal sealed class ContainerSandboxException(string message) : Exception(message);

public enum ContainerShellStatus { NotStarted, Starting, Running, Failed, Stopped }

/// <summary>
/// One long-lived container per session that the shell tools run their commands in (podman, else docker). The workspace
/// and the session's temp folder are bind-mounted at their own paths, so paths in output match the host's and files the
/// commands change are the workspace's own. No network unless configured. Removed at exit, and a container a crashed
/// session left behind is removed the next time one starts.
/// </summary>
public sealed class ContainerShell : IDisposable
{
    internal const string SandboxLabel = "fuseraft.sandbox";
    internal const string Home         = "/tmp/fuseraft-home";
    private  const string JobDir       = "/tmp/fuseraft-jobs";

    // Records the command's PID under its tag: killing `podman exec` on the host leaves the command running in the
    // container, so a timeout or Ctrl+C stops it from inside (KillTree).
    internal const string Wrapper =
        "f=" + JobDir + "/$0; mkdir -p " + JobDir + "; echo $$ > \"$f\"; \"$@\"; s=$?; rm -f \"$f\"; exit $s";

    // Kills a tagged command and every process under it. /proc instead of ps, which slim images don't have.
    internal const string KillTree =
        "f=" + JobDir + "/$0; [ -f \"$f\" ] || exit 0; root=$(cat \"$f\"); rm -f \"$f\"; all=$root; pids=$root\n" +
        "while [ -n \"$pids\" ]; do next=\n" +
        "  for s in /proc/[0-9]*/stat; do read -r t < \"$s\" 2>/dev/null || continue\n" +
        "    p=${t%% *}; t=${t##*) }; set -- $t\n" +
        "    for q in $pids; do [ \"$2\" = \"$q\" ] && next=\"$next $p\"; done\n" +
        "  done; all=\"$all $next\"; pids=$next\n" +
        "done; kill -9 $all 2>/dev/null; exit 0";

    private const string KeepAlive = "trap 'exit 0' TERM; while :; do sleep 3600 & wait $!; done";

    private readonly IContainerCli _cli;
    private readonly ShellContainerConfig _config;
    private readonly Func<IReadOnlyList<string>> _extraRoots;
    private readonly Action<string>? _notify;
    private readonly ContainerOwners _owners;
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, byte> _foreground = new();
    private Task<bool>? _start;
    private IReadOnlyList<string> _mounted = [];
    private ContainerRuntime? _runtime;
    private int _disposed;

    /// <param name="workspace">The folder mounted read-write, and where commands run by default.</param>
    /// <param name="extraRoots">More folders the session may use (<c>--include</c>); mounted too, and the container restarts to add one.</param>
    /// <param name="notify">Told what the user should know while it starts: an image pull can take minutes.</param>
    public ContainerShell(string workspace, ShellContainerConfig? config = null, Func<IReadOnlyList<string>>? extraRoots = null, Action<string>? notify = null)
        : this(workspace, config, extraRoots, notify, new ProcessContainerCli()) { }

    internal ContainerShell(string workspace, ShellContainerConfig? config, Func<IReadOnlyList<string>>? extraRoots, Action<string>? notify, IContainerCli cli,
        ContainerOwners? owners = null)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The shell container runs on Linux and macOS. On Windows, run fuseraft inside WSL.");

        _cli        = cli;
        _config     = config ?? new ShellContainerConfig();
        _extraRoots = extraRoots ?? (() => []);
        _notify     = notify;
        Workspace   = Path.GetFullPath(workspace);
        (Image, ImageReason, GeneralImage) = SandboxImages.Choose(_config.Image, Workspace);
        SharedTempDir = FuseraftPaths.NewTempDir();
        _owners = owners ?? ContainerOwners.Default;
        ProcessHelper.KillingRunning += OnKillingRunning;
    }

    public string Workspace { get; }
    public string Image { get; }

    /// <summary>Why <see cref="Image"/> was chosen: "configured", the dev container file, or why neither applied.</summary>
    public string ImageReason { get; }

    /// <summary>Whether <see cref="Image"/> is the general fallback, which has no language toolchains.</summary>
    public bool GeneralImage { get; }

    internal const string ChooseImageHint =
        "set an image with --sandbox-image, repl.sandboxImage, or shellContainer.image in a team file, or name one in .devcontainer/devcontainer.json";

    public bool Network => _config.Network;

    /// <summary>A host folder mounted at the same path, for files both the tools and the commands use (scripts, probes).</summary>
    public string SharedTempDir { get; }

    public string? Runtime => _runtime?.Program;
    public string? Name { get; private set; }
    public ContainerShellStatus Status { get; private set; } = ContainerShellStatus.NotStarted;
    public string? Error { get; private set; }

    /// <summary><c>bash</c> when the image has it, else <c>sh</c>.</summary>
    public string Shell { get; private set; } = "sh";

    /// <summary>Whether background jobs are running in the container, which a restart would end. Set by the shell plugin.</summary>
    internal Func<bool> JobsRunning { get; set; } = () => false;

    /// <summary>Starts the container without waiting, so an image pull is under way before the first command.</summary>
    public void StartInBackground() => _ = EnsureStartedAsync();

    /// <summary>Runs <paramref name="command"/> with the container's shell.</summary>
    internal Task<ProcessResult> RunCommandAsync(string command, string? workingDirectory, int timeoutSeconds, IReadOnlyDictionary<string, string>? env, CancellationToken cancellationToken) =>
        RunAsync(shell => [shell, "-c", command], workingDirectory, timeoutSeconds, env, cancellationToken);

    /// <summary>Runs the script at <paramref name="path"/>, which must be under <see cref="SharedTempDir"/> or a mounted folder.</summary>
    internal Task<ProcessResult> RunScriptFileAsync(string path, string? workingDirectory, int timeoutSeconds, IReadOnlyDictionary<string, string>? env, CancellationToken cancellationToken) =>
        RunAsync(shell => [shell, path], workingDirectory, timeoutSeconds, env, cancellationToken);

    /// <summary>Runs <paramref name="program"/> with its arguments as they are.</summary>
    internal Task<ProcessResult> RunProgramAsync(string program, IReadOnlyList<string> args, string? workingDirectory, int timeoutSeconds, IReadOnlyDictionary<string, string>? env, CancellationToken cancellationToken) =>
        RunAsync(_ => [program, .. args], workingDirectory, timeoutSeconds, env, cancellationToken);

    /// <summary>The program and arguments that run <paramref name="command"/> in the container as <paramref name="tag"/>, for a background job.</summary>
    internal async Task<(string Program, List<string> Args)> PrepareBackgroundAsync(string tag, string command, string? workingDirectory, IReadOnlyDictionary<string, string>? env) =>
        await PrepareAsync(shell => [shell, "-c", command], tag, workingDirectory, env, CancellationToken.None);

    /// <summary>Stops the command running as <paramref name="tag"/> and everything it started.</summary>
    internal async Task KillAsync(string tag)
    {
        if (Runtime is not { } runtime || Name is not { } name) return;
        try { await _cli.RunAsync(runtime, ["exec", name, "sh", "-c", KillTree, tag], 15); }
        catch (Exception) { /* the container may be gone */ }
    }

    /// <summary>What <c>/sandbox</c> and the banner say about it.</summary>
    public string Describe() => Status switch
    {
        ContainerShellStatus.Failed  => $"container couldn't start: {Error}",
        ContainerShellStatus.Stopped => "container stopped",
        _ => $"{Runtime ?? "container"} · {Image} · {(Network ? "network on" : "no network")}" +
             (Status == ContainerShellStatus.Running ? string.Empty : " · starting"),
    };

    private async Task<ProcessResult> RunAsync(Func<string, IReadOnlyList<string>> argv, string? workingDirectory, int timeoutSeconds, IReadOnlyDictionary<string, string>? env, CancellationToken cancellationToken)
    {
        var tag = Guid.NewGuid().ToString("N");
        (string Program, List<string> Args) exec;
        try { exec = await PrepareAsync(argv, tag, workingDirectory, env, cancellationToken); }
        catch (ContainerSandboxException ex) { return new ProcessResult(string.Empty, PluginResult.Error(ex.Message), -1); }

        _foreground[tag] = 0;
        try
        {
            var result = await _cli.RunAsync(exec.Program, exec.Args, timeoutSeconds, cancellationToken: cancellationToken);
            // -1 is a timeout (or a client that never started): the command may still be running inside.
            if (result.ExitCode == -1) await KillAsync(tag);
            return result;
        }
        catch (OperationCanceledException)
        {
            await KillAsync(tag);
            throw;
        }
        finally { _foreground.TryRemove(tag, out _); }
    }

    private async Task<(string Program, List<string> Args)> PrepareAsync(Func<string, IReadOnlyList<string>> argv, string tag, string? workingDirectory, IReadOnlyDictionary<string, string>? env, CancellationToken cancellationToken)
    {
        if (!await EnsureStartedAsync().WaitAsync(cancellationToken))
            throw new ContainerSandboxException(
                $"The shell container isn't running, so the command wasn't run: {Error} " +
                "Commands never run outside it. Tell the user what's wrong; they can fix it and start a new session.");

        await RemountIfNeededAsync(cancellationToken);

        var directory = Path.GetFullPath(workingDirectory ?? Workspace);
        if (!_mounted.Any(root => IsUnder(directory, root)))
            throw new ContainerSandboxException(
                $"{directory} isn't mounted in the shell container (mounted: {string.Join(", ", _mounted)}). " +
                "Run the command in one of those folders.");

        return (Runtime!, ExecArgs(Name!, tag, argv(Shell), directory, env));
    }

    private Task<bool> EnsureStartedAsync()
    {
        lock (_lock) return _start ??= StartAsync(previous: null);
    }

    private async Task RemountIfNeededAsync(CancellationToken cancellationToken)
    {
        Task<bool> restart;
        lock (_lock)
        {
            var roots = Roots();
            if (roots.SequenceEqual(_mounted, StringComparer.Ordinal) || JobsRunning() || !_foreground.IsEmpty) return;
            var added = roots.Except(_mounted, StringComparer.Ordinal).ToList();
            _notify?.Invoke($"Restarting the shell container to mount {string.Join(", ", added)}.");
            restart = _start = StartAsync(previous: Name);
        }
        await restart.WaitAsync(cancellationToken);
    }

    private async Task<bool> StartAsync(string? previous)
    {
        Status = ContainerShellStatus.Starting;
        try
        {
            if (previous is not null && _runtime is not null)
                await _runtime.RemoveAsync(previous, _owners);
            else
            {
                _runtime = await ContainerRuntime.PickAsync(_cli, _config.Runtime);
                if (_runtime.OldFormatNotice(await _runtime.ReapAsync(SandboxLabel, _owners)) is { } notice) _notify?.Invoke(notice);
                await _runtime.EnsureImageAsync(Image, () =>
                    _notify?.Invoke($"Pulling {Image} for the shell container. The first pull can take a few minutes."));
                if (GeneralImage)
                    _notify?.Invoke($"The shell container runs {Image}, a general image without language toolchains ({ImageReason}). For your project's tools, {ChooseImageHint}.");
            }

            var mounts = Roots();
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["HOME"] = Home };
            foreach (var path in mounts.Append(SharedTempDir))
                if (path.Contains(',') || path.Contains(':'))
                    throw new ContainerSandboxException($"The folder {path} can't be mounted: its path has a comma or a colon.");

            var name = $"fuseraft-sandbox-{Guid.NewGuid():N}"[..29];
            _owners.Started(name);
            var run = await _runtime.RunAsync(RunArgs(name, Image, Network, await _runtime.UserArgsAsync(), [.. mounts, SharedTempDir], env, Workspace, _owners.Label), 120);
            if (run.ExitCode != 0)
            {
                // A failed run can still leave the container created.
                await _runtime.RemoveAsync(name, _owners);
                throw new ContainerSandboxException($"{Runtime} couldn't start {Image}: {ContainerRuntime.Tail(run.Stderr)}");
            }
            Name = name;
            _mounted = mounts;

            var setup = await _runtime.RunAsync(["exec", name, "sh", "-c", $"mkdir -p {Home} {JobDir}; command -v bash"], 60);
            Shell = setup.ExitCode == 0 && setup.Stdout.Trim().Length > 0 ? "bash" : "sh";

            if (Volatile.Read(ref _disposed) == 1)
            {
                await _runtime.RemoveAsync(name, _owners);
                Status = ContainerShellStatus.Stopped;
                return false;
            }
            Status = ContainerShellStatus.Running;
            return true;
        }
        catch (ContainerSandboxException ex)
        {
            Error  = ex.Message;
            Status = ContainerShellStatus.Failed;
            return false;
        }
    }

    internal static List<string> RunArgs(string name, string image, bool network, IReadOnlyList<string> userArgs,
        IReadOnlyList<string> mounts, IReadOnlyDictionary<string, string> env, string workdir, string owner)
    {
        // label=disable instead of relabelling (:z), which would rewrite the SELinux labels on the user's own files.
        List<string> args = ["run", "-d", "--rm", "--init", "--name", name,
            "--label", $"{SandboxLabel}=1", "--label", $"{ContainerRuntime.OwnerLabel}={owner}",
            "--security-opt", "label=disable"];
        if (!network) args.AddRange(["--network", "none"]);
        args.AddRange(userArgs);
        foreach (var (key, value) in env) args.AddRange(["-e", $"{key}={value}"]);
        foreach (var path in mounts) args.AddRange(["--mount", $"type=bind,source={path},target={path}"]);
        args.AddRange(["-w", workdir, "--entrypoint", "sh", image, "-c", KeepAlive]);
        return args;
    }

    internal static List<string> ExecArgs(string container, string tag, IReadOnlyList<string> argv, string directory, IReadOnlyDictionary<string, string>? env)
    {
        List<string> args = ["exec", "-w", directory];
        foreach (var (key, value) in env ?? new Dictionary<string, string>()) args.AddRange(["-e", $"{key}={value}"]);
        args.AddRange([container, "sh", "-c", Wrapper, tag]);
        args.AddRange(argv);
        return args;
    }

    // The workspace and each extra root, minus any inside another: the outer mount already covers it.
    private IReadOnlyList<string> Roots()
    {
        var roots = new[] { Workspace }.Concat(_extraRoots().Select(Path.GetFullPath))
            .Select(r => r.TrimEnd('/') is { Length: > 0 } t ? t : "/")
            .Distinct(StringComparer.Ordinal).ToList();
        return [.. roots.Where(r => !roots.Any(other => other != r && IsUnder(r, other)))];
    }

    internal static bool IsUnder(string path, string root) =>
        path == root || root == "/" || path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);

    private void OnKillingRunning()
    {
        foreach (var tag in _foreground.Keys) _ = KillAsync(tag);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        ProcessHelper.KillingRunning -= OnKillingRunning;
        if (_runtime is { } runtime && Name is { } name)
        {
            try { runtime.RemoveAsync(name, _owners).GetAwaiter().GetResult(); }
            catch (Exception) { /* reaped by the next session */ }
        }
        Status = ContainerShellStatus.Stopped;
        try { Directory.Delete(SharedTempDir, recursive: true); } catch (Exception) { /* best effort */ }
    }
}
