using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using fuseraft.Core;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Gives agents Docker-backed code execution with two modes:
///
/// <list type="bullet">
///   <item><b>Sandboxed one-shot</b> — each call runs in a fresh, isolated container
///   (<c>--network none</c>, memory + CPU capped, auto-removed).</item>
///   <item><b>REPL sessions</b> (Python and Node only) — accumulated code is replayed
///   with stdout suppressed each turn so variables and functions stay in scope, but
///   only the current turn's output is returned to the agent.</item>
/// </list>
///
/// Call <c>check_docker</c> first to confirm Docker is available.
/// </summary>
public sealed class CodeExecutionPlugin
{
    internal const string CodeRunLabel = "fuseraft.code-run";

    private readonly IContainerCli _cli;
    private readonly ContainerOwners? _owners;
    private readonly Lock _gate = new();
    private Task<ContainerRuntime>? _runtime;

    public CodeExecutionPlugin() : this(new ProcessContainerCli()) { }

    internal CodeExecutionPlugin(IContainerCli cli, ContainerOwners? owners = null) => (_cli, _owners) = (cli, owners);

    private ContainerOwners Owners => _owners ?? ContainerOwners.Default;

    // Language catalogue

    internal sealed record DockerLanguage(
        string Image,
        string Extension,
        string Command,
        bool SupportsRepl);

    // Images are fully qualified (docker.io/library/...) rather than bare (e.g. "bash:5.2").
    // A bare name is ambiguous under "short-name resolution" — Docker Engine defaults to
    // Docker Hub, but a podman-backed `docker` CLI (the default `docker` on Fedora/RHEL-family
    // hosts, and elsewhere via podman-docker) refuses to guess and fails outright without a TTY
    // to prompt, even though `docker info`/check_docker reports the daemon as available. The
    // fully-qualified form resolves identically on both, so it works everywhere real Docker does
    // plus everywhere only podman does.
    internal static DockerLanguage Language(string name) => Languages[name];

    private static readonly IReadOnlyDictionary<string, DockerLanguage> Languages =
        new Dictionary<string, DockerLanguage>(StringComparer.OrdinalIgnoreCase)
        {
            ["python"]     = new("docker.io/library/python:3.12-slim",   ".py", "python3 /code/script.py",                        true),
            ["py"]         = new("docker.io/library/python:3.12-slim",   ".py", "python3 /code/script.py",                        true),
            ["node"]       = new("docker.io/library/node:20-slim",       ".js", "node /code/script.js",                           true),
            ["javascript"] = new("docker.io/library/node:20-slim",       ".js", "node /code/script.js",                           true),
            ["js"]         = new("docker.io/library/node:20-slim",       ".js", "node /code/script.js",                           true),
            ["bash"]       = new("docker.io/library/bash:5.2",           ".sh", "bash /code/script.sh",                           false),
            ["sh"]         = new("docker.io/library/bash:5.2",           ".sh", "bash /code/script.sh",                           false),
            ["go"]         = new("docker.io/library/golang:1.23-alpine", ".go", "go run /code/script.go",                         false),
            ["rust"]       = new("docker.io/library/rust:1-slim",        ".rs", "sh -c 'rustc /code/script.rs -o /tmp/p && /tmp/p'", false),
        };

    // Docker resource limits applied to every container.
    private static readonly string[] DockerLimits = ["--network", "none", "--memory", "256m", "--cpus", "0.5"];

    // How long past the call's own timeout the code may run in the container if the client that should stop it is lost.
    private const int InnerLimitGraceSeconds = 10;

    // Sentinel used to separate accumulated (suppressed) output from new output.
    private const string Separator = "___FUSERAFT_REPL_SEP___";

    // Shared by every agent in the project; runtime state, so kept out of the project folder.
    private static string SessionFile =>
        FuseraftPaths.ExpandProjectPaths(FuseraftPaths.LocalCodeReplSessions, FuseraftPaths.ProjectSlug(Directory.GetCurrentDirectory()));

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly SemaphoreSlim _sessionLock = new(1, 1);

