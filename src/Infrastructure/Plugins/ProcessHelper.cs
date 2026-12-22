namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Shared utility for running child processes and capturing their output.
/// Used by ShellPlugin, GitPlugin, and other process-based plugins.
/// </summary>
internal static class ProcessHelper
{
    // Every process RunAsync is waiting on, so an interrupt can stop the ones whose tool
    // ignores cancellation (see KillRunning).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<System.Diagnostics.Process, byte> Running = new();

    /// <summary>
    /// Kills the process tree of every command a tool is waiting on and returns how many there
    /// were. The REPL's second Ctrl+C on a turn calls this: the first cancels the turn, but a tool
    /// that doesn't take the cancellation keeps waiting on its child, and on Windows the child
    /// never sees Ctrl+C itself because it has no console. Killing it lets that tool return.
    /// </summary>
    internal static int KillRunning()
    {
        // A command in the shell container outlives its killed `podman exec`; the container stops it from inside.
        KillingRunning?.Invoke();
        var killed = 0;
        foreach (var process in Running.Keys)
        {
            try { process.Kill(entireProcessTree: true); killed++; } catch { /* exited or disposed */ }
        }
        return killed;
    }

    /// <summary>Raised by <see cref="KillRunning"/> before it kills anything.</summary>
    internal static event Action? KillingRunning;

    private static readonly AsyncLocal<Action<IDictionary<string, string?>>?> EnvironmentShape = new();

    /// <summary>Has every process this async flow starts have its environment shaped by <paramref name="shape"/>, until disposed.</summary>
    internal static IDisposable ShapeEnvironment(Action<IDictionary<string, string?>>? shape)
    {
        var previous = EnvironmentShape.Value;
        EnvironmentShape.Value = shape;
        return new RestoreShape(previous);
    }

    private sealed class RestoreShape(Action<IDictionary<string, string?>>? previous) : IDisposable
    {
        public void Dispose() => EnvironmentShape.Value = previous;
    }

    // Runs before PreferUtf8 and any variables the caller adds, which the shape mustn't take away.
    internal static void ApplyEnvironmentShape(System.Diagnostics.ProcessStartInfo startInfo) =>
        EnvironmentShape.Value?.Invoke(startInfo.Environment);

    // util-linux's setsid: on Linux a command started through it has no controlling terminal. Not on macOS or Windows.
    private static readonly Lazy<string?> SetsidPath = new(() =>
        OperatingSystem.IsLinux() ? new[] { "/usr/bin/setsid", "/bin/setsid" }.FirstOrDefault(File.Exists) : null);

    /// <summary>
    /// Keeps a command away from fuseraft's terminal. Redirecting stdin isn't enough: ssh asks to trust a host, and git or
    /// sudo ask for a password, by opening <c>/dev/tty</c> itself, which draws over the full-screen REPL and waits on an
    /// answer the model can't give. In a session of its own (Linux) the command has no terminal and fails at once; git is
    /// also told not to prompt, everywhere, unless the user set <c>GIT_TERMINAL_PROMPT</c>. Call after the arguments are set.
    /// </summary>
    internal static void DetachFromTerminal(System.Diagnostics.ProcessStartInfo startInfo) =>
        DetachFromTerminal(startInfo, SetsidPath.Value);

    internal static void DetachFromTerminal(System.Diagnostics.ProcessStartInfo startInfo, string? setsid)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_TERMINAL_PROMPT")) && !startInfo.Environment.ContainsKey("GIT_TERMINAL_PROMPT"))
            startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (setsid is null) return;