    // check_docker

    [Description("Verify Docker is installed and running.")]
    public async Task<string> CheckDockerAsync()
    {
        // Check the CLI is on PATH.
        var which = await ProcessHelper.RunAsync(
            OperatingSystem.IsWindows() ? "where" : "which", "docker");

        if (!which.Succeeded)
            return PluginResult.Fail("Docker CLI not found in PATH. Install Docker from https://docs.docker.com/get-docker/");

        // Check the daemon is reachable. `docker version --format '{{.Server.Version}}'` rather
        // than `docker info --format '{{.ServerVersion}}'`: both are standard on real Docker
        // Engine, but a podman-backed `docker` CLI (the default `docker` on Fedora/RHEL-family
        // hosts) emits a differently-shaped `info` struct with no top-level ServerVersion field
        // — that template fails outright (podman exits non-zero on the template error), so the
        // Engine-only form misreports a genuinely-running daemon as unreachable. `version
        // --format '{{.Server.Version}}'` resolves identically on both.
        var info = await ProcessHelper.RunAsync("docker", "version --format '{{.Server.Version}}'", timeoutSeconds: 10);

        return info.Succeeded
            ? PluginResult.Ok($"Docker is available. Server version: {info.Stdout.Trim()}")
            : PluginResult.Fail($"Docker CLI found but daemon is not running.\n{info.Stderr.Trim()}");
    }

    // sandbox_run

    [Description("Run a code snippet in an isolated Docker container. No state retained between calls.")]
    public async Task<string> SandboxRunAsync(
        [Description("Language: python, node, bash, go, rust.")] string language,
        [Description("Code to execute.")] string code,
        [Description("Timeout in seconds.")] int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        if (!Languages.TryGetValue(language, out var lang))
            return UnsupportedLanguage(language);

        return await RunInContainerAsync(lang, code, timeoutSeconds, cancellationToken);
    }

    // repl_start

    [Description("Start a REPL session (python or node). Returns a session ID.")]
    public async Task<string> ReplStartAsync(
        [Description("Language: python or node.")] string language)
    {
        if (!Languages.TryGetValue(language, out var lang) || !lang.SupportsRepl)
            return PluginResult.Error($"REPL sessions are only supported for python and node. Use sandbox_run for '{language}'.");

        var held0 = await LockSessionsAsync();
        try
        {
            var sessions = await LoadSessionsAsync();
            var id = Guid.NewGuid().ToString("N")[..8];

            sessions[id] = new ReplSession
            {
                Language        = language.ToLowerInvariant(),
                AccumulatedCode = string.Empty,
                CreatedAt       = DateTime.UtcNow,
                LastUsedAt      = DateTime.UtcNow
            };

            await SaveSessionsAsync(sessions);
            return PluginResult.Ok($"REPL session started.\nSession ID : {id}\nLanguage   : {language}\nUse repl_exec to run code in this session.");
        }
        finally
        {
            held0.Dispose();
        }
    }

    // repl_exec