        // --wait: if setsid has to fork, it still waits and passes on the command's exit code.
        var exe = startInfo.FileName;
        startInfo.FileName = setsid;
        if (startInfo.ArgumentList.Count > 0 || string.IsNullOrEmpty(startInfo.Arguments))
        {
            startInfo.ArgumentList.Insert(0, "--wait");
            startInfo.ArgumentList.Insert(1, exe);
        }
        else
        {
            startInfo.Arguments = $"--wait {QuoteForArguments(exe)} {startInfo.Arguments}";
        }
    }

    private static string QuoteForArguments(string s) =>
        s.Length > 0 && !s.Any(c => char.IsWhiteSpace(c) || c is '"' or '\\') ? s : "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static readonly System.Text.Encoding Utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Makes a child process's text output UTF-8 end to end. On Windows, Python writing to a
    /// pipe uses the locale code page (cp1252), not the console's, so printing a character such
    /// as → fails with UnicodeEncodeError and the script dies mid-output; models then work
    /// around it by writing every result to a scratch file and reading that back.
    /// PYTHONIOENCODING/PYTHONUTF8 switch Python to UTF-8 (open() included), unless the user
    /// has set either one themselves, and the output is decoded as UTF-8 to match — the same
    /// code page fuseraft sets for its own console at startup.
    /// </summary>
    internal static void PreferUtf8(System.Diagnostics.ProcessStartInfo startInfo)
    {
        startInfo.StandardOutputEncoding = Utf8NoBom;
        startInfo.StandardErrorEncoding  = Utf8NoBom;
        foreach (var (name, value) in new[] { ("PYTHONIOENCODING", "utf-8"), ("PYTHONUTF8", "1") })
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                startInfo.Environment[name] = value;
    }

    /// <summary>
    /// Runs <paramref name="executable"/> with <paramref name="arguments"/>, captures
    /// stdout + stderr, and returns a <see cref="ProcessResult"/>.
    /// </summary>
    internal static async Task<ProcessResult> RunAsync(
        string executable,
        string arguments,
        string? workingDirectory = null,
        int timeoutSeconds = 60,
        IReadOnlyDictionary<string, string>? extraEnvironment = null,
        CancellationToken cancellationToken = default)
        => await RunCoreAsync(executable, arguments, null, workingDirectory, timeoutSeconds, extraEnvironment, cancellationToken);

    /// <summary>
    /// Runs <paramref name="executable"/> with each element of <paramref name="argumentList"/>
    /// passed as a separate argument. Prefer this overload over the string form when any
    /// argument comes from untrusted input — it bypasses shell quoting entirely.
    /// </summary>
    internal static async Task<ProcessResult> RunAsync(
        string executable,
        IEnumerable<string> argumentList,
        string? workingDirectory = null,
        int timeoutSeconds = 60,
        IReadOnlyDictionary<string, string>? extraEnvironment = null,
        CancellationToken cancellationToken = default)
        => await RunCoreAsync(executable, null, argumentList, workingDirectory, timeoutSeconds, extraEnvironment, cancellationToken);

    private static async Task<ProcessResult> RunCoreAsync(
        string executable,
        string? arguments,
        IEnumerable<string>? argumentList,
        string? workingDirectory,
        int timeoutSeconds,
        IReadOnlyDictionary<string, string>? extraEnvironment,
        CancellationToken cancellationToken)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = ResolveWorkDir(workingDirectory),
            RedirectStandardInput  = true,   // closed immediately — prevents child processes from
            RedirectStandardOutput = true,   // inheriting the terminal and blocking on user input
            RedirectStandardError  = true,   // (e.g. git credential helpers, interactive pagers)
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (argumentList is not null)
        {
            foreach (var arg in argumentList)
                startInfo.ArgumentList.Add(arg);
        }
        else
        {
            startInfo.Arguments = arguments ?? string.Empty;
        }

        ApplyEnvironmentShape(startInfo);
        PreferUtf8(startInfo);

        using var process = new System.Diagnostics.Process { StartInfo = startInfo };

        if (extraEnvironment is not null)
        {
            foreach (var (key, value) in extraEnvironment)
                process.StartInfo.Environment[key] = value;
        }
        DetachFromTerminal(startInfo);
        GitHubCliCredentials.Apply(startInfo);

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new ProcessResult(string.Empty, PluginResult.Error($"Failed to start process '{executable}': {ex.Message}"), -1);
        }

        Running.TryAdd(process, 0);
        try
        {
            return await WaitAsync(process, timeoutSeconds, cancellationToken);
        }
        finally
        {
            Running.TryRemove(process, out _);
        }
    }

    private static async Task<ProcessResult> WaitAsync(
        System.Diagnostics.Process process, int timeoutSeconds, CancellationToken cancellationToken)
    {
        // Close stdin immediately. Children that try to read from it get EOF instead of
        // inheriting the terminal and blocking indefinitely (git credential helpers, pagers).
        process.StandardInput.Close();

        // Read stdout and stderr concurrently to avoid buffer-deadlocks. They're collected as they arrive, not read to
        // the end, so a command that times out still shows what it printed: which test was running, how far a build got.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeoutSeconds > 0)
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var stdoutText = new System.Text.StringBuilder();
        var stderrText = new System.Text.StringBuilder();
        var stdoutTask = CollectAsync(process.StandardOutput, stdoutText);
        var stderrTask = CollectAsync(process.StandardError, stderrText);

        ProcessResult TimedOut() => new(
            Snapshot(stdoutText),
            Snapshot(stderrText).TrimEnd() + (stderrText.Length > 0 ? "\n" : "") +
                PluginResult.Timeout($"Process exceeded {timeoutSeconds}s limit." +
                    (stdoutText.Length + stderrText.Length > 0 ? " The output above is what it printed before it was stopped." : "")),
            -1);

        static async Task KillAndDrainAsync(System.Diagnostics.Process p, Task o, Task e, int timeoutSeconds)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* best effort */ }
            // Give the readers a short window to drain after the kill, then abandon them.
            using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await o.WaitAsync(drainCts.Token).ConfigureAwait(false); } catch { }
            try { await e.WaitAsync(drainCts.Token).ConfigureAwait(false); } catch { }
            // The pipes close as the process dies, a moment before it has exited; wait for that too, so a
            // caller told the process is gone doesn't find it still there.
            try { await p.WaitForExitAsync(drainCts.Token).ConfigureAwait(false); } catch { }
        }

        try
        {
            await process.WaitForExitAsync(cts.Token);

            // Happy path: process exited within timeout. Still guard the drain — a child
            // process might have inherited the pipe and be holding it open even though the
            // main process has exited.
            var drainTimeout = Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
            var readBoth = Task.WhenAll(stdoutTask, stderrTask);
            if (await Task.WhenAny(readBoth, drainTimeout) == drainTimeout)
            {
                // Something is still holding the pipe open; kill the process tree and bail.
                await KillAndDrainAsync(process, stdoutTask, stderrTask, timeoutSeconds);
                return TimedOut();
            }

            return new ProcessResult(Snapshot(stdoutText), Snapshot(stderrText), process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            await KillAndDrainAsync(process, stdoutTask, stderrTask, timeoutSeconds);
            // The caller cancelled (Ctrl+C in the REPL): the process tree is gone, so the
            // cancellation can go on up. Before, it left the child running and the turn stuck.
            cancellationToken.ThrowIfCancellationRequested();
            return TimedOut();
        }
    }

    // Appends what the stream yields until it ends; a stream closed or disposed under it just ends the collection.
    private static async Task CollectAsync(StreamReader reader, System.Text.StringBuilder into)
    {
        var buffer = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
                lock (into) into.Append(buffer, 0, n);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException) { }
    }

    private static string Snapshot(System.Text.StringBuilder text)
    {
        lock (text) return text.ToString();
    }

    /// <summary>
    /// Replaces all <c>${VAR_NAME}</c> tokens in <paramref name="value"/> with the
    /// corresponding environment variable values. Tokens that reference unset variables
    /// are replaced with an empty string (matching shell behaviour).
    /// Returns <paramref name="value"/> unchanged when it contains no tokens.
    /// </summary>
    internal static string ExpandEnvTokens(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("${"))
            return value;

        return System.Text.RegularExpressions.Regex.Replace(
            value,
            @"\$\{([^}]+)\}",
            m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? string.Empty);
    }

    /// <summary>
    /// Resolves the PowerShell executable to use on Windows. Prefers <c>pwsh</c> (PowerShell 7+),
    /// which supports the <c>&amp;&amp;</c>/<c>||</c> chaining operators agents commonly emit out of
    /// bash habit; falls back to Windows PowerShell 5.1 (<c>powershell.exe</c>), which ships in every
    /// supported Windows release, so this always resolves to something runnable.
    /// </summary>
    internal static readonly Lazy<string> WindowsPowerShellPath = new(() =>
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            string candidate;
            try { candidate = Path.Combine(dir, "pwsh.exe"); }
            catch { continue; } // malformed PATH entry
            if (File.Exists(candidate)) return candidate;
        }

        var system32Path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(system32Path) ? system32Path : "powershell";
    });

    /// <summary>
    /// Expands a leading <c>~</c> to the current user's home directory.
    /// Process.Start and Path.GetFullPath do not do this — only shells do.
    /// </summary>
    internal static string ExpandHome(string path)
    {
        if (path.StartsWith("~/") || path == "~")
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                path.Length > 2 ? path[2..] : string.Empty);
        return path;
    }

    private static string ResolveWorkDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Directory.GetCurrentDirectory();
        return ExpandHome(path);
    }
}