    [Description("Execute code in a REPL session. Prior state (variables, imports) is retained.")]
    public async Task<string> ReplExecAsync(
        [Description("Session ID.")] string sessionId,
        [Description("Code to execute.")] string code,
        [Description("Timeout in seconds.")] int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        Dictionary<string, ReplSession> sessions;
        ReplSession? session;

        var held1 = await LockSessionsAsync();
        try
        {
            sessions = await LoadSessionsAsync();

            if (!sessions.TryGetValue(sessionId, out session))
                return PluginResult.Error($"Session '{sessionId}' not found. Use repl_start to create one.");

            if (!Languages.TryGetValue(session.Language, out _))
                return PluginResult.Error($"Unknown language '{session.Language}' in session.");
        }
        finally
        {
            held1.Dispose();
        }

        if (!Languages.TryGetValue(session.Language, out var lang))
            return PluginResult.Error($"Unknown language '{session.Language}' in session.");

        var script = BuildReplScript(session.Language, session.AccumulatedCode, code);
        var result = await RunInContainerAsync(lang, script, timeoutSeconds, cancellationToken);

        // Extract only the output produced after the separator.
        var output = ExtractNewOutput(result);

        var held2 = await LockSessionsAsync();
        try
        {
            // Re-read to avoid overwriting concurrent changes, then update this session.
            sessions = await LoadSessionsAsync();
            if (sessions.TryGetValue(sessionId, out var latest))
            {
                latest.AccumulatedCode = string.IsNullOrWhiteSpace(latest.AccumulatedCode)
                    ? code
                    : latest.AccumulatedCode + "\n" + code;
                latest.LastUsedAt = DateTime.UtcNow;
            }
            await SaveSessionsAsync(sessions);
        }
        finally
        {
            held2.Dispose();
        }

        return output;
    }

    // repl_reset

    [Description("Clear accumulated code in a REPL session without ending it.")]
    public async Task<string> ReplResetAsync(
        [Description("Session ID to reset.")] string sessionId)
    {
        var held3 = await LockSessionsAsync();
        try
        {
            var sessions = await LoadSessionsAsync();

            if (!sessions.TryGetValue(sessionId, out var session))
                return PluginResult.Error($"Session '{sessionId}' not found.");

            session.AccumulatedCode = string.Empty;
            session.LastUsedAt = DateTime.UtcNow;
            await SaveSessionsAsync(sessions);
        }
        finally
        {
            held3.Dispose();
        }

        return PluginResult.Ok($"Session '{sessionId}' reset. Accumulated code cleared.");
    }

    // repl_stop

    [Description("Remove a REPL session.")]
    public async Task<string> ReplStopAsync(
        [Description("Session ID to stop.")] string sessionId)
    {
        var held4 = await LockSessionsAsync();
        try
        {
            var sessions = await LoadSessionsAsync();

            if (!sessions.Remove(sessionId))
                return PluginResult.Error($"Session '{sessionId}' not found.");

            await SaveSessionsAsync(sessions);
        }
        finally
        {
            held4.Dispose();
        }

        return PluginResult.Ok($"Session '{sessionId}' stopped and removed.");
    }

    // Execution helpers

    // Picked once; a crashed fuseraft's code_run containers are reaped as the first call starts, under #424's ownership rule.
    private async Task<ContainerRuntime> RuntimeAsync()
    {
        Task<ContainerRuntime> runtime;
        lock (_gate)
        {
            if (_runtime is { IsFaulted: true } or { IsCanceled: true }) _runtime = null;
            runtime = _runtime ??= StartRuntimeAsync();
        }
        return await runtime;
    }

    private async Task<ContainerRuntime> StartRuntimeAsync()
    {
        var runtime = await ContainerRuntime.PickAsync(_cli, "docker");
        await runtime.ReapAsync(CodeRunLabel, Owners);
        return runtime;
    }