/// <summary>
/// Result of a child process execution.
/// </summary>
internal readonly record struct ProcessResult(string Stdout, string Stderr, int ExitCode)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>
    /// Formats the result for return to an agent: exit code + combined output.
    /// </summary>
    // Maximum combined output characters returned to the model per shell command.
    // Large read-oriented commands (sed -n on big files, grep over many matches) can
    // otherwise balloon the within-turn context.
    private const int MaxOutputChars        = 15_000;
    private const int SuccessHeadChars      = 11_000;
    private const int SuccessTailChars      =  3_000;
    // Failure output cap: head shows the first errors; tail shows the final summary line
    // (e.g. "X failed, Y passed"). Middle section is elided with a char count so the agent
    // knows how much was omitted.
    private const int MaxFailureOutputChars = 20_000;
    private const int FailureHeadChars      = 14_000;
    private const int FailureTailChars      =  5_000;

    public string ToPluginOutput()
    {
        // Masked before any truncation below so a secret straddling a cut point can't survive
        // as a recognisable fragment. Covers every ShellPlugin and GitPlugin result.
        var stdout = EnvSecretMasker.Mask(Stdout).TrimEnd();
        var stderr = EnvSecretMasker.Mask(Stderr).TrimEnd();

        if (Succeeded)
        {
            // Always surface stderr even on success — some interpreters (e.g. kiwi, node)
            // print errors to stderr and exit 0, which would otherwise look like a clean run.
            if (string.IsNullOrEmpty(stdout) && string.IsNullOrEmpty(stderr))
                return PluginResult.Ok("Command completed with no output.");

            var parts = new List<string>();
            if (!string.IsNullOrEmpty(stdout)) parts.Add(stdout);
            if (!string.IsNullOrEmpty(stderr)) parts.Add($"[stderr] {stderr}");
            var combined = string.Join("\n", parts);

            // Kept to its start and end, like a failure's: a command that succeeds can still print a log whose
            // failing part is in the middle (gh run view --log-failed of a big test suite).
            if (combined.Length > MaxOutputChars)
                combined = Shorten(combined, SuccessHeadChars, SuccessTailChars,
                    "use a more targeted command to read a specific part");

            return combined;
        }

        // Failure output: cap with head+tail so both the first errors AND the final summary
        // (e.g. "3 failed, 47 passed") are always visible. Uncapped failure output from large
        // test suites is the primary driver of 600k+ input-token turns.
        var failParts = new List<string> { $"[EXIT {ExitCode}]" };
        if (!string.IsNullOrEmpty(stdout)) failParts.Add(stdout);
        if (!string.IsNullOrEmpty(stderr)) failParts.Add($"[stderr] {stderr}");
        var failOutput = string.Join("\n", failParts);

        if (failOutput.Length > MaxFailureOutputChars)
            failOutput = Shorten(failOutput, FailureHeadChars, FailureTailChars,
                "fix the first errors above, or use grep/sed to inspect the full log");

        return failOutput;
    }

    private static string Shorten(string text, int headChars, int tailChars, string advice)
    {
        var omitted  = text.Length - headChars - tailChars;
        var failures = FailureLines(text[headChars..^tailChars]);
        return text[..headChars]
            + $"\n\n[... {omitted:N0} chars omitted — {advice} ...]\n"
            + (failures.Length > 0 ? $"[failure lines from the omitted part:]\n{failures}\n" : "")
            + "\n" + text[^tailChars..];
    }

    // A failing test in the middle of a long log used to be cut away with the rest of it, and the model reran the
    // suite through a filter to find it. Lines that read like failures are kept from what's omitted.
    private static readonly System.Text.RegularExpressions.Regex FailureLine = new(
        @"\b(FAIL(ED|URE)?|Fail(ed|ure)?|ERROR|[Ee]rror|[Ee]xception|[Pp]anic|[Aa]ssert\w*)\b",
        System.Text.RegularExpressions.RegexOptions.Compiled);
    // A passing test named for what it checks (AssertOutput_..., LooksLikeError_...) isn't a failure, and a suite's
    // thousands of them crowded the real one out. A line that says it passed is skipped unless it also says it failed.
    private static readonly System.Text.RegularExpressions.Regex PassLine = new(
        @"\b(Passed|PASSED|PASS)\b|✓", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex FailedWord = new(
        @"\b(FAIL(ED|URE)?|Fail(ed|ure)?)\b", System.Text.RegularExpressions.RegexOptions.Compiled);
    // What a test runner prints for a failure, as opposed to a test's own output that mentions an error. A suite whose
    // tests print "[ERROR] boom" on purpose filled the kept lines before the real failure; these are kept first.
    private static readonly System.Text.RegularExpressions.Regex StrongFailure = new(
        @"\b(FAIL(ED|URE)?|Fail(ed|ure)?)\b|Error Message:|AssertionError|\bpanic:", System.Text.RegularExpressions.RegexOptions.Compiled);
    private const int MaxFailureLines     = 40;
    private const int MaxFailureLineChars = 300;
    private const int MaxFailureLinesChars = 4_000;

    internal static string FailureLines(string omitted)
    {
        var candidates = new List<(int Index, string Line, bool Strong)>();
        var lines = omitted.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (!FailureLine.IsMatch(line)) continue;
            if (PassLine.IsMatch(line) && !FailedWord.IsMatch(line)) continue;
            if (line.Length > MaxFailureLineChars) line = line[..MaxFailureLineChars] + "…";
            candidates.Add((i, line, StrongFailure.IsMatch(line)));
        }

        // Strong lines first, then the rest while there's room; shown in the log's order.
        var chosen = new List<(int Index, string Line)>();
        var chars  = 0;
        var full   = false;
        foreach (var c in candidates.Where(c => c.Strong).Concat(candidates.Where(c => !c.Strong)))
        {
            if (chosen.Count >= MaxFailureLines || chars + c.Line.Length > MaxFailureLinesChars) { full = true; break; }
            chosen.Add((c.Index, c.Line));
            chars += c.Line.Length + 1;
        }

        var kept = new System.Text.StringBuilder();
        foreach (var (_, line) in chosen.OrderBy(c => c.Index)) kept.Append(line).Append('\n');
        if (full) kept.Append('…');
        return kept.ToString().TrimEnd();
    }
}

/// <summary>
/// Shared factory for the bracketed prefix strings returned by all plugins.
/// Centralises the format so that agents always see a consistent vocabulary
/// regardless of which plugin produced the message.
/// </summary>
internal static class PluginResult
{
    public static string Ok(string message) => $"[OK] {message}";

    /// <summary>
    /// Return an actionable usage or request error caused by the current tool call, such as
    /// invalid arguments, unsupported inputs, or missing session state the caller can fix.
    /// </summary>
    public static string Error(string message) => $"[ERROR] {message}";

    public static string Info(string message) => $"[INFO] {message}";
    public static string Denied(string message) => $"[DENIED] {message}";
    public static string NotFound(string message) => $"[NOT FOUND] {message}";
    public static string Timeout(string message) => $"[TIMEOUT] {message}";

    /// <summary>
    /// Return an environment or dependency failure where the request itself is valid but the
    /// runtime cannot complete it until an external prerequisite is fixed.
    /// </summary>
    public static string Fail(string message) => $"[FAIL] {message}";
}