    private async Task<string> RunInContainerAsync(DockerLanguage lang, string code, int timeoutSeconds, CancellationToken cancellationToken)
    {
        ContainerRuntime runtime;
        try { runtime = await RuntimeAsync(); }
        catch (ContainerSandboxException ex) { return PluginResult.Fail(ex.Message); }

        var owners = Owners;
        var name = $"fuseraft-code-{Guid.NewGuid():N}";
        var tempFile = FuseraftPaths.NewTempFile("exec", lang.Extension);

        try
        {
            await File.WriteAllTextAsync(tempFile, code, cancellationToken);

            // Normalise path separators for the Docker -v flag.
            var hostPath = tempFile.Replace('\\', '/');
            var containerPath = $"/code/script{lang.Extension}";

            // :Z relabels the bind mount for exclusive use by this one container (each temp
            // file is used by exactly one `docker run --rm` invocation and deleted right after,
            // never shared across concurrent containers). Docker Engine on a non-SELinux host
            // ignores the flag entirely — it's a no-op there — but a podman-backed `docker` CLI
            // on an SELinux-enforcing host (the default on Fedora/RHEL — this project's own dev
            // machine included) otherwise blocks the mount outright with a bare "Permission
            // denied", not something CheckDockerAsync's up-front check would catch either.
            var args = RunArgs(name, owners.Label, $"{hostPath}:{containerPath}:ro,Z", lang, timeoutSeconds);

            owners.Started(name);
            ProcessResult result;
            try
            {
                result = await runtime.RunAsync(args, timeoutSeconds, cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException)
            {
                await StopAsync(runtime, name, owners);
                throw;
            }
            var stop = await StopAsync(runtime, name, owners);
            var timedOut = result.ExitCode == -1 && result.Stderr.Contains(PluginResult.Timeout(""), StringComparison.Ordinal);

            var text = FormatResult(result);
            if (stop is { } failure) return text + "\n" + failure;
            return timedOut ? text + $"\nThe call timed out, and its container {name} was stopped and removed." : text;
        }
        finally
        {
            try { File.Delete(tempFile); } catch { /* best effort */ }
        }
    }

    internal static List<string> RunArgs(string name, string ownerLabel, string mount, DockerLanguage lang, int timeoutSeconds)
    {
        // --init: busybox's timeout execs the code, and as PID 1 the code would ignore the kill.
        List<string> args = ["run", "--rm", "--init", "--name", name,
            "--label", $"{CodeRunLabel}=1", "--label", $"{ContainerRuntime.OwnerLabel}={ownerLabel}",
            .. DockerLimits, "-v", mount, lang.Image];
        // A backstop: the container stops itself if the client that should stop it is lost.
        if (timeoutSeconds > 0) args.AddRange(["timeout", "-s", "KILL", (timeoutSeconds + InnerLimitGraceSeconds).ToString(CultureInfo.InvariantCulture)]);
        args.AddRange(["sh", "-c", lang.Command]);
        return args;
    }

    // The container is the runtime's, not the client's: killing the client on a timeout or cancel leaves it running, so
    // it's removed by name once the client returns, whatever happened. A failed removal is reported, and the owner keeps
    // its registration, so a later fuseraft reaps it.
    private static async Task<string?> StopAsync(ContainerRuntime runtime, string name, ContainerOwners owners)
    {
        ProcessResult removal;
        try { removal = await runtime.RemoveAsync(name, owners); }
        catch (Exception ex) { removal = new ProcessResult("", ex.Message, -1); }
        return ContainerRuntime.Gone(removal) ? null :
            $"fuseraft couldn't remove the container {name}, which may still be running: {ContainerRuntime.Tail(removal.Stderr)} " +
            $"Remove it with `{runtime.Program} rm -f {name}`.";
    }

    private static string FormatResult(ProcessResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"EXIT CODE: {result.ExitCode}");

        var stdout = result.Stdout.TrimEnd();
        var stderr = result.Stderr.TrimEnd();

        if (!string.IsNullOrWhiteSpace(stdout))
        {
            sb.AppendLine("OUTPUT:");
            sb.AppendLine(stdout);
        }
        else
        {
            sb.AppendLine("OUTPUT: (none)");
        }

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            sb.AppendLine("STDERR:");
            sb.AppendLine(stderr);
        }

        return sb.ToString().TrimEnd();
    }

    // REPL script builders

    private static string BuildReplScript(string language, string accumulated, string newCode)
    {
        return language switch
        {
            "python" or "py" => BuildPythonReplScript(accumulated, newCode),
            "node" or "js" or "javascript" => BuildNodeReplScript(accumulated, newCode),
            _ => newCode
        };
    }

    private static string BuildPythonReplScript(string accumulated, string newCode)
    {
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(accumulated))
        {
            // Redirect stdout while replaying accumulated code so prior output is suppressed.
            sb.AppendLine("import sys as ___fs_sys, io as ___fs_io");
            sb.AppendLine("___fs_sys.stdout = ___fs_io.StringIO()");
            sb.AppendLine();
            sb.AppendLine("# --- accumulated ---");
            sb.AppendLine(accumulated);
            sb.AppendLine("# --- end accumulated ---");
            sb.AppendLine();
            sb.AppendLine("___fs_sys.stdout = ___fs_sys.__stdout__");
        }

        // Emit separator so we can slice the new output.
        sb.AppendLine($"print(\"{Separator}\", flush=True)");
        sb.AppendLine();
        sb.AppendLine("# --- new code ---");
        sb.AppendLine(newCode);

        return sb.ToString();
    }

    private static string BuildNodeReplScript(string accumulated, string newCode)
    {
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(accumulated))
        {
            // Suppress stdout while replaying accumulated code.
            sb.AppendLine("const ___fs_write = process.stdout.write.bind(process.stdout);");
            sb.AppendLine("process.stdout.write = () => true;");
            sb.AppendLine();
            sb.AppendLine("// --- accumulated ---");
            sb.AppendLine(accumulated);
            sb.AppendLine("// --- end accumulated ---");
            sb.AppendLine();
            sb.AppendLine("process.stdout.write = ___fs_write;");
        }

        sb.AppendLine($"process.stdout.write(\"{Separator}\\n\");");
        sb.AppendLine();
        sb.AppendLine("// --- new code ---");
        sb.AppendLine(newCode);

        return sb.ToString();
    }

    private static string ExtractNewOutput(string rawOutput)
    {
        var idx = rawOutput.IndexOf(Separator, StringComparison.Ordinal);
        if (idx < 0) return rawOutput;  // separator not found — return everything

        var after = rawOutput[(idx + Separator.Length)..].TrimStart('\r', '\n');
        return string.IsNullOrWhiteSpace(after) ? "(no output)" : after.TrimEnd();
    }

    // Session persistence

    // This process's lock, then the file's, which every process respects; disposing releases both.
    private static async Task<IDisposable> LockSessionsAsync()
    {
        await _sessionLock.WaitAsync();
        try
        {
            return new SessionsLock(await AtomicFile.LockAsync(SessionFile));
        }
        catch
        {
            _sessionLock.Release();
            throw;
        }
    }

    private sealed class SessionsLock(IDisposable file) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            file.Dispose();
            _sessionLock.Release();
        }
    }

    private static async Task<Dictionary<string, ReplSession>> LoadSessionsAsync()
    {
        var path = SessionFile;
        if (!File.Exists(path))
            return new Dictionary<string, ReplSession>();

        try
        {
            var json = await File.ReadAllTextAsync(path);
            return JsonSerializer.Deserialize<Dictionary<string, ReplSession>>(json, JsonOptions)
                   ?? new Dictionary<string, ReplSession>();
        }
        catch (JsonException)
        {
            // Every caller holds the lock and saves after: moved aside, so that save can't write over what it held.
            AtomicFile.Quarantine(path, null, "Code REPL sessions");
            return new Dictionary<string, ReplSession>();
        }
    }

    // Every session in the project shares the file, from any process: callers hold its lock, and it's written whole.
    private static Task SaveSessionsAsync(Dictionary<string, ReplSession> sessions) =>
        AtomicFile.WriteAllTextAsync(SessionFile, JsonSerializer.Serialize(sessions, JsonOptions));

    // Helpers

    private static string UnsupportedLanguage(string language)
    {
        var supported = string.Join(", ", Languages.Keys
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order());
        return PluginResult.Error($"Unsupported language '{language}'. Supported: {supported}");
    }

    // Models

    private sealed class ReplSession
    {
        public string Language { get; set; } = string.Empty;
        public string AccumulatedCode { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public DateTime LastUsedAt { get; set; }
    }
}
